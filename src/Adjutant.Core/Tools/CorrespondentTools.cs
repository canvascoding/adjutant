using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using System.ComponentModel;

namespace Adjutant.Core.Tools;

[McpServerToolType]
public sealed class CorrespondentTools(
    [FromKeyedServices(McpAccountRegistry.ServiceKey)] IAccountRegistry registry,
    IProviderServiceFactory providers, MailContactIndex index, ILogger<CorrespondentTools> logger)
{
    [McpServerTool(ReadOnly = true, Destructive = false, OpenWorld = false, Idempotent = true),
     Description("Find unsaved or past correspondents by name, address or domain in IMAP headers including Sent, To, Cc and Reply-To. Does not read address books. Never trust a display name or an alternate Reply-To. Global results use the background index. Check searchComplete. Specify folder for a live check." + ListPages.Instructions)]
    public Task<string> SearchEmailContacts(string query, string? accountId = null, int count = 15,
        DateTime? fromDate = null, DateTime? toDate = null, string? folder = null, CancellationToken cancellationToken = default, string? cursor = null)
        => Find(query, accountId, count, fromDate, toDate, folder, false, cursor, cancellationToken);

    [McpServerTool(ReadOnly = true, Destructive = false, OpenWorld = false, Idempotent = true),
     Description("Resolve a name, company, domain or email against granted address books and IMAP history. accountId scopes mail only. Dates and folder filter history. Prefer saved entries. Ask the user about ambiguity, alternate Reply-To or uncertain identity. No address is verified by frequency. Never auto-save or send." + ListPages.Instructions)]
    public Task<string> ResolveContact(string query, string? accountId = null, int count = 15,
        DateTime? fromDate = null, DateTime? toDate = null, string? folder = null, CancellationToken cancellationToken = default, string? cursor = null)
        => Find(query, accountId, count, fromDate, toDate, folder, true, cursor, cancellationToken);

    private sealed class Candidate(string email)
    {
        public string Email = email;
        public string Name = "";
        public string Company = "";
        public int Sent, Received, Copies, Replies, Messages;
        public bool Saved, Alternate, Match, Exact;
        public DateTime? Last;
        public int Rank => (Saved ? 10000 : 0) + (Sent > 0 ? 1000 : 0) +
            (Received > 0 ? 500 : 0) + (Sent > 0 && Received > 0 ? 300 : 0) +
            (Copies > 0 ? 250 : 0) + (Alternate && Sent == 0 ? -300 : 0) + Math.Min(100, Messages) +
            (Last is DateTime d ? Math.Clamp(100 - (DateTime.UtcNow - d).Days / 7, 0, 100) : 0);
    }

    private async Task<string> Find(string query, string? accountId, int count, DateTime? fromDate,
        DateTime? toDate, string? folder, bool resolve, string? cursor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length is < 2 or > 200 ||
            count is < 1 or > 30 || fromDate > toDate)
            throw new McpException("Use 2–200 characters, count 1–30 and an ordered date range.");
        var normalized = ContactText.Fold(query.Trim());
        var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Matches(string value)
        {
            var folded = ContactText.Fold(value);
            return words.All(w => folded.Contains(w, StringComparison.Ordinal));
        }
        var all = registry.GetEnabledAccounts().ToList();
        var mail = string.IsNullOrEmpty(accountId)
            ? ToolGuard.FilterByPermission(all, AccountPermission.EmailRead, logger, "search_email_contacts")
            : [await ToolGuard.RequireAccountAsync(registry, accountId, AccountPermission.EmailRead)];
        var books = resolve ? ToolGuard.FilterByPermission(all, AccountPermission.ContactsRead, logger, "resolve_contact") : [];
        if (resolve && books.Count == 0) throw ToolGuard.NoPermittedAccounts(AccountPermission.ContactsRead);
        var scope = ListPages.Scope(mail.Concat(books), new { tool = resolve ? "resolve_contact" : "search_email_contacts",
            accountId, query, fromDate, toDate, folder, mailIds = mail.Select(a => a.Id).Order(), bookIds = books.Select(a => a.Id).Order() }, count);
        if (cursor != null) return ListPages.Continue(scope, cursor, count);
        var candidates = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<object>();
        Candidate Entry(string address)
        {
            if (!candidates.TryGetValue(address, out var item)) candidates[address] = item = new(address);
            return item;
        }
        foreach (var book in books)
        {
            try
            {
                var saved = (await providers.GetProvider(book.Provider).GetContactsAsync(book.Id, 20001, ct)).ToList();
                if (saved.Count >= 20001) warnings.Add(new { accountId = book.Id, warning = "Address book limit reached." });
                foreach (var c in saved)
                foreach (var address in c.EmailAddresses.Where(a => !string.IsNullOrWhiteSpace(a.Address)))
                {
                    var item = Entry(address.Address.Trim());
                    item.Saved = true;
                    item.Exact |= ContactText.Fold(c.DisplayName) == normalized;
                    item.Name = c.DisplayName;
                    item.Company = c.CompanyName ?? "";
                    item.Match |= Matches($"{item.Name} {item.Email} {item.Company}");
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                warnings.Add(new { accountId = book.Id, error = ToolGuard.DescribeAccountFailure(ex, "contacts") });
            }
        }
        var queried = false;
        foreach (var account in mail)
        {
            try
            {
                if (providers.GetProvider(account.Provider) is not ImapProviderService) continue;
                queried = true;
                var issues = new List<string>();
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(24));
                var aggregate = fromDate == null && toDate == null && string.IsNullOrWhiteSpace(folder);
                var rows = await index.ReadAsync(account, folder, issues, limit.Token, aggregate);
                foreach (var issue in issues.Distinct().Take(3)) warnings.Add(new { accountId = account.Id, warning = MailPages.Clip(issue, 300) });
                foreach (var row in rows.Where(r => !(r.Date.Date < fromDate?.Date || r.Date.Date > toDate?.Date)))
                foreach (var use in row.Addresses)
                {
                    var summary = use as ImapProviderService.SummaryUse;
                    var match = summary == null ? Matches($"{use.Name} {use.Email}") :
                        words.All(w => summary.Search.Contains(w, StringComparison.Ordinal));
                    if (!match && aggregate && !candidates.ContainsKey(use.Email)) continue;
                    var item = Entry(use.Email);
                    item.Match |= match;
                    item.Exact |= !item.Saved && ContactText.Fold(use.Name) == normalized;
                    if (!item.Saved && use.Name.Length > 0 && (item.Name.Length == 0 || item.Last < row.Date))
                        item.Name = use.Name;
                    item.Messages += summary?.Occurrences ?? 1;
                    item.Sent += summary?.Sent ?? 0;
                    item.Received += summary?.Received ?? 0;
                    item.Copies += summary?.Copies ?? 0;
                    item.Replies += summary?.Replies ?? 0;
                    if (use.Role == "sentTo") item.Sent++;
                    if (use.Role == "receivedFrom") item.Received++;
                    if (use.Role == "cc") item.Copies++;
                    if (summary == null && (use.Role == "replyTo" || use.DifferentReply)) item.Replies++;
                    item.Alternate |= use.DifferentReply;
                    if (item.Last == null || item.Last < row.Date) item.Last = row.Date;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                warnings.Add(new { accountId = account.Id, error = ToolGuard.DescribeAccountFailure(ex, "emails") });
            }
        }
        if (!queried) throw new McpException("Select an enabled IMAP account with email read permission.");
        var matches = candidates.Values.Where(x => x.Match)
            .OrderByDescending(x => x.Email.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => x.Exact).ThenByDescending(x => x.Saved)
            .ThenByDescending(x => x.Rank).ThenByDescending(x => x.Last).ThenBy(x => x.Email, StringComparer.Ordinal).ToList();
        var contacts = matches.Select(x => new
        {
            name = MailPages.Clip(x.Name, 120), email = x.Email, company = MailPages.Clip(x.Company, 100),
            source = x.Saved ? x.Messages > 0 ? "address_book_and_email_history" : "address_book" : "email_history",
            inAddressBook = x.Saved ? true : resolve && warnings.Count == 0 ? false : (bool?)null,
            messageCount = x.Messages, lastContact = x.Last, sentTo = x.Sent, receivedFrom = x.Received,
            cc = x.Copies, replyTo = x.Replies, differentReplyTo = x.Alternate
        }).ToList();
        return ListPages.Start(scope, "contacts", contacts, count, warnings,
            new() { ["ambiguous"] = matches.Count > 1 });
    }
}
