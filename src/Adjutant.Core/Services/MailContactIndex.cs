using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using static Adjutant.Core.Providers.ImapProviderService;

namespace Adjutant.Core.Services;

/// <summary>One writer per account. Readers always use a complete, immutable generation.</summary>
public sealed class MailContactIndex(IAccountRegistry registry, IAccountOwnerStatus owners,
    IImapProviderService service, IDataProtectionProvider keys, ILogger<MailContactIndex> logger)
{
    public sealed record Status(string State, DateTimeOffset? LastUpdate = null, DateTimeOffset? LastFull = null,
        int Completed = 0, int Total = 0, int Addresses = 0, long Bytes = 0, bool Stale = false);
    internal sealed record Snapshot(DateTimeOffset Updated, DateTimeOffset Full, DateTimeOffset Checked,
        Dictionary<string, FolderHistory> Folders);
    internal enum Work { None, Priority, Full, Check }
    private sealed class Entry(AccountInfo account)
    {
        public readonly AccountInfo Account = account;
        public volatile Snapshot? Current;
        public volatile Status Info = new("Waiting");
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Started;
        public int Requested;
        public DateTimeOffset Retry;
    }
    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim wake = new(0, 1);

    internal static bool Eligible(AccountInfo account, IAccountOwnerStatus owners) =>
        account.Provider.ToLowerInvariant() is "imap" or "imap-smtp" &&
        AccountActivity.IsActive(account) && AccountCapabilities.IsAllowed(account, AccountPermission.EmailRead) &&
        (account.Owner == null || owners.IsOwnerEnabled(account.Owner, account.OrganizationId));

    private Entry? Lookup(AccountInfo a) => Eligible(a, owners) && entries.TryGetValue(a.Id, out var e)
        && e.Account.HasSameConnection(a) ? e : null;

    public Status? GetStatus(AccountInfo account) => Lookup(account)?.Info;

    public bool Request(AccountInfo account)
    {
        var entry = Lookup(account);
        if (entry == null || entry.Info.State == "Updating" || Interlocked.Exchange(ref entry.Requested, 1) != 0)
            return false;
        try { wake.Release(); } catch (SemaphoreFullException) { }
        return true;
    }

    internal static Work Due(Snapshot? current, DateTimeOffset now, bool manual, TimeSpan priority, TimeSpan full)
    {
        if (current == null || current.Checked < new DateTimeOffset(now.UtcDateTime.Date.AddHours(2), TimeSpan.Zero)
                && now.UtcDateTime.Hour >= 2) return Work.Check;
        if (manual || now - current.Full >= full) return Work.Full;
        return now - current.Updated >= priority ? Work.Priority : Work.None;
    }

    public async Task RunAsync(TimeSpan priority, TimeSpan full, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                var active = registry.GetEnabledAccounts().Where(a => Eligible(a, owners)).ToArray();
                foreach (var pair in entries)
                    if (!active.Any(a => pair.Value.Account.HasSameConnection(a))) entries.TryRemove(pair.Key, out _);
                await Parallel.ForEachAsync(active, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = stopping },
                    async (account, ct) => await UpdateAsync(entries.GetOrAdd(account.Id, _ => new(account)), priority, full, ct));
            }
            catch (Exception ex) when (!stopping.IsCancellationRequested)
            {
                logger.LogWarning("Contact index scheduler failed ({Type})", ex.GetType().Name);
            }
            await wake.WaitAsync(TimeSpan.FromSeconds(Math.Min(10, priority.TotalSeconds)), stopping);
        }
    }

    private async Task CheckAccess(AccountInfo original)
    {
        var current = await registry.GetAccountAsync(original.Id);
        if (current == null || !Eligible(current, owners) || !original.HasSameConnection(current))
            throw new ProviderOperationException("Mailbox access changed.");
    }

    // Hash only non-secret identity for the filename. The protection purpose also
    // binds the contents to the effective account configuration, including credentials.
    private (string File, IDataProtector Protector) Storage(AccountInfo account)
    {
        var dir = Path.Combine(ConfigurationPaths.GetDataDirectory(), "correspondents");
        Directory.CreateDirectory(dir);
        var name = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { account.OrganizationId, account.Owner, account.Id })));
        var binding = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            account.ProviderConfig.OrderBy(p => p.Key, StringComparer.Ordinal))));
        return (Path.Combine(dir, name + ".snapshot"), keys.CreateProtector("Adjutant.ContactIndex.v2", name, binding));
    }

    private static Status Describe(Snapshot s, long bytes) => new("Current", s.Updated, s.Full,
        s.Folders.Count, s.Folders.Count, s.Folders.Values.SelectMany(f => f.Messages.Values)
            .SelectMany(m => m.Addresses).Select(a => a.Email).Distinct(StringComparer.OrdinalIgnoreCase).Count(), bytes);

    private async Task UpdateAsync(Entry e, TimeSpan priority, TimeSpan full, CancellationToken stopping)
    {
        var now = DateTimeOffset.UtcNow;
        var manual = Interlocked.Exchange(ref e.Requested, 0) != 0;
        if (!manual && now < e.Retry) return;
        var work = Due(e.Current, now, manual || !e.Started || e.Info.Stale, priority, full);
        if (work == Work.None) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        limit.CancelAfter(TimeSpan.FromMinutes(10));
        var ct = limit.Token;
        try
        {
            await CheckAccess(e.Account);
            var (file, protector) = Storage(e.Account);
            if (!e.Started && File.Exists(file))
            {
                try
                {
                    var bytes = await File.ReadAllBytesAsync(file, ct);
                    var saved = JsonSerializer.Deserialize<Snapshot>(protector.Unprotect(bytes));
                    if (saved != null)
                    {
                        e.Current = saved;
                        e.Info = Describe(saved, bytes.Length) with { Stale = true };
                        e.Ready.TrySetResult();
                        work = Due(saved, now, true, priority, full);
                    }
                }
                catch (Exception ex) when (ex is CryptographicException or JsonException)
                {
                    logger.LogInformation("Contact index binding changed or file invalid. Rebuilding.");
                }
            }
            e.Started = true;
            var imap = (ImapProviderService)service;
            var cfg = await imap.ResolveConfigAsync(e.Account.Id);
            if (!e.Account.HasSameConnection(cfg.Account)) throw new ProviderOperationException("Account changed.");
            var sources = await imap.ContactFoldersAsync(cfg, null, [], ct);
            if (sources.Length == 0) throw new ProviderOperationException("Empty folder listing.");
            var previous = e.Current;
            if (work == Work.Priority && (previous == null || !previous.Folders.Keys.ToHashSet()
                    .SetEquals(sources.Select(x => x.Path)))) work = Work.Full;
            var folders = work == Work.Priority ? new Dictionary<string, FolderHistory>(previous!.Folders) : [];
            var targets = sources.Where(f => work != Work.Priority || f.Priority).ToArray();
            e.Info = e.Info with { State = "Updating", Completed = 0, Total = targets.Length };
            foreach (var source in targets)
            {
                ct.ThrowIfCancellationRequested();
                var old = previous?.Folders.GetValueOrDefault(source.Path);
                folders[source.Path] = await imap.RefreshFolderAsync(cfg, source, old, () => CheckAccess(e.Account), ct);
                e.Info = e.Info with { Completed = e.Info.Completed + 1 };
            }
            await CheckAccess(e.Account);
            if (work == Work.Check)
            {
                // Check for renamed, reclassified or newly created folders during a long scan.
                var verified = await imap.ContactFoldersAsync(cfg, null, [], ct);
                if (!sources.ToHashSet().SetEquals(verified))
                    throw new ProviderOperationException("Contact folder listing changed during reconciliation.");
            }
            var end = DateTimeOffset.UtcNow;
            var next = new Snapshot(end, work == Work.Priority ? previous!.Full : end,
                work == Work.Check ? end : previous!.Checked, folders);
            var encrypted = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(next));
            var temp = file + "." + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllBytesAsync(temp, encrypted, ct);
                await CheckAccess(e.Account);
                File.Move(temp, file, true);
            }
            finally { File.Delete(temp); }
            e.Current = next;
            e.Info = Describe(next, encrypted.Length);
            logger.LogInformation("Contact index {Kind} complete, {Folders} folders, {Addresses} addresses",
                work, e.Info.Total, e.Info.Addresses);
        }
        catch (Exception ex) when (!stopping.IsCancellationRequested)
        {
            e.Info = e.Info with { State = "Retry pending", Stale = true };
            e.Retry = DateTimeOffset.UtcNow.AddSeconds(Math.Min(priority.TotalSeconds, 60));
            logger.LogWarning("Contact index refresh failed ({Type}). Retaining prior generation.", ex.GetType().Name);
        }
        finally { e.Ready.TrySetResult(); }
    }

    internal async Task<IEnumerable<Correspondence>> ReadAsync(AccountInfo account, string? folder,
        List<string> warnings, CancellationToken ct)
    {
        await CheckAccess(account);
        var entry = Lookup(account);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            var imap = (ImapProviderService)service;
            var cfg = await imap.ResolveConfigAsync(account.Id);
            if (!account.HasSameConnection(cfg.Account)) throw new ProviderOperationException("Account changed.");
            var targets = await imap.ContactFoldersAsync(cfg, folder, warnings, ct);
            if (targets.Length != 1) return [];
            var source = targets[0];
            var prior = entry?.Current?.Folders.GetValueOrDefault(source.Path);
            var fresh = await imap.RefreshFolderAsync(cfg, source, prior, () => CheckAccess(account), ct);
            return fresh.Messages.Values;
        }
        if (entry != null && entry.Current == null)
        {
            try { await entry.Ready.Task.WaitAsync(TimeSpan.FromSeconds(12), ct); }
            catch (TimeoutException) { }
        }
        await CheckAccess(account);
        if (entry?.Current is not { } current)
        {
            warnings.Add("The background contact index is not ready. Retry later or select a specific folder.");
            return [];
        }
        if (entry.Info.Stale || DateTimeOffset.UtcNow - current.Full > TimeSpan.FromMinutes(35))
            warnings.Add($"Last complete index from {current.Full:u}. Refresh pending.");
        return current.Folders.Values.SelectMany(f => f.Messages.Values);
    }
}
