using Adjutant.Core.Tools;
using Adjutant.HttpServer.Security;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.HttpServer.Endpoints;

internal static class ReviewedTools
{
    internal static IMcpServerBuilder WithReviewedTools(this IMcpServerBuilder builder, PublicProfile profile)
    {
        // Explicit allowlist: registering the entire draft class would also expose delete_draft.
        string[] methods = [nameof(EmailDraftTools.CreateDraft), nameof(EmailDraftTools.CreateResponseDraft),
            nameof(EmailDraftTools.UpdateDraft), nameof(EmailDraftTools.SendDraft)];
        var drafts = methods.Select(name => McpServerTool.Create(typeof(EmailDraftTools).GetMethod(name)!,
            request => ActivatorUtilities.CreateInstance<EmailDraftTools>(request.Services!)));

        bool Allowed(string? name, System.Security.Claims.ClaimsPrincipal? principal) => name switch
        {
            "list_accounts" or "list_calendars" or "get_calendar_events" or "get_calendar_event_details"
                or "get_emails" or "list_mail_folders" or "search_email_contacts" or "search_emails" or "get_email_details" => true,
            "list_address_books" or "get_contacts" or "resolve_contact" or "search_contacts" or "get_contact_details"
                => principal?.HasClaim(Identity.AuthorizationEndpoint.ContactsClaim, "yes") == true,
            "delete_contact" => profile.CanDeleteContacts(principal),
            "create_contact" or "update_contact" => profile.CanEditContacts(principal),
            "get_email_attachment" or "export_attachment" => profile.Export || profile.CanWrite(principal),
            "create_draft" or "create_response_draft" or "update_draft" or "send_draft"
                or "import_chatgpt_file" or "create_event" or "update_event"
                => profile.CanWrite(principal),
            "apply_calendar_change" => profile.IsReviewed(principal),
            "end_recurring_event" => profile.IsNative(principal) && principal!.HasClaim(Identity.AuthorizationEndpoint.EndSeriesClaim, "yes"),
            "send_email" => profile.IsNative(principal),
            _ => false
        };

        if (profile.NativeWrites) builder.WithTools<NativeMailTool>().WithTools<NativeContactTools>();
        return builder.WithTools(drafts)
            .WithTools([ChatGptFiles.CreateTool()])
            .WithTools<ReviewedCalendarTools>()
            .WithRequestFilters(filters =>
            {
                filters.AddListToolsFilter(next => async (request, ct) =>
                {
                    var list = await next(request, ct);
                    list.Tools = list.Tools.Where(t => Allowed(t.Name, request.User)).ToList();
                    return list;
                });
                filters.AddCallToolFilter(next => (request, ct) =>
                {
                    if (!Allowed(request.Params?.Name, request.User))
                        throw new McpException("Not granted. Reconnect and explicitly authorize the requested actions.");
                    return next(request, ct);
                });
            });
    }
}
