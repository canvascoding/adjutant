using System.ComponentModel;
using System.Text.Json;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>
/// MCP tools that write drafts for a person to review: <c>create_draft</c>,
/// <c>create_response_draft</c>, <c>update_draft</c>, <c>delete_draft</c> (all gated by
/// <c>emailDraft</c>) and <c>send_draft</c> (gated by <c>emailSend</c>, like <c>send_email</c>).
/// Every tool needs an explicit accountId: a draft in the wrong mailbox is invisible to the
/// person who should review it, so there is no smart routing.
/// </summary>
[McpServerToolType]
public sealed class EmailDraftTools(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    IAttachmentStore attachmentStore,
    IOptionsMonitor<AdjutantConfiguration> configuration,
    ILogger<EmailDraftTools> logger,
    Security.MailApprovals? approvals = null, ReadOnlyAccess? access = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private const string AttachmentsDescription =
        "Optional file attachments as a JSON array, as for send_email. Each item sets EITHER \"attachmentId\" (from POST /attachments or get_email_attachment in stash mode) OR \"base64Content\" with \"name\". Total decoded payload must stay under 25 MB. Exchange (EWS) accounts do not support attachments.";

    [McpServerTool(Name = "create_draft", ReadOnly = false, Destructive = false, OpenWorld = true, Idempotent = false), Description("Save a new email to the account's Drafts folder for the user to review, edit and send from their own mail client. Nothing is sent. Requires the emailDraft permission (see list_accounts) and an explicit accountId: the draft lands in that mailbox. Returns draftId (for update_draft, delete_draft and send_draft), emailId, webLink (a link that opens the draft in the provider's web client, null for IMAP; give it to the user) and threaded. Body and attachment rules match send_email.")]
    public async Task<string> CreateDraft(
        [Description("Account to save the draft in. Required. Obtain from list_accounts.")] string accountId,
        [Description("Recipient email address(es), as a JSON array of strings.")] List<string> to,
        [Description("Email subject line")] string subject,
        [Description("Email body. Use HTML when bodyFormat is 'html' (the default). Ignored when bodyFormat is 'multipart'.")] string body = "",
        [Description("Body content format: 'html' (default), 'text', or 'multipart' (then provide textBody and htmlBody).")] string bodyFormat = "html",
        [Description("CC recipient email addresses")] List<string>? cc = null,
        [Description("BCC recipient email addresses")] List<string>? bcc = null,
        [Description(AttachmentsDescription)] List<OutboundEmailAttachment>? attachments = null,
        [Description("Plain-text body for multipart/alternative messages. Required when bodyFormat is 'multipart'.")] string? textBody = null,
        [Description("HTML body for multipart/alternative messages. Required when bodyFormat is 'multipart'.")] string? htmlBody = null)
    {
        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        body = ToolGuard.StripCdataWrapper(body) ?? string.Empty;
        textBody = ToolGuard.StripCdataWrapper(textBody);
        htmlBody = ToolGuard.StripCdataWrapper(htmlBody);

        RequireBodyFormat(bodyFormat, allowMultipart: true);
        if (IsMultipart(bodyFormat) && (string.IsNullOrEmpty(textBody) || string.IsNullOrEmpty(htmlBody)))
            throw new McpException("Both 'textBody' and 'htmlBody' are required when bodyFormat is 'multipart'.");
        if (to is null || to.Count == 0)
            throw new McpException("At least one recipient address is required in the 'to' field.");
        OutboundAttachmentResolver.ValidateShapes(attachments);

        logger.LogInformation("Creating draft: recipients={RecipientCount}, accountId={AccountId}",
            CountRecipients(to, cc, bcc), accountId);

        var account = await ToolGuard.RequireAccountAsync(accountRegistry, accountId, AccountPermission.EmailDraft);
        RequireSender(account);

        // Resolved last, so a refused draft leaves single-use stash ids for a retry.
        var resolved = attachments is { Count: > 0 }
            ? OutboundAttachmentResolver.Resolve(attachmentStore, attachments)
            : null;

        var draft = new DraftContent
        {
            To = to,
            Cc = cc,
            Bcc = bcc,
            Subject = subject ?? string.Empty,
            Body = body,
            BodyFormat = bodyFormat,
            TextBody = textBody,
            HtmlBody = htmlBody,
            Attachments = resolved,
            Marker = MarkerName
        };

        return await RunDraftWriteAsync(account, "create draft",
            provider => provider.CreateDraftAsync(account.Id, draft, CancellationToken.None));
    }

    [McpServerTool(Name = "create_response_draft", ReadOnly = false, Destructive = false, OpenWorld = true, Idempotent = false), Description("Save a reply, reply-all or forward of an existing email as a draft, threaded with the original, for the user to review and send. Nothing is sent. body is only the new text: the provider adds the quoted original below it. For replies, recipients come from the original and 'to'/'cc' add more; for a forward, 'to' is required. Forwards keep the original's attachments unless includeOriginalAttachments is false. Requires the emailDraft and emailRead permissions and an explicit accountId (the account the original is in). Returns draftId, emailId, webLink (null for IMAP; give it to the user) and threaded (false when the draft could not be attached to the original's thread).")]
    public async Task<string> CreateResponseDraft(
        [Description("Account the original email is in; the draft is saved there. Required.")] string accountId,
        [Description("Id of the email to respond to, from get_emails or search_emails.")] string emailId,
        [Description("'reply' (default), 'replyAll' or 'forward'.")] string kind = "reply",
        [Description("The new text, which goes above the quoted original. HTML when bodyFormat is 'html' (the default).")] string body = "",
        [Description("'html' (default) or 'text'.")] string bodyFormat = "html",
        [Description("Recipients. Required for a forward; for a reply they are added to the original's.")] List<string>? to = null,
        [Description("CC recipients to add.")] List<string>? cc = null,
        [Description("BCC recipients.")] List<string>? bcc = null,
        [Description(AttachmentsDescription)] List<OutboundEmailAttachment>? attachments = null,
        [Description("For a forward, keep the original's attachments (default true). Replies never include them.")] bool includeOriginalAttachments = true)
    {
        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        ToolGuard.RequireNonEmpty(emailId, nameof(emailId));
        var responseKind = ParseKind(kind);
        body = ToolGuard.StripCdataWrapper(body) ?? string.Empty;
        RequireBodyFormat(bodyFormat, allowMultipart: false);
        if (responseKind == DraftResponseKind.Forward && (to is null || to.Count == 0))
            throw new McpException("A forward needs at least one recipient in the 'to' field.");
        OutboundAttachmentResolver.ValidateShapes(attachments);

        logger.LogInformation("Creating {Kind} draft: added recipients={RecipientCount}, accountId={AccountId}",
            responseKind, CountRecipients(to, cc, bcc), accountId);

        var account = await ToolGuard.RequireAccountAsync(accountRegistry, accountId, AccountPermission.EmailDraft);
        RequireSender(account);
        // A response draft reads the original, so it needs read access too.
        ToolGuard.RequirePermission(account, AccountPermission.EmailRead);

        var resolved = attachments is { Count: > 0 }
            ? OutboundAttachmentResolver.Resolve(attachmentStore, attachments)
            : null;

        var draft = new DraftContent
        {
            To = to,
            Cc = cc,
            Bcc = bcc,
            Body = body,
            BodyFormat = bodyFormat,
            Attachments = resolved,
            Marker = MarkerName
        };

        return await RunDraftWriteAsync(account, "create response draft",
            provider => provider.CreateResponseDraftAsync(
                account.Id, emailId, responseKind, draft, includeOriginalAttachments, CancellationToken.None));
    }

    [McpServerTool(Name = "update_draft", ReadOnly = false, Destructive = true, OpenWorld = true, Idempotent = false), Description("Change a draft: only the fields given are replaced, and a list (to, cc, bcc, attachments) replaces the whole list. Works on any draft in the account, including ones the user wrote; refuses an id that is not a draft. Requires the emailDraft permission and an explicit accountId. Returns the same shape as create_draft; on IMAP the draftId changes with every update, so use the returned one.")]
    public async Task<string> UpdateDraft(
        [Description("Account the draft is in. Required.")] string accountId,
        [Description("The draft's draftId, from create_draft, create_response_draft, or get_emails(folder: \"drafts\").")] string draftId,
        [Description("New recipients, replacing the current ones.")] List<string>? to = null,
        [Description("New CC recipients, replacing the current ones. An empty list removes them.")] List<string>? cc = null,
        [Description("New BCC recipients, replacing the current ones. An empty list removes them.")] List<string>? bcc = null,
        [Description("New subject.")] string? subject = null,
        [Description("New body, replacing the whole current body (including any quoted original).")] string? body = null,
        [Description("Format of the new body: 'html' (default when body is given) or 'text'.")] string? bodyFormat = null,
        [Description("New attachments, replacing the current ones. An empty list removes them. " + AttachmentsDescription)] List<OutboundEmailAttachment>? attachments = null)
    {
        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        ToolGuard.RequireNonEmpty(draftId, nameof(draftId));
        body = ToolGuard.StripCdataWrapper(body);
        if (bodyFormat is not null)
        {
            RequireBodyFormat(bodyFormat, allowMultipart: false);
            if (body is null)
                throw new McpException("'bodyFormat' applies to a new body: pass 'body' with it.");
        }
        if (to is null && cc is null && bcc is null && subject is null && body is null && attachments is null)
            throw new McpException("Nothing to change: pass at least one of to, cc, bcc, subject, body or attachments.");
        OutboundAttachmentResolver.ValidateShapes(attachments);

        logger.LogInformation("Updating draft: accountId={AccountId}", accountId);

        var account = await ToolGuard.RequireAccountAsync(accountRegistry, accountId, AccountPermission.EmailDraft);
        RequireSender(account);

        // An empty list is a deliberate "remove all", so it is passed on as an empty list.
        var resolved = attachments is { Count: > 0 }
            ? OutboundAttachmentResolver.Resolve(attachmentStore, attachments)
            : attachments;

        var changes = new DraftContent
        {
            To = to,
            Cc = cc,
            Bcc = bcc,
            Subject = subject,
            Body = body,
            BodyFormat = body is null ? null : bodyFormat ?? "html",
            Attachments = resolved,
            Marker = MarkerName
        };

        return await RunDraftWriteAsync(account, "update draft",
            provider => provider.UpdateDraftAsync(account.Id, draftId, changes, CancellationToken.None));
    }

    [McpServerTool(Name = "delete_draft", ReadOnly = false, Destructive = true, OpenWorld = true, Idempotent = false), Description("Discard a draft. Works on any draft in the account, including ones the user wrote; refuses an id that is not a draft (use delete_email for other mail). Requires the emailDraft permission and an explicit accountId.")]
    public async Task<string> DeleteDraft(
        [Description("Account the draft is in. Required.")] string accountId,
        [Description("The draft's draftId.")] string draftId)
    {
        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        ToolGuard.RequireNonEmpty(draftId, nameof(draftId));

        var account = await ToolGuard.RequireAccountAsync(accountRegistry, accountId, AccountPermission.EmailDraft);
        RequireSender(account);

        try
        {
            var provider = providerFactory.GetProvider(account.Provider);
            await provider.DeleteDraftAsync(account.Id, draftId, CancellationToken.None);
            logger.LogInformation("Deleted draft in account {AccountId}", account.Id);
            return JsonSerializer.Serialize(new { success = true, accountId = account.Id, draftId }, JsonOptions);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            throw Failure("delete draft", ex);
        }
    }

    [McpServerTool(Name = "send_draft", ReadOnly = false, Destructive = true, OpenWorld = true, Idempotent = false), Description("On HTTP, request review of an IMAP draft. Give the user the returned review path, then retry with the same IDs only after approval. Changes require new approval. Requires the emailSend permission, like send_email, and an explicit accountId. Refuses an id that is not a draft and a draft with no recipients. Returns messageId and accountUsed, like send_email.")]
    public async Task<string> SendDraft(
        [Description("Account the draft is in. Required.")] string accountId,
        [Description("The draft's draftId.")] string draftId)
    {
        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        ToolGuard.RequireNonEmpty(draftId, nameof(draftId));

        var account = await ToolGuard.RequireAccountAsync(accountRegistry, accountId, AccountPermission.EmailSend);
        RequireSender(account);

        try
        {
            var provider = providerFactory.GetProvider(account.Provider);
            if (approvals is not null && provider is not Providers.ImapProviderService)
                throw new McpException("Approved delivery is available only for IMAP drafts.");
            var messageId = await provider.SendDraftAsync(account.Id, draftId, MarkerName, CancellationToken.None);
            logger.LogInformation("Sent draft from account {AccountId}", account.Id);
            return JsonSerializer.Serialize(new { success = true, messageId, accountUsed = account.Id }, JsonOptions);
        }
        catch (Security.MailApprovals.ReviewRequired review) when (access?.Reviewed == true)
        {
            return JsonSerializer.Serialize(new { success = false, accountUsed = account.Id,
                reviewUrl = review.Url, status = "Not sent. Review privately within five minutes, then retry send_draft." });
        }
        catch (Exception ex) when (ex is not McpException)
        {
            throw Failure("send draft", ex);
        }
    }

    private void RequireSender(AccountInfo account)
    {
        if (access is not null && (!access.Reviewed || approvals is null ||
            providerFactory.GetProvider(account.Provider) is not Providers.ImapProviderService))
            throw new McpException("Choose an authorized IMAP sender account.");
    }

    private string? MarkerName
    {
        get
        {
            var name = configuration.CurrentValue.Drafts?.MarkerName;
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
    }

    private async Task<string> RunDraftWriteAsync(
        AccountInfo account, string action, Func<IProviderService, Task<DraftWriteResult>> write)
    {
        try
        {
            var provider = providerFactory.GetProvider(account.Provider);
            var result = await write(provider);
            logger.LogInformation("Draft written in account {AccountId} ({Action})", account.Id, action);
            return JsonSerializer.Serialize(new
            {
                success = true,
                accountId = account.Id,
                draftId = result.DraftId,
                emailId = result.EmailId,
                webLink = result.WebLink,
                threaded = result.Threaded
            }, JsonOptions);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            throw Failure(action, ex);
        }
    }

    private McpException Failure(string action, Exception ex)
    {
        // NotSupportedException messages are ours (e.g. "EWS draft attachments are not
        // supported"), written for the caller.
        if (ex is NotSupportedException)
            return new McpException($"Failed to {action}: {ex.Message}", ex);

        logger.LogError(ex, "Error in draft tool: {Action}", action);
        return ToolGuard.Failure(action, ex);
    }

    internal static DraftResponseKind ParseKind(string? kind) =>
        (kind ?? "reply").Trim().Replace("_", "").Replace("-", "").ToLowerInvariant() switch
        {
            "reply" or "" => DraftResponseKind.Reply,
            "replyall" => DraftResponseKind.ReplyAll,
            "forward" => DraftResponseKind.Forward,
            _ => throw new McpException($"kind must be 'reply', 'replyAll' or 'forward', not '{kind}'.")
        };

    private static bool IsMultipart(string bodyFormat) =>
        bodyFormat.Equals("multipart", StringComparison.OrdinalIgnoreCase);

    private static void RequireBodyFormat(string bodyFormat, bool allowMultipart)
    {
        if (bodyFormat.Equals("html", StringComparison.OrdinalIgnoreCase)
            || bodyFormat.Equals("text", StringComparison.OrdinalIgnoreCase)
            || (allowMultipart && IsMultipart(bodyFormat)))
            return;

        throw new McpException(allowMultipart
            ? $"bodyFormat must be 'html', 'text' or 'multipart', not '{bodyFormat}'."
            : $"bodyFormat must be 'html' or 'text', not '{bodyFormat}'.");
    }

    private static int CountRecipients(List<string>? to, List<string>? cc, List<string>? bcc) =>
        (to?.Count ?? 0) + (cc?.Count ?? 0) + (bcc?.Count ?? 0);
}
