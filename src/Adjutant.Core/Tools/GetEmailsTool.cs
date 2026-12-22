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
/// MCP tool for getting emails
/// </summary>
[McpServerToolType]
public sealed class GetEmailsTool(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry accountRegistry,
    IProviderServiceFactory providerFactory,
    ILogger<GetEmailsTool> logger)
{
    [McpServerTool(ReadOnly = true, Destructive = false, OpenWorld = true, Idempotent = true), Description("Follow nextCursor with unchanged filters if needed. Get recent emails from one or all accounts, sorted newest first. Returns id, accountId, subject, from, receivedDateTime, isRead, hasAttachments, isDraft, draftId (the id the draft tools take; null unless isDraft). Use get_email_details for full body content. Use accountId from list_accounts to scope to a specific account.")]
    public async Task<string> GetEmails(
        [Description("Account ID to query, or omit for all accounts. Obtain from list_accounts.")] string? accountId = null,
        [Description("Page size across accounts (default 15, capped at 30)")] int count = 15,
        [Description("If true, only return unread emails")] bool unreadOnly = false,
        [Description("Folder to read instead of the default view: 'inbox', 'archive', 'trash', 'spam', 'drafts', 'sentitems' (aliases 'deleteditems'='trash', 'junkemail'='spam'), or a folder ID (Microsoft), label ID (Google) or folder name (IMAP). Use this to find a message after move_email.")] string? folder = null,
        [Description("nextCursor from this listing, with unchanged filters.")] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Getting emails: accountId={AccountId}, count={Count}, unreadOnly={UnreadOnly}, folder={Folder}",
            accountId, count, unreadOnly, folder);

        // A failed account is reported here rather than being indistinguishable from one with no data.
        var warnings = new List<object>();

        // Determine which accounts to query
        List<AccountInfo> validAccounts;
        if (string.IsNullOrEmpty(accountId))
        {
            validAccounts = ToolGuard.GetFanOutAccounts(accountRegistry, warnings);
            if (validAccounts.Count > 0)
            {
                // Skip accounts that don't permit email reads — the caller asked for "all
                // accounts", and a scoped-out account simply isn't part of that set.
                validAccounts = ToolGuard.FilterByPermission(
                    validAccounts, AccountPermission.EmailRead, logger, "get_emails");
                if (validAccounts.Count == 0)
                    throw ToolGuard.NoPermittedAccounts(AccountPermission.EmailRead);
            }
        }
        else
        {
            validAccounts = new List<AccountInfo>
            {
                await ToolGuard.RequireAccountAsync(accountRegistry, accountId, AccountPermission.EmailRead)
            };
        }

        if (count < 1) throw new McpException("Use a positive count.");
        var scope = MailPages.Scope(validAccounts, new { tool = nameof(GetEmailsTool), accountId, unreadOnly, folder });
        var imapProviders = new System.Collections.Concurrent.ConcurrentDictionary<string, Adjutant.Core.Providers.ImapProviderService>();
        var last = cursor == null ? null : MailPages.Resume(scope, cursor);
        if (cursor != null && last == null)
        {
            foreach (var a in validAccounts)
                if (providerFactory.GetProvider(a.Provider) is Adjutant.Core.Providers.ImapProviderService service)
                    imapProviders[a.Id] = service;
            return await MailPages.Continue(scope, cursor, count, new(imapProviders), cancellationToken);
        }

        var pending = new System.Collections.Concurrent.ConcurrentDictionary<string, Adjutant.Core.Providers.ImapProviderService.Scan>();
        if (last != null)
        {
            validAccounts = validAccounts.Where(a => last.Pending.ContainsKey(a.Id)).ToList();
            warnings.AddRange(last.Warnings.Where(w => w is not MailPages.Progress));
        }
        try
        {
            // Query all accounts in parallel
            var tasks = validAccounts.Select(async account =>
            {
                try
                {
                    var provider = providerFactory.GetProvider(account!.Provider);
                    if (provider is Adjutant.Core.Providers.ImapProviderService imap)
                    {
                        imapProviders[account.Id] = imap;
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        limit.CancelAfter(TimeSpan.FromSeconds(25));
                        var page = await imap.SearchMailboxAsync(account.Id, "", 50000, null, null,
                            string.IsNullOrWhiteSpace(folder) ? "inbox" : folder, null, null, null, null,
                            0, unreadOnly, null, limit.Token, last?.Pending.GetValueOrDefault(account.Id));
                        if (page.Next != null) pending[account.Id] = page.Next;
                        lock (warnings)
                            foreach (var warning in page.Warnings)
                                warnings.Add(page.Next != null && warning.StartsWith("Incomplete search.", StringComparison.Ordinal)
                                    ? new MailPages.Progress(account.Id, warning) : (object)new { accountId = account.Id, warning });
                        return (IEnumerable<EmailMessage>)page.Messages;
                    }
                    var emails = await provider.GetEmailsAsync(account.Id, 100, unreadOnly, folder, cancellationToken);
                    var rows = emails.ToList();
                    if (rows.Count >= 100)
                        lock (warnings) warnings.Add(new { accountId = account.Id, warning = "Provider limit reached. Narrow the search." });
                    return rows;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error getting emails from account {AccountId}", account!.Id);
                    lock (warnings)
                    {
                        warnings.Add(new { accountId = account.Id, error = ToolGuard.DescribeAccountFailure(ex, "emails") });
                    }
                    return Enumerable.Empty<EmailMessage>();
                }
            });

            var results = await Task.WhenAll(tasks);
            return await MailPages.Start(scope, results.SelectMany(e => e), warnings, count, new(imapProviders), cancellationToken,
                new(pending), last == null ? 0 : last.Prior + last.Rows.Length);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            logger.LogError(ex, "Error in get_emails tool");
            throw ToolGuard.Failure("get emails", ex);
        }
    }
}
