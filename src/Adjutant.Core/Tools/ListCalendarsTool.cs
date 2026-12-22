using System.ComponentModel;
using System.Text.Json;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tool for listing calendars
/// </summary>
[McpServerToolType]
public sealed class ListCalendarsTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<ListCalendarsTool> logger)
{
    [McpServerTool(ReadOnly = true, Destructive = false, OpenWorld = true, Idempotent = true), Description("List all calendars from one or all accounts. Returns id, accountId, name, owner, canEdit, and isDefault for each calendar. Use the id and accountId when calling get_calendar_events or create_event to target a specific calendar." + ListPages.Instructions)]
    public async Task<string> ListCalendars(
        [Description("Account ID to list calendars for, or omit for all accounts. Obtain from list_accounts.")] string? accountId = null, int count = 15, string? cursor = null)
    {
        logger.LogInformation("Listing calendars: accountId={AccountId}", accountId);

        // A failed account is reported here rather than being indistinguishable from one with no data.
        var warnings = new List<object>();

        // Determine which accounts to query
        List<AccountInfo> validAccounts;
        if (string.IsNullOrEmpty(accountId))
        {
            validAccounts = ToolGuard.GetFanOutAccounts(accountRegistry, warnings);
            if (validAccounts.Count > 0)
            {
                // Skip accounts that can't or may not be read: email-only providers (e.g. IMAP),
                // where listing calendars would throw NotSupportedException, and accounts whose
                // calendar-read permission is revoked. If that skips every account, say so, so
                // an empty list isn't mistaken for an account with no calendars.
                validAccounts = ToolGuard.FilterByPermission(
                    validAccounts, AccountPermission.CalendarRead, logger, "list_calendars");
                if (validAccounts.Count == 0)
                    warnings.Add(ToolGuard.NoPermittedAccountsWarning(AccountPermission.CalendarRead));
            }
        }
        else
        {
            // An explicit accountId gets a hard error rather than a silent skip.
            validAccounts = new List<AccountInfo>
            {
                await ToolGuard.RequireAccountAsync(accountRegistry, accountId, AccountPermission.CalendarRead)
            };
        }

        var scope = ListPages.Scope(validAccounts, new { tool = nameof(ListCalendars), accountId }, count);
        if (cursor != null) return ListPages.Continue(scope, cursor, count);

        try
        {
            // Query all accounts in parallel
            var tasks = validAccounts.Select(async account =>
            {
                try
                {
                    var provider = providerFactory.GetProvider(account!.Provider);
                    var calendars = await provider.ListCalendarsAsync(account.Id, CancellationToken.None);
                    return calendars;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error listing calendars from account {AccountId}", account!.Id);
                    lock (warnings)
                    {
                        warnings.Add(new { accountId = account.Id, error = ToolGuard.DescribeAccountFailure(ex, "calendars") });
                    }
                    return Enumerable.Empty<CalendarInfo>();
                }
            });

            var results = await Task.WhenAll(tasks);
            var allCalendars = results.SelectMany(c => c).ToList();

            return ListPages.Start(scope, "calendars", allCalendars.Select(c => new
                {
                    id = c.Id,
                    accountId = c.AccountId,
                    name = c.Name,
                    owner = c.Owner,
                    canEdit = c.CanEdit,
                    isDefault = c.IsDefault
                }), count, warnings);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in list_calendars tool");
            throw ToolGuard.Failure("list calendars", ex);
        }
    }
}
