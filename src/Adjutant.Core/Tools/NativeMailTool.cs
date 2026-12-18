using System.ComponentModel;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

/// <summary>Do not expose the upstream tool's automatic sender selection to ChatGPT.</summary>
[McpServerToolType]
public sealed class NativeMailTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry registry,
    IProviderServiceFactory providers, MailApprovals approvals, SendEmailTool sender)
{
    [McpServerTool(Name = "send_email", ReadOnly = false, Destructive = true, OpenWorld = true, Idempotent = false)]
    [Description("Send a new email immediately from the selected account. Only on explicit user instruction. " +
        "Use create_draft for review and create_response_draft then send_draft for threaded replies or forwards. " +
        "Use attachmentId from import_chatgpt_file or get_email_attachment. Do not retry on uncertain delivery.")]
    public async Task<string> SendEmail(string accountId, List<string> to, string subject, string body = "",
        string bodyFormat = "text", List<string>? cc = null, List<string>? bcc = null,
        List<OutboundEmailAttachment>? attachments = null, string? textBody = null, string? htmlBody = null)
    {
        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        var account = await ToolGuard.RequireAccountAsync(registry, accountId, AccountPermission.EmailSend);
        if (!approvals.AllowsDirect(account) || providers.GetProvider(account.Provider) is not Providers.ImapProviderService)
            throw new McpException("Select an IMAP account authorized for direct delivery.");
        if (bodyFormat is not ("text" or "html" or "multipart"))
            throw new McpException("Use text, html or multipart.");
        return await sender.SendEmail(to, subject, body, account.Id, bodyFormat, cc, attachments, textBody, htmlBody, bcc);
    }
}
