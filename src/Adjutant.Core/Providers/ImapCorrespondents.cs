using Adjutant.Core.Models;
using Adjutant.Core.Services;
using MailKit;
using MailKit.Search;
using MimeKit;

namespace Adjutant.Core.Providers;

public partial class ImapProviderService
{
    internal record AddressUse(string Email, string Name, string Role, bool DifferentReply);
    internal sealed record SummaryUse(string Email, string Name, bool DifferentReply, string Search,
        int Occurrences, int Sent, int Received, int Copies, int Replies)
        : AddressUse(Email, Name, "summary", DifferentReply);
    internal sealed record Correspondence(DateTime Date, AddressUse[] Addresses);
    internal sealed record FolderHistory(uint Validity, bool Sent, Dictionary<uint, Correspondence> Messages,
        ulong ModSeq = 0, bool Priority = false);
    internal sealed record ContactFolder(string Path, bool Sent, bool Priority, uint Validity = 0, ulong ModSeq = 0);

    private static bool ContactSource(IMailFolder f, ImapAccountConfig cfg) =>
        Included(f, cfg) && !f.Attributes.HasFlag(FolderAttributes.Drafts)
        && !string.Equals(f.FullName, cfg.DraftsFolder, StringComparison.OrdinalIgnoreCase)
        && f.Name.ToLowerInvariant() is not ("drafts" or "entwürfe");

    internal async Task<ContactFolder[]> ContactFoldersAsync(ImapAccountConfig cfg, string? folder,
        List<string> warnings, CancellationToken ct)
    {
        return await WithImapAsync(cfg, async client =>
        {
            IndexMetrics.Active.Value?.RecordCapabilities(client.Capabilities);
            var flags = MailKit.Net.Imap.ImapCapabilities.ListStatus | MailKit.Net.Imap.ImapCapabilities.CondStore;
            var optimized = folder == null && client.Capabilities.HasFlag(flags);
            IMailFolder[] all;
            if (optimized)
            {
                var folders = new List<IMailFolder>();
                foreach (var ns in client.PersonalNamespaces)
                    folders.AddRange(await client.GetFoldersAsync(ns, StatusItems.UidValidity | StatusItems.HighestModSeq, false, ct));
                all = folders.Append(client.Inbox).OfType<IMailFolder>().DistinctBy(f => f.FullName).ToArray();
            }
            else all = await DirectoryAsync(client, true, ct);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                var target = await FindFolderAsync(client, cfg, folder, all, warnings, ct);
                if (target == null) return Array.Empty<ContactFolder>();
                if (!ContactSource(target, cfg))
                    warnings.Add("The selected folder is excluded from contact history.");
                all = [target];
            }
            return all.Where(f => ContactSource(f, cfg)).Select(f =>
            {
                var sent = f.FullName.Equals(cfg.SentFolder, StringComparison.OrdinalIgnoreCase) ||
                    f.Attributes.HasFlag(FolderAttributes.Sent);
                return new ContactFolder(f.FullName, sent, sent || f == client.Inbox ||
                    f.FullName.Equals(cfg.InboxFolder, StringComparison.OrdinalIgnoreCase),
                    optimized ? f.UidValidity : 0, optimized ? f.HighestModSeq : 0);
            }).OrderByDescending(f => f.Priority).ToArray();
        }, ct);
    }

    // Release the pooled connection between folders and between header batches.
    // Re-open read-only and recheck UIDVALIDITY since a foreground call can select another folder.
    internal async Task<FolderHistory> RefreshFolderAsync(ImapAccountConfig cfg, ContactFolder source,
        FolderHistory? previous, Func<Task> checkAccess, CancellationToken ct, bool verify = false)
    {
        await checkAccess();
        var stats = IndexMetrics.Active.Value;
        if (!verify && Unchanged(previous, source.Validity, source.ModSeq, source))
        {
            if (stats != null) stats.Skipped++;
            return previous!;
        }
        var (validity, modSeq, ids) = await WithImapAsync(cfg, async client =>
        {
            var f = await OpenFolderAsync(client, source.Path, FolderAccess.ReadOnly, ct);
            if (!ContactSource(f, cfg)) throw new ProviderOperationException("Contact folder changed.");
            stats?.RecordCapabilities(client.Capabilities);
            var seq = client.Capabilities.HasFlag(MailKit.Net.Imap.ImapCapabilities.CondStore) ? f.HighestModSeq : 0;
            if (!verify && Unchanged(previous, f.UidValidity, seq, source))
                return (f.UidValidity, seq, (HashSet<uint>?)null);
            var matches = f.Count == 0 ? [] : (await f.SearchAsync(SearchQuery.NotDeleted.And(SearchQuery.NotDraft), ct))
                .Select(u => u.Id).ToHashSet();
            return (f.UidValidity, seq, matches);
        }, ct);

        if (ids == null)
        {
            if (stats != null) stats.Skipped++;
            return previous!;
        }
        if (previous != null && previous.Validity == validity && previous.Sent == source.Sent &&
            previous.Priority == source.Priority && previous.Messages.Count == ids.Count && ids.SetEquals(previous.Messages.Keys))
        {
            if (stats != null) stats.Skipped++;
            return previous.ModSeq == modSeq ? previous : previous with { ModSeq = modSeq };
        }
        var index = previous != null && previous.Validity == validity && previous.Sent == source.Sent
            ? previous.Messages.Where(pair => ids.Contains(pair.Key)).ToDictionary()
            : new Dictionary<uint, Correspondence>();
        if (stats != null) stats.Removed += (previous?.Messages.Count ?? 0) - index.Count;
        foreach (var batch in ids.Except(index.Keys).Select(id => new UniqueId(id)).Chunk(300))
        {
            await checkAccess();
            var headers = await WithImapAsync(cfg, async client =>
            {
                var f = await OpenFolderAsync(client, source.Path, FolderAccess.ReadOnly, ct);
                if (validity != f.UidValidity) throw new ProviderOperationException("Contact folder changed.");
                return await f.FetchAsync(batch, MessageSummaryItems.Envelope |
                    MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate, ct);
            }, ct);
            if (stats != null) stats.Headers += headers.Count;
            var requested = batch.ToHashSet();
            foreach (var h in headers.Where(h => h.Envelope != null && requested.Contains(h.UniqueId)))
                index[h.UniqueId.Id] = DescribeCorrespondence(h, SenderAddress(cfg.Account), source.Sent);
        }
        if (index.Count != ids.Count) throw new ProviderOperationException("Incomplete header batch.");
        return new(validity, source.Sent, index, modSeq, source.Priority);
    }

    internal static bool Unchanged(FolderHistory? prior, uint validity, ulong seq, ContactFolder source) =>
        prior != null && seq != 0 && validity != 0 && prior.ModSeq == seq && prior.Validity == validity &&
        prior.Sent == source.Sent && prior.Priority == source.Priority;

    private static Correspondence DescribeCorrespondence(IMessageSummary h, string self, bool sent)
    {
        var e = h.Envelope!;
        var uses = new Dictionary<string, AddressUse>(StringComparer.OrdinalIgnoreCase);
        void Add(InternetAddressList list, string role)
        {
            foreach (var m in list.Mailboxes)
            {
                if (string.IsNullOrWhiteSpace(m.Address) || !m.Address.Contains('@') ||
                    m.Address.Length > 320 || m.Address.Any(char.IsControl) ||
                    m.Address.Equals(self, StringComparison.OrdinalIgnoreCase)) continue;
                var different = role == "replyTo" && !e.From.Mailboxes.Any(a =>
                    a.Address.Equals(m.Address, StringComparison.OrdinalIgnoreCase));
                if (!uses.TryAdd(m.Address, new(m.Address, m.Name ?? "", role, different)) && different)
                    uses[m.Address] = uses[m.Address] with { DifferentReply = true };
            }
        }
        Add(e.From, sent ? "from" : "receivedFrom");
        Add(e.To, sent ? "sentTo" : "to");
        Add(e.Cc, "cc");
        Add(e.ReplyTo, "replyTo");
        return new((h.InternalDate ?? e.Date ?? DateTimeOffset.MinValue).UtcDateTime, uses.Values.ToArray());
    }
}
