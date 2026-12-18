using System.ComponentModel;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.Core.Tools;

// Retain the old name so existing clients get actionable guidance instead of a missing tool.
[McpServerToolType]
public sealed class ReviewedMailTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accounts)
{
    [McpServerTool(Name = "send_email", ReadOnly = false, Destructive = true, OpenWorld = true, Idempotent = false)]
    [Description("Direct delivery is disabled. Use create_draft with an explicit accountId, then send_draft for human review.")]
    public async Task<string> SendEmail(string accountId)
    {
        ToolGuard.RequireNonEmpty(accountId, nameof(accountId));
        await ToolGuard.RequireAccountAsync(accounts, accountId, Models.AccountPermission.EmailSend);
        throw new McpException("Direct delivery disabled. Use create_draft and send_draft with an explicit accountId.");
    }
}
