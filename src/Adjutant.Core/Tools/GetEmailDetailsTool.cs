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
/// MCP tool for getting full email content including body and attachments
/// </summary>
[McpServerToolType]
public sealed class GetEmailDetailsTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<GetEmailDetailsTool> logger)
{
    [McpServerTool(ReadOnly = true, Destructive = false, OpenWorld = true, Idempotent = true), Description("Open only relevant hits. metadata omits body, preview returns 1000 characters, full returns body chunks. Follow nextOffset in full mode only when needed. Attachment metadata only. Pass nextAttachmentCursor as attachmentCursor separately from body offsets. Both accountId and emailId are required — obtain them from the accountId and id fields returned by get_emails or search_emails.")]
    public async Task<string> GetEmailDetails(
        [Description("Required. Account ID that owns the email. Obtain from the accountId field returned by get_emails or search_emails.")] string accountId,
        [Description("Required. Email ID — pass as parameter name 'emailId' (NOT 'messageId'). Use the value from the 'id' field returned by get_emails or search_emails.")] string emailId,
        [Description("metadata, preview or full (default).")] string mode = "full",
        [Description("Use nextOffset from the preceding response for the same email.")] int offset = 0,
        CancellationToken cancellationToken = default, int attachmentCount = 20, string? attachmentCursor = null)
    {
        logger.LogInformation("Getting email details: accountId={AccountId}, emailId={EmailId}",
            accountId, emailId);

        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        ToolGuard.RequireNonEmpty(emailId, nameof(emailId));
        var account = await ToolGuard.RequireAccountAsync(
            accountRegistry, accountId, AccountPermission.EmailRead);

        try
        {
            var provider = providerFactory.GetProvider(account.Provider);
            var email = await provider.GetEmailDetailsAsync(accountId, emailId, cancellationToken);

            if (email == null)
                throw new McpException($"Email '{emailId}' not found in account '{accountId}'");

            var text = email.Body ?? "";
            if (mode is not ("metadata" or "preview" or "full") || offset < 0 || offset > text.Length ||
                offset != 0 && mode != "full" || offset < text.Length && char.IsLowSurrogate(text[offset]))
                throw new McpException("Choose metadata, preview or full. Use nextOffset with full only.");
            var end = offset + Math.Min(text.Length - offset, mode switch { "metadata" => 0, "preview" => 1000, _ => 8000 });
            if (end > offset && char.IsHighSurrogate(text[end-1])) end--;
            if (attachmentCount is < 1 or > 50) throw new McpException("Choose 1–50 attachments per page.");
            var scope = ListPages.Scope([account], new { tool = "attachments", accountId, emailId }, attachmentCount);
            var part = JsonSerializer.Deserialize<JsonElement>(attachmentCursor != null
                ? ListPages.Continue(scope, attachmentCursor, attachmentCount)
                : ListPages.Start(scope, "attachments", email.Attachments.Select(a => new
                {
                    name = a.Name, size = a.Size, contentType = a.ContentType, attachmentId = a.AttachmentId
                }), attachmentCount, []));
            object Response() => new
            {
                id = email.Id,
                accountId = email.AccountId,
                subject = email.Subject,
                from = email.From,
                fromName = email.FromName,
                to = email.To,
                cc = email.Cc,
                body = text[offset..end],
                mode, offset, hasMore = end < text.Length,
                nextOffset = end < text.Length ? (int?)end : null,
                bodyFormat = email.BodyFormat,
                receivedDateTime = email.ReceivedDateTime,
                isRead = email.IsRead,
                hasAttachments = email.HasAttachments,
                isDraft = email.IsDraft,
                draftId = email.DraftId,
                attachments = part.GetProperty("attachments"),
                totalAttachments = part.GetProperty("totalMatches"),
                nextAttachmentCursor = part.GetProperty("nextCursor")
            };

            logger.LogInformation("Retrieved email details for {EmailId} from account {AccountId}",
                emailId, accountId);

            while (true)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(Response());
                if (bytes.Length <= MailPages.Budget) return System.Text.Encoding.UTF8.GetString(bytes);
                if (end - offset <= 2)
                    throw new McpException("Message metadata exceeds the response limit.");
                end = offset + (end - offset) / 2;
                if (char.IsHighSurrogate(text[end-1])) end--;
            }
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in get_email_details tool");
            throw ToolGuard.Failure("get email details", ex);
        }
    }
}
