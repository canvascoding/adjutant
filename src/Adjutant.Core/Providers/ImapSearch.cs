using Adjutant.Core.Services;
using Adjutant.Core.Models;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using System.Runtime.CompilerServices;

namespace Adjutant.Core.Providers;

public partial class ImapProviderService
{
    // Access is serialized by WithImapAsync. Reconnects and account changes retire the cache.
    private readonly ConditionalWeakTable<ImapClient, FolderCache> _directories = new();
    private sealed record FolderCache(DateTime Expires, IMailFolder[] Folders);
    internal sealed record FolderInfo(string Path, string Name, string Separator, bool Selectable, bool Included);

    private async Task<IMailFolder[]> DirectoryAsync(ImapClient client, bool refresh, CancellationToken ct)
    {
        if (!refresh && _directories.TryGetValue(client, out var cached) && cached.Expires > DateTime.UtcNow)
            return cached.Folders;
        var folders = new List<IMailFolder>();
        if (client.Inbox is { } inbox) folders.Add(inbox);
        foreach (var ns in client.PersonalNamespaces)
            folders.AddRange(await client.GetFoldersAsync(ns, false, ct));
        var all = folders.DistinctBy(f => f.FullName).OrderBy(f => f.FullName, StringComparer.Ordinal).ToArray();
        _directories.AddOrUpdate(client, new(DateTime.UtcNow.AddMinutes(2), all));
        return all;
    }

    private static bool Selectable(IMailFolder f) =>
        (f.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0;

    private static bool Included(IMailFolder f, ImapAccountConfig cfg)
    {
        if (!Selectable(f)) return false;
        // Namespace roots can point to themselves. Only walk strictly shorter ancestors.
        var previousLength = int.MaxValue;
        for (var node = f; node != null && node.FullName.Length > 0; node = node.ParentFolder)
        {
            if (node.FullName.Length >= previousLength) return false;
            previousLength = node.FullName.Length;
            if ((node.Attributes & (FolderAttributes.Trash | FolderAttributes.Junk)) != 0 ||
                node.FullName.Equals(cfg.TrashFolder, StringComparison.OrdinalIgnoreCase) ||
                node.FullName.Equals(cfg.JunkFolder, StringComparison.OrdinalIgnoreCase) ||
                node.Name.ToLowerInvariant() is "trash" or "spam" or "junk" or "papierkorb" or "gelöscht" or "deleted items")
                return false;
        }
        return true;
    }

    internal async Task<FolderInfo[]> ListFoldersAsync(string accountId, bool refresh, CancellationToken ct)
    {
        var cfg = await ResolveConfigAsync(accountId);
        return await WithImapAsync(cfg, async client =>
            (await DirectoryAsync(client, refresh, ct)).Select(f => new FolderInfo(f.FullName, f.Name,
                f.DirectorySeparator == '\0' ? "" : f.DirectorySeparator.ToString(), Selectable(f), Included(f, cfg))).ToArray(), ct);
    }

    private static async Task<IMailFolder?> FindFolderAsync(ImapClient client, ImapAccountConfig cfg,
        string name, IMailFolder[] folders, List<string> warnings, CancellationToken ct)
    {
        if (MailFolderAliases.TryParse(name, out _))
        {
            try { return await ResolveFolderAsync(client, cfg, name, ct); }
            catch (Exception ex) when (ex is FolderNotFoundException or ProviderOperationException) { }
        }
        var exact = folders.FirstOrDefault(f => f.FullName == name);
        if (exact != null) return exact;
        var matches = folders.Where(f => f.FullName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 1) return matches[0];
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 4).Take(12).ToArray();
        var suggestions = folders.Select(f => (f.FullName, score: words.Count(w =>
            f.FullName.Contains(w, StringComparison.OrdinalIgnoreCase)) +
            (f.FullName.Contains(name, StringComparison.OrdinalIgnoreCase) ? 20 : 0)))
            .Where(x => x.score > 0).OrderByDescending(x => x.score).Take(8).Select(x => x.FullName);
        warnings.Add("Folder not found or ambiguous. Use list_mail_folders and the full path. Suggestions: " +
            string.Join(" | ", suggestions));
        return null;
    }

    // Large result sets need only immutable IDs and dates for sorting. Fetch the
    // envelope and MIME structure just for the current page, never the mail body.
    internal async Task<List<EmailMessage>> ReadPageAsync(string accountId, IEnumerable<string> ids, CancellationToken ct)
    {
        var cfg = await ResolveConfigAsync(accountId);
        return await WithImapAsync(cfg, async client =>
        {
            var results = new List<EmailMessage>();
            foreach (var group in ids.Select(ParseEmailId).GroupBy(k => (k.Folder, k.UidValidity)))
            {
                var f = await OpenFolderAsync(client, group.Key.Folder, FolderAccess.ReadOnly, ct);
                if (f.UidValidity != group.Key.UidValidity) continue;
                var batch = group.Select(x => new UniqueId(x.Uid)).ToArray();
                var summaries = await f.FetchAsync(batch, EnvelopeItems & ~MessageSummaryItems.Headers, ct);
                results.AddRange(summaries.Where(x => x.Envelope != null && batch.Contains(x.UniqueId))
                    .Select(x => SummaryToEmail(x, f.FullName, f.UidValidity, accountId)));
            }
            return results;
        }, ct);
    }

    internal sealed record Scan(string[] Paths, int Index, uint? Validity = null, uint? Before = null);
    internal async Task<(List<EmailMessage> Messages, List<string> Warnings, Scan? Next)> SearchMailboxAsync(
        string accountId, string query, int count, DateTime? from, DateTime? to, string? folder,
        string? sender, string? recipient, string? subject, string? body, int folderOffset, bool unreadOnly, bool? hasAttachments, CancellationToken ct, Scan? resume = null)
    {
        var cfg = await ResolveConfigAsync(accountId);
        var filter = string.IsNullOrWhiteSpace(query) ? SearchQuery.All :
            SearchQuery.SubjectContains(query).Or(SearchQuery.BodyContains(query)).Or(SearchQuery.HeaderContains("From", query))
                .Or(SearchQuery.HeaderContains("To", query)).Or(SearchQuery.HeaderContains("Cc", query));
        if (!string.IsNullOrWhiteSpace(sender)) filter = filter.And(SearchQuery.HeaderContains("From", sender));
        if (!string.IsNullOrWhiteSpace(recipient)) filter = filter.And(SearchQuery.HeaderContains("To", recipient).Or(SearchQuery.HeaderContains("Cc", recipient)));
        if (!string.IsNullOrWhiteSpace(subject)) filter = filter.And(SearchQuery.SubjectContains(subject));
        if (!string.IsNullOrWhiteSpace(body)) filter = filter.And(SearchQuery.BodyContains(body));
        if (unreadOnly) filter = filter.And(SearchQuery.NotSeen);
        if (from.HasValue) filter = filter.And(SearchQuery.DeliveredAfter(from.Value.Date));
        if (to.HasValue) filter = filter.And(SearchQuery.DeliveredBefore(to.Value.Date.AddDays(1)));

        return await WithImapAsync(cfg, async client =>
        {
            var results = new List<EmailMessage>();
            var warnings = new List<string>();
            var folders = await DirectoryAsync(client, resume == null && string.IsNullOrWhiteSpace(folder), ct);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                var target = await FindFolderAsync(client, cfg, folder, folders, warnings, ct);
                if (target == null) return (results, warnings, (Scan?)null);
                folders = [target];
            }
            else
            {
                folders = folders.Where(f => Included(f, cfg))
                    .OrderByDescending(f => query.Length > 0 && f.FullName.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(f => f == client.Inbox)
                    .ThenByDescending(f => f.Attributes.HasFlag(FolderAttributes.Archive) ||
                        f.Name is "Archiv" or "Archive").ToArray();
            }

            var paths = resume?.Paths ?? folders.Select(f => f.FullName).ToArray();
            if (resume != null)
            {
                var byPath = folders.ToDictionary(f => f.FullName);
                if (paths.Any(p => !byPath.ContainsKey(p)))
                    throw new ProviderOperationException("Folder list changed. Restart the search.");
                folders = paths.Select(p => byPath[p]).ToArray();
                folderOffset = resume.Index;
            }
            Scan? next = null;
            // A single large BODY search can exceed the page budget. Interrupt that command
            // without discarding earlier matches. An explicitly targeted folder gets the full timeout.
            using var page = CancellationTokenSource.CreateLinkedTokenSource(ct);
            page.CancelAfter(TimeSpan.FromSeconds(resume != null || !string.IsNullOrWhiteSpace(folder) ? 21 : 12));
            for (int i = folderOffset; i < folders.Length; i++)
            {
                if (i - folderOffset >= 200 || page.IsCancellationRequested)
                {
                    ct.ThrowIfCancellationRequested();
                    warnings.Add($"Incomplete search. Pass nextCursor with unchanged filters to continue through {folders.Length} folders.");
                    next = new(paths, i);
                    break;
                }
                var f = folders[i];
                var before = i == resume?.Index ? resume.Before : null;
                var validity = i == resume?.Index ? resume.Validity : null;
                try
                {
                    await f.OpenAsync(FolderAccess.ReadOnly, page.Token);
                    if (validity.HasValue && validity != f.UidValidity)
                        throw new ProviderOperationException("Mailbox changed. Restart the search.");
                    validity = f.UidValidity;
                    if (f.Count == 0) continue;
                    var ids = await f.SearchAsync(filter, page.Token);
                    var defer = ids.Count > 30;
                    var upperBound = before;
                    var items = defer ? MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate
                        : EnvelopeItems & ~MessageSummaryItems.Headers;
                    if (hasAttachments.HasValue) items |= MessageSummaryItems.BodyStructure;
                    foreach (var batch in ids.Where(u => !upperBound.HasValue || u.Id < upperBound).OrderByDescending(u => u.Id).Chunk(hasAttachments.HasValue ? 250 : 1000))
                    {
                        var summaries = await f.FetchAsync(batch, items, page.Token);
                        var requested = batch.ToHashSet();
                        if (summaries.Count(s => requested.Contains(s.UniqueId) && (defer || s.Envelope != null)) != batch.Length)
                            warnings.Add("Mailbox changed during the scan. Restart for current results.");
                        foreach (var summary in summaries.Where(s => requested.Contains(s.UniqueId) && (defer || s.Envelope != null))
                            .OrderByDescending(s => s.UniqueId.Id))
                        {
                            if (hasAttachments.HasValue && summary.Attachments.Any() != hasAttachments.Value) continue;
                            if (results.Count == count)
                            {
                                return (results, warnings, new Scan(paths, i, validity, before));
                            }
                            before = summary.UniqueId.Id;
                            results.Add(defer ? new EmailMessage
                            {
                                AccountId = accountId, Id = FormatEmailId(f.FullName, f.UidValidity, summary.UniqueId.Id),
                                ReceivedDateTime = (summary.InternalDate ?? DateTimeOffset.MinValue).UtcDateTime
                            } : SummaryToEmail(summary, f.FullName, f.UidValidity, accountId));
                        }
                    }
                }
                catch (Exception ex) when (page.IsCancellationRequested && !ct.IsCancellationRequested &&
                    (ex is OperationCanceledException || IsConnectionException(ex)))
                {
                    next = new(paths, i, validity, before);
                    if (resume != null && resume.Index == i && resume.Before == before)
                        throw new ProviderOperationException("Folder search timed out again. Narrow by date or filter.");
                    warnings.Add("Incomplete search. Pass nextCursor to resume inside the interrupted folder. " +
                        $"Only for legacy clients, search this folder separately then use folderOffset={i + 1}.");
                    break;
                }
                catch (Exception ex) when (ex is ImapCommandException or FolderNotFoundException or UnauthorizedAccessException)
                {
                    warnings.Add($"Could not search folder: {f.FullName}");
                }
            }
            return (results.OrderByDescending(m => m.ReceivedDateTime).Take(count).ToList(), warnings, next);
        }, ct);
    }
}
