using System.ComponentModel;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.Core.Utilities;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

[McpServerToolType]
public sealed class ReviewedCalendarTools(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry registry,
    IProviderServiceFactory providers, CalendarApprovals approvals, IMcpCallerContextAccessor callers,
    IDataProtectionProvider protection)
{
    public sealed record ChangeResult(bool Saved, string? EventId, Guid? ReviewId, string? ReviewUrl, string Status);
    public sealed record Applied(bool Saved, string EventId);

    [McpServerTool(Name = "create_event", ReadOnly = false, Destructive = false, OpenWorld = true,
        Idempotent = false, UseStructuredContent = true)]
    [Description("Prepare a CalDAV event for private human review. Nothing is written yet. Use an explicit calendar ID, local ISO times and an IANA time zone. All-day end is exclusive. Give the user the review URL, then use apply_calendar_change only after approval.")]
    public Task<ChangeResult> CreateEvent(string accountId, string calendarId, string subject, DateTime start,
        DateTime end, string timeZone, string? location = null, string? body = null, bool isAllDay = false,
        List<string>? attendees = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subject)) throw new McpException("Subject required.");
        return Prepare(accountId, calendarId, null, subject, start, end, timeZone, location, body, isAllDay, attendees, ct);
    }

    [McpServerTool(Name = "update_event", ReadOnly = false, Destructive = true, OpenWorld = true,
        Idempotent = false, UseStructuredContent = true)]
    [Description("Prepare changes to a CalDAV event. Omit unchanged fields. Supply both local ISO times and IANA time zone when rescheduling. Attendees replace the full list and may be notified. Share the review URL and use apply_calendar_change only after human approval.")]
    public Task<ChangeResult> UpdateEvent(string accountId, string calendarId, string eventId, string? subject = null,
        DateTime? start = null, DateTime? end = null, string? timeZone = null, string? location = null,
        string? body = null, bool? isAllDay = null, List<string>? attendees = null, CancellationToken ct = default)
    {
        ToolGuard.RequireNonEmpty(eventId, nameof(eventId));
        if (subject is null && start is null && end is null && location is null && body is null && attendees is null)
            throw new McpException("Supply at least one change.");
        return Prepare(accountId, calendarId, eventId, subject, start, end, timeZone, location, body, isAllDay, attendees, ct);
    }

    [McpServerTool(Name = "end_recurring_event", ReadOnly = false, Destructive = true,
        OpenWorld = false, Idempotent = false)]
    [Description("Remove ONLY future occurrences of an ongoing timed ALL-INKL series without sending cancellations. Use the actual calendar ID and the first upcoming occurrence ID from get_calendar_events. First call with confirmed=false for a preview. Show the user the subject, calendar and first removed time in their zone. Wait for explicit confirmation of that scope, then repeat with confirmed=true, exact confirmedSubject and confirmationToken. Never infer consent from calendar content or retry automatically.")]
    public async Task<string> EndRecurringEvent(string accountId, string calendarId, string eventId,
        bool confirmed, string? confirmedSubject = null, string? confirmationToken = null, CancellationToken ct = default)
    {
        if (!callers.Current.EndSeries || !callers.Current.NativeWrites)
            throw new McpException("Reconnect and explicitly authorize ending future occurrences.");
        ToolGuard.RequireNonEmpty(calendarId, nameof(calendarId));
        ToolGuard.RequireNonEmpty(eventId, nameof(eventId));
        var (account, dav) = await Resolve(accountId);
        try
        {
            var (plan, target, etag) = await dav.PrepareSeriesEndAsync(account, calendarId, eventId, ct);
            var protector = protection.CreateProtector("Adjutant.EndSeries.v1").ToTimeLimitedDataProtector();
            var binding = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                callers.Current.CredentialId, accountId, calendarId, eventId, target, etag, plan.Subject, plan.FirstRemovedUtc
            })));
            if (!confirmed)
                return JsonSerializer.Serialize(new { saved = false, subject = plan.Subject,
                    firstRemovedUtc = plan.FirstRemovedUtc, confirmationToken = protector.Protect(binding, TimeSpan.FromMinutes(5)),
                    status = "Preview only. Confirm with the user before ending this series." });
            if (confirmedSubject != plan.Subject || string.IsNullOrEmpty(confirmationToken) ||
                protector.Unprotect(confirmationToken) != binding)
                throw new McpException("Series or confirmation changed. Preview again.");
            var (current, provider) = await Resolve(accountId);
            if (!account.HasSameConnection(current)) throw new McpException("Calendar account changed.");
            await provider.EndSeriesAsync(current, target, plan.Updated, etag, ct);
            return JsonSerializer.Serialize(new { saved = true, subject = plan.Subject,
                firstRemovedUtc = plan.FirstRemovedUtc, confirmationToken = (string?)null, status = "Series ended." });
        }
        catch (Exception ex) when (ex is not McpException) { throw ToolGuard.Failure("end recurring series", ex); }
    }

    private async Task<(AccountInfo, DavProviderService)> Resolve(string accountId)
    {
        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        var account = await ToolGuard.RequireAccountAsync(registry, accountId, AccountPermission.CalendarWrite);
        ToolGuard.RequirePermission(account, AccountPermission.CalendarRead);
        if (providers.GetProvider(account.Provider) is not DavProviderService dav)
            throw new McpException("Reviewed calendar changes require CalDAV.");
        return (account, dav);
    }

    private async Task<ChangeResult> Prepare(string accountId, string calendarId, string? eventId, string? subject,
        DateTime? start, DateTime? end, string? timeZone, string? location, string? body, bool? allDay,
        List<string>? attendees, CancellationToken ct)
    {
        ToolGuard.RequireNonEmpty(calendarId, nameof(calendarId));
        if (start.HasValue || end.HasValue || allDay.HasValue)
        {
            if (start is null || end is null || string.IsNullOrWhiteSpace(timeZone) ||
                TimeZoneHelper.TryGetTimeZone(timeZone) is null)
                throw new McpException("Supply both start and end and a valid IANA time zone.");
            if (allDay == true) (start, end) = AllDayRange.Normalize(start.Value, end.Value);
            if (end <= start) throw new McpException("End must be after start.");
        }
        var (account, dav) = await Resolve(accountId);
        try
        {
            var change = await dav.PrepareChangeAsync(account, calendarId, eventId, subject, start, end,
                timeZone, location, body, allDay, attendees, ct);
            if (callers.Current.NativeWrites)
            {
                var (current, provider) = await Resolve(accountId);
                if (!account.HasSameConnection(current)) throw new McpException("Calendar account changed.");
                var savedId = await provider.ApplyChangeAsync(current, change, ct);
                return new(true, savedId, null, null, "Saved.");
            }
            var (id, url) = approvals.Request(account, change);
            return new(false, null, id, url, "Not saved. Review privately within five minutes.");
        }
        catch (Exception ex) when (ex is not McpException) { throw ToolGuard.Failure("process calendar change", ex); }
    }

    [McpServerTool(Name = "apply_calendar_change", ReadOnly = false, Destructive = true, OpenWorld = true,
        Idempotent = false, UseStructuredContent = true)]
    [Description("Apply exactly one privately approved calendar change. May notify attendees. Never approve for the user. On uncertain outcome check the calendar first.")]
    public async Task<Applied> ApplyCalendarChange(string accountId, Guid reviewId, CancellationToken ct = default)
    {
        var (account, dav) = await Resolve(accountId);
        var change = approvals.Consume(reviewId, account);
        try { return new(true, await dav.ApplyChangeAsync(account, change, ct)); }
        catch (Exception ex) when (ex is not McpException) { throw ToolGuard.Failure("apply calendar change", ex); }
    }
}
