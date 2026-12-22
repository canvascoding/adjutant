using Adjutant.Core.Configuration;
using MailKit;
using MailKit.Search;
using Microsoft.AspNetCore.DataProtection;
using MimeKit;
using System.Security.Cryptography;
using System.Text.Json;

namespace Adjutant.Core.Providers;

public partial class ImapProviderService
{
    internal sealed record AddressUse(string Email, string Name, string Role, bool DifferentReply);
    internal sealed record Correspondence(DateTime Date, AddressUse[] Addresses);

    // Per mailbox and UIDVALIDITY. Never index body, subject, Bcc, files or drafts.
    // The IMAP connection lock also serializes refreshes of these files.
    internal async Task<List<Correspondence>> CorrespondentsAsync(string accountId, IDataProtectionProvider keys,
        List<string> warnings, string? folder, CancellationToken ct)
    {
        var cfg = await ResolveConfigAsync(accountId);
        var self = SenderAddress(cfg.Account);
        var root = Path.Combine(ConfigurationPaths.GetDataDirectory(), "correspondents");
        Directory.CreateDirectory(root);
        var rows = new List<Correspondence>();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        await WithImapAsync(cfg, async client =>
        {
            rows.Clear();
            warnings.Clear();
            var all = await DirectoryAsync(client, true, ct);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                var target = await FindFolderAsync(client, cfg, folder, all, warnings, ct);
                if (target == null) return false;
                all = [target];
            }
            foreach (var f in all.Where(f => Included(f, cfg) && !f.Attributes.HasFlag(FolderAttributes.Drafts)
                         && f.FullName != cfg.DraftsFolder && f.Name.ToLowerInvariant() is not ("drafts" or "entwürfe"))
                         .OrderByDescending(f => f.FullName == cfg.SentFolder).ThenByDescending(f => f == client.Inbox))
            {
                if (timer.Elapsed.TotalSeconds > 16)
                {
                    warnings.Add("Index incomplete. Continue with the remaining folder or repeat after indexing.");
                    break;
                }
                await f.OpenAsync(FolderAccess.ReadOnly, ct);
                var sent = f.FullName.Equals(cfg.SentFolder, StringComparison.OrdinalIgnoreCase) ||
                    f.Attributes.HasFlag(FolderAttributes.Sent);
                var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    accountId, cfg.Account.Owner, cfg.Account.OrganizationId, cfg.ImapHost, cfg.ImapPort,
                    cfg.Username, self, f.FullName, sent
                })));
                var file = Path.Combine(root, key + ".bin");
                var protector = keys.CreateProtector("Adjutant.MailHistory.v1", key, f.UidValidity.ToString());
                Dictionary<uint,Correspondence> index = [];
                if (File.Exists(file))
                {
                    try { index = JsonSerializer.Deserialize<Dictionary<uint,Correspondence>>(protector.Unprotect(await File.ReadAllBytesAsync(file, ct))) ?? []; }
                    catch (Exception ex) when (ex is CryptographicException or JsonException) { index = []; }
                }
                var ids = f.Count == 0 ? [] : (await f.SearchAsync(SearchQuery.NotDeleted.And(SearchQuery.NotDraft), ct))
                    .Select(u => u.Id).ToHashSet();
                var changed = false;
                foreach (var old in index.Keys.Where(id => !ids.Contains(id)).ToArray()) changed |= index.Remove(old);
                foreach (var batch in ids.Except(index.Keys).OrderDescending().Select(id => new UniqueId(id)).Chunk(300))
                {
                    if (timer.Elapsed.TotalSeconds > 16)
                    {
                        warnings.Add("Header indexing incomplete. Repeat to continue.");
                        break;
                    }
                    var headers = await f.FetchAsync(batch, MessageSummaryItems.Envelope |
                        MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate, ct);
                    foreach (var h in headers.Where(h => h.Envelope != null && batch.Contains(h.UniqueId)))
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
                        index[h.UniqueId.Id] = new((h.InternalDate ?? e.Date ?? DateTimeOffset.MinValue).UtcDateTime, uses.Values.ToArray());
                        changed = true;
                    }
                }
                if (changed)
                {
                    var temp = file + "." + Guid.NewGuid().ToString("N");
                    try
                    {
                        await File.WriteAllBytesAsync(temp, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(index)), ct);
                        File.Move(temp, file, true);
                    }
                    finally { File.Delete(temp); }
                }
                if (index.Count != ids.Count) warnings.Add("Incomplete folder. Refresh or narrow by folder.");
                rows.AddRange(index.Values);
            }
            return true;
        }, ct);
        return rows;
    }
}
