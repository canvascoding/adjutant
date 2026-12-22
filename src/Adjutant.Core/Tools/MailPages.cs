using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;

namespace Adjutant.Core.Tools;

// Only compact list rows are retained. Recheck account permissions and the effective
// mailbox configuration on every request, including requests with a cursor.
internal static class MailPages
{
    internal const int Budget = 16 * 1024;
    internal sealed record Row(string AccountId, string Id, JsonElement? Data);
    internal sealed record Snapshot(string Scope, Row[] Rows, List<object> Warnings,
        DateTime Expires, int Bytes);
    private static readonly Dictionary<string, Snapshot> Pages = new();
    private static readonly Lock Gate = new();
    private static readonly Timer Cleanup = new(_ =>
    {
        lock (Gate)
            foreach (var key in Pages.Where(x => x.Value.Expires <= DateTime.UtcNow).Select(x => x.Key).ToArray())
                Pages.Remove(key);
    }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    private const int CacheBytes = 32 * 1024 * 1024;
    internal static string Scope(IEnumerable<AccountInfo> accounts, object filters) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            filters, accounts = accounts.OrderBy(a => a.Id).Select(a => new
            {
                a.Id, a.Owner, a.OrganizationId, a.Provider, a.ProviderId, a.ProviderConfig
            })
        })));

    internal static string Clip(string? value, int max)
    {
        if (value == null) return "";
        if (value.Length <= max) return value;
        return value[..(char.IsHighSurrogate(value[max-1]) ? max-1 : max)] + "…";
    }

    internal static async Task<string> Start(string scope, IEnumerable<EmailMessage> messages, List<object> warnings,
        int count, Dictionary<string, ImapProviderService> providers, CancellationToken ct)
    {
        var bytes = 0;
        var rows = new List<Row>();
        foreach (var e in messages.OrderByDescending(e => e.ReceivedDateTime)
                     .ThenBy(e => e.AccountId, StringComparer.Ordinal).ThenByDescending(e => e.Id, StringComparer.Ordinal))
        {
            var row = e.Folder == null && providers.ContainsKey(e.AccountId) ? (JsonElement?)null : Compact(e);
            bytes += 128 + 2 * e.Id.Length + (row.HasValue ? Encoding.UTF8.GetByteCount(row.Value.GetRawText()) : 0);
            if (bytes > CacheBytes / 2)
                throw new McpException("Too many results. Narrow by date or folder.");
            rows.Add(new(e.AccountId, e.Id, row));
        }
        var snapshot = new Snapshot(scope, rows.ToArray(), warnings, DateTime.UtcNow.AddMinutes(10), bytes);
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var result = await Render(snapshot, key, 0, count, providers, ct);
        if (result.More)
        {
            lock (Gate)
            {
                foreach (var pair in Pages.OrderBy(x => x.Value.Expires).ToArray())
                {
                    if (pair.Value.Expires > DateTime.UtcNow && Pages.Count < 128 &&
                        Pages.Values.Sum(s => s.Bytes) + bytes <= CacheBytes) break;
                    Pages.Remove(pair.Key);
                }
                Pages[key] = snapshot;
            }
        }
        return result.Text;
    }

    private static JsonElement Compact(EmailMessage e) => JsonSerializer.SerializeToElement(new
            {
                id = e.Id, accountId = e.AccountId, folder = e.Folder, subject = Clip(e.Subject, 360),
                from = Clip(e.From, 320), receivedDateTime = e.ReceivedDateTime,
                isRead = e.IsRead, hasAttachments = e.HasAttachments, isDraft = e.IsDraft, draftId = e.DraftId
            });

    internal static async Task<string> Continue(string scope, string cursor, int count,
        Dictionary<string, ImapProviderService> providers, CancellationToken ct)
    {
        var fields = cursor.Split('.', 2);
        Snapshot? page;
        int index;
        lock (Gate)
        {
            if (fields.Length != 2 || !Pages.TryGetValue(fields[0], out page) ||
                page.Scope != scope || page.Expires <= DateTime.UtcNow ||
                !int.TryParse(fields[1], out index) || index < 1 || index >= page.Rows.Length)
                throw new McpException("Invalid or expired cursor. Restart the search with the original filters.");
        }
        return (await Render(page, fields[0], index, count, providers, ct)).Text;
    }

    private static async Task<(string Text, bool More)> Render(Snapshot page, string key, int index, int count,
        Dictionary<string, ImapProviderService> providers, CancellationToken ct)
    {
        var warnings = page.Warnings.ToList();
        var size = Math.Min(Math.Min(count, 30), page.Rows.Length - index);
        var selected = page.Rows[index..(index+size)];
        var resolved = new Dictionary<(string, string), JsonElement>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        foreach (var group in selected.Where(x => x.Data == null).GroupBy(x => x.AccountId))
        {
            try
            {
                var batch = await providers[group.Key].ReadPageAsync(group.Key, group.Select(x => x.Id), limit.Token);
                foreach (var e in batch) resolved[(group.Key, e.Id)] = Compact(e);
                if (batch.Count != group.Count())
                    warnings.Add(new { accountId = group.Key, warning = "Mailbox changed. Restart for current results." });
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                throw new McpException("Could not read the page. Restart with a narrower range.");
            }
        }
        var rows = selected.Select(r => r.Data ?? resolved.GetValueOrDefault((r.AccountId, r.Id))).ToArray();
        if (JsonSerializer.SerializeToUtf8Bytes(warnings).Length > 4096)
            warnings = [new { warning = "Multiple failures. Search a specific account and folder." }];
        do
        {
            var more = index + size < page.Rows.Length;
            var emails = rows.Take(size).Where(r => r.ValueKind == JsonValueKind.Object).ToArray();
            var text = JsonSerializer.Serialize(new
            {
                returned = emails.Length, hasMore = more, nextCursor = more ? $"{key}.{index+size}" : null,
                searchComplete = warnings.Count == 0, emails,
                warnings = warnings.Count == 0 ? null : warnings
            });
            if (Encoding.UTF8.GetByteCount(text) <= Budget) return (text, more);
        } while (--size > 0);
        throw new McpException("Message identifiers exceed response limit. Narrow the search.");
    }
}
