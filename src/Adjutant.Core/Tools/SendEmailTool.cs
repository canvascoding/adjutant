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
/// MCP tool for sending emails
/// </summary>
[McpServerToolType]
public sealed class SendEmailTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    IAttachmentStore attachmentStore,
    ILogger<SendEmailTool> logger)
{
    [McpServerTool(ReadOnly = false, Destructive = true, OpenWorld = true, Idempotent = false), Description("Send an email, optionally with file attachments. If accountId is omitted, smart routing selects the account whose domains match the first recipient's email domain; if no match, the first configured account is used. Provide accountId explicitly to guarantee which account sends the message. To leave a message for the user to review and send themselves, use create_draft or create_response_draft instead.")]
    public async Task<string> SendEmail(
        [Description("Recipient email address(es). Supply as a JSON array of strings, e.g. [\"alice@example.com\"] or [\"alice@example.com\",\"bob@example.com\"].")] List<string> to,
        [Description("Email subject line")] string subject,
        [Description("Email body content. Use HTML when bodyFormat is 'html' (the default). Ignored when bodyFormat is 'multipart'.")] string body = "",
        [Description("Account ID to send from. Omit to use smart routing (matches recipient domain to account domains, then falls back to first account). Obtain from list_accounts.")] string? accountId = null,
        [Description("Body content format: 'html' (default), 'text', or 'multipart'. When 'multipart' is specified, provide textBody and htmlBody instead of body. Note: bodyFormat 'html' requires actual HTML markup; Markdown/plain text is not automatically converted to HTML.")] string bodyFormat = "html",
        [Description("CC recipient email addresses")] List<string>? cc = null,
        [Description("Optional file attachments as a JSON array. Each item must set EITHER \"attachmentId\" (preferred for anything non-trivial: upload the file via POST /attachments first to get the ID) OR \"base64Content\" (the raw bytes encoded as base64; use only for very small files). \"name\" is required when using base64Content and optional when using attachmentId. \"contentType\" is optional. Total decoded payload per message must stay under 25 MB; Microsoft 365 and Outlook.com cap each individual attachment at 3 MB. Examples: [{\"attachmentId\":\"AbCd...\"}] or [{\"name\":\"x.pdf\",\"base64Content\":\"...\"}].")] List<OutboundEmailAttachment>? attachments = null,
        [Description("Plain-text body for multipart/alternative messages. Required when bodyFormat is 'multipart'.")] string? textBody = null,
        [Description("HTML body for multipart/alternative messages. Required when bodyFormat is 'multipart'. Must contain actual HTML markup.")] string? htmlBody = null,
        [Description("BCC recipient email addresses. Not visible to the other recipients.")] List<string>? bcc = null)
    {
        // Strip CDATA wrappers if present (LLMs sometimes wrap content in XML CDATA)
        body = StripCdataWrapper(body);
        if (textBody != null) textBody = StripCdataWrapper(textBody);
        if (htmlBody != null) htmlBody = StripCdataWrapper(htmlBody);

        // Validate multipart parameters
        if (bodyFormat.Equals("multipart", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(textBody) || string.IsNullOrEmpty(htmlBody))
                throw new McpException("Both 'textBody' and 'htmlBody' are required when bodyFormat is 'multipart'.");
        }

        if (to is null || to.Count == 0)
            throw new McpException("At least one recipient address is required in the 'to' field.");

        OutboundAttachmentResolver.ValidateShapes(attachments);

        var toJoined = string.Join(", ", to);

        // Recipient addresses and the subject line are personal data, so the log records only
        // how many recipients there are.
        logger.LogInformation("Sending email: recipients={RecipientCount}, accountId={AccountId}",
            to.Count + (cc?.Count ?? 0) + (bcc?.Count ?? 0), accountId);

        // Determine which account to use
        Models.AccountInfo account;
        if (!string.IsNullOrEmpty(accountId))
        {
            // Explicit account specified
            account = await ToolGuard.RequireAccountAsync(
                accountRegistry, accountId, Models.AccountPermission.EmailSend);
        }
        else
        {
            Models.AccountInfo? selected = null;

            // Smart routing only ever considers enabled accounts permitted to send, so a domain
            // match on a disabled or read-only account falls through to the next candidate.
            var matchingAccounts = new List<Models.AccountInfo>();
            var recipientDomain = to[0].Split('@').LastOrDefault();
            if (!string.IsNullOrEmpty(recipientDomain))
            {
                matchingAccounts = ToolGuard.FilterByPermission(
                    accountRegistry.GetAccountsByDomain(recipientDomain).Where(AccountActivity.IsActive),
                    Models.AccountPermission.EmailSend, logger, "send_email");

                if (matchingAccounts.Count == 1)
                {
                    selected = matchingAccounts[0];
                    logger.LogInformation("Smart routing selected account {AccountId} based on domain {Domain}",
                        selected.Id, recipientDomain);
                }
                else if (matchingAccounts.Count > 1)
                {
                    // Multiple matches, use first one (could enhance with priority logic)
                    selected = matchingAccounts.First();
                    logger.LogInformation("Smart routing selected account {AccountId} from {Count} matches",
                        selected.Id, matchingAccounts.Count);
                }
            }

            // If still no account, use default (first that permits sending)
            if (selected == null)
            {
                selected = ToolGuard.FilterByPermission(
                    accountRegistry.GetEnabledAccounts(), Models.AccountPermission.EmailSend, logger, "send_email")
                    .FirstOrDefault();
            }

            if (selected == null)
                throw new McpException(
                    "No enabled account permits sending email. Use list_accounts to see each account's permissions.");

            account = selected;
        }

        // A refused send must leave single-use attachments available for retry, so they are
        // resolved only after every check that can refuse the call.
        var resolvedAttachments = attachments is { Count: > 0 }
            ? OutboundAttachmentResolver.Resolve(attachmentStore, attachments)
            : null;

        try
        {
            // Send email
            var provider = providerFactory.GetProvider(account.Provider);
            var messageId = await provider.SendEmailAsync(
                account.Id, toJoined, subject, body, bodyFormat, cc, resolvedAttachments,
                textBody, htmlBody, bcc, CancellationToken.None);

            var result = new
            {
                success = true,
                messageId = messageId,
                accountUsed = account.Id
            };

            logger.LogInformation("Sent email from account {AccountId} to {RecipientCount} recipient(s)", account.Id, to.Count);

            return JsonSerializer.Serialize(result, new JsonSerializerOptions
            {
                WriteIndented = true
            });
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in send_email tool");
            throw ToolGuard.Failure("send email", ex);
        }
    }

    /// <summary>
    /// Strips CDATA wrappers from content if present.
    /// LLMs sometimes wrap HTML content in XML CDATA sections which are not valid HTML.
    /// </summary>
    private static string StripCdataWrapper(string content)
    {
        if (string.IsNullOrEmpty(content))
            return content;

        var trimmed = content.Trim();
        
        // Check for CDATA wrapper: <![CDATA[...]]>
        if (trimmed.StartsWith("<![CDATA[", StringComparison.OrdinalIgnoreCase) &&
            trimmed.EndsWith("]]>", StringComparison.Ordinal))
        {
            return trimmed[9..^3]; // Remove "<![CDATA[" (9 chars) and "]]>" (3 chars)
        }

        return content;
    }
}
