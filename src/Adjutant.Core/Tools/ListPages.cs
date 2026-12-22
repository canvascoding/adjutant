using Adjutant.Core.Models;
using ModelContextProtocol;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Adjutant.Core.Tools;

// Scope is reconstructed after the normal account checks, never accepted from a client.
public static class PageCaller
{
    private static readonly AsyncLocal<string?> Current = new();
    public static string? Id { get => Current.Value; set => Current.Value = value; }
}

internal static class ListPages
{
    internal const string Instructions = " Follow nextCursor with unchanged filters when more matches are needed. Stop on a unique match. searchComplete=false means partial coverage. Ask before choosing ambiguous recipients.";
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
    internal static string Token(string id, int offset)
    {
        var prefix = $"{id}.{offset}";
        return prefix + "." + Convert.ToHexString(HMACSHA256.HashData(Key, Encoding.ASCII.GetBytes(prefix)))[..32];
    }

    internal static (string Id, int Offset) Parse(string cursor)
    {
        if (cursor.Length <= 128 && cursor.Split('.') is [var id, var raw, _] &&
            int.TryParse(raw, out var offset) && offset > 0 &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(cursor), Encoding.UTF8.GetBytes(Token(id, offset))))
            return (id, offset);
        throw Invalid();
    }

    internal static McpException Invalid() => new("Invalid or expired cursor. Restart the search with the original filters.");
    private sealed record Page(string Scope, string Field, byte[][] Items, Dictionary<string, object?> Meta,
        object[] Warnings, DateTime Until, int Bytes);
    private static readonly Dictionary<string, Page> Cache = [];
    private static readonly Lock Gate = new();
    private const int Capacity = 32 * 1024 * 1024;
    private static readonly Timer Cleanup = new(_ =>
    {
        lock (Gate)
            foreach (var key in Cache.Where(p => p.Value.Until <= DateTime.UtcNow).Select(p => p.Key).ToArray())
                Cache.Remove(key);
    }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

    internal static string Scope(IEnumerable<AccountInfo> accounts, object filters, int count)
    {
        if (count < 1) throw new McpException("Use a positive page size.");
        return MailPages.Scope(accounts, filters);
    }

    internal static string Continue(string scope, string cursor, int count)
    {
        var (key, offset) = Parse(cursor);
        Page page;
        lock (Gate)
        {
            if (!Cache.TryGetValue(key, out var found) || found.Scope != scope ||
                found.Until <= DateTime.UtcNow || offset >= found.Items.Length) throw Invalid();
            page = found;
        }
        return Render(page, key, offset, count).Text;
    }

    internal static string Start<T>(string scope, string field, IEnumerable<T> items, int count,
        List<object> warnings, Dictionary<string, object?>? meta = null)
    {
        var bytes = 1024;
        var rows = new List<byte[]>();
        foreach (var item in items)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(item, JsonSerializerOptions.Web);
            if (data.Length > MailPages.Budget - 1024 || (bytes += data.Length + 48) > Capacity / 2)
                throw new McpException("Results exceed the page cache. Narrow the search or omit optional details.");
            rows.Add(data);
        }
        var issues = warnings.Take(6).ToArray();
        if (JsonSerializer.SerializeToUtf8Bytes(issues).Length > 2048)
            issues = [new { warning = "Multiple failures. Narrow the search." }];
        var page = new Page(scope, field, rows.ToArray(), meta ?? [], issues, DateTime.UtcNow.AddMinutes(10), bytes);
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var result = Render(page, key, 0, count);
        if (result.More)
        {
            lock (Gate)
            {
                while (Cache.Count >= 128 || Cache.Values.Sum(p => p.Bytes) + bytes > Capacity)
                    Cache.Remove(Cache.MinBy(p => p.Value.Until).Key);
                Cache.Add(key, page);
            }
        }
        return result.Text;
    }

    private static (string Text, bool More) Render(Page page, string key, int offset, int count)
    {
        if (count < 1) throw new McpException("Use a positive page size.");
        var max = page.Field switch { "folders" => 100, "attachments" => 50, _ => 30 };
        var take = Math.Min(Math.Min(max, count), page.Items.Length - offset);
        do
        {
            var more = offset + take < page.Items.Length;
            var data = new Dictionary<string, object?>(page.Meta)
            {
                ["returned"] = take, ["hasMore"] = more, ["nextCursor"] = more ? Token(key, offset + take) : null,
                ["totalMatches"] = page.Warnings.Length == 0 ? page.Items.Length : null,
                ["searchComplete"] = page.Warnings.Length == 0,
                ["warnings"] = page.Warnings.Length == 0 ? null : page.Warnings,
                [page.Field] = page.Items.AsSpan(offset, take).ToArray().Select(b => JsonSerializer.Deserialize<JsonElement>(b))
            };
            var json = JsonSerializer.SerializeToUtf8Bytes(data);
            if (json.Length <= (page.Field == "attachments" ? 8192 : MailPages.Budget)) return (Encoding.UTF8.GetString(json), more);
        } while (--take > 0);
        throw new McpException("Single result exceeds the page limit. Omit optional details.");
    }
}
