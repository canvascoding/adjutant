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
        int Completed = 0, int Total = 0, int Addresses = 0, long Bytes = 0, bool Stale = false, int Messages = 0);
    internal sealed record Snapshot(DateTimeOffset Updated, DateTimeOffset Full, DateTimeOffset Checked,
        Dictionary<string, FolderHistory> Folders)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public Correspondence[] Summary { get; init; } = [];
    }
    public sealed record Schedule(int Priority = 5, int Full = 30, bool Paused = false)
    {
        public bool Valid => Priority is >= 1 and <= 60 && Full >= Priority && Full <= 720;
    }
    public sealed record Run(DateTimeOffset End, double Seconds, bool Failed, long Traffic,
        int Commands, int Headers, int Removed, int Skipped, long Written, string? Extensions);
    public sealed record Dashboard(Schedule Settings, DateTimeOffset? Next, Run[] Runs);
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
        public volatile Schedule Settings = new();
        public volatile Run[] History = [];
        public DateTimeOffset? Next;
        public int Failures;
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

    public Dashboard? Metrics(AccountInfo account)
    {
        var e = Lookup(account);
        if (e == null) return null;
        lock (e) return new(e.Settings, e.Next, e.History.Where(r => r.End > DateTimeOffset.UtcNow.AddDays(-1)).ToArray());
    }

    public bool Configure(AccountInfo account, Schedule schedule)
    {
        var e = Lookup(account);
        if (e == null || !schedule.Valid) return false;
        lock (e)
        {
            var (file, protector) = Storage(account);
            var temp = file + ".settings.tmp";
            File.WriteAllBytes(temp, protector.CreateProtector("schedule").Protect(JsonSerializer.SerializeToUtf8Bytes(schedule)));
            File.Move(temp, file + ".settings", true);
            e.Settings = schedule;
        }
        try { wake.Release(); } catch (SemaphoreFullException) { }
        return true;
    }

    public bool Request(AccountInfo account, bool rebuild = false)
    {
        var entry = Lookup(account);
        if (entry == null || entry.Info.State == "Updating" || Interlocked.CompareExchange(ref entry.Requested, rebuild ? 2 : 1, 0) != 0)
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

    internal static Correspondence[] Summarize(IEnumerable<FolderHistory> folders, HashSet<string>? filter = null)
    {
        return folders.SelectMany(f => f.Messages.Values)
            .SelectMany(m => m.Addresses.Select(a => (m.Date, Address: a)))
            .Where(x => filter == null || filter.Contains(x.Address.Email))
            .GroupBy(x => x.Address.Email, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var name = g.Where(x => x.Address.Name.Length > 0).DefaultIfEmpty().MaxBy(x => x.Date).Address?.Name ?? "";
                var search = ContactText.Fold(g.Key + " " + string.Join(" ", g.Select(x => x.Address.Name).Distinct()));
                return new Correspondence(g.Max(x => x.Date), [new SummaryUse(g.Key, name,
                    g.Any(x => x.Address.DifferentReply), search, g.Count(),
                    g.Count(x => x.Address.Role == "sentTo"), g.Count(x => x.Address.Role == "receivedFrom"),
                    g.Count(x => x.Address.Role == "cc"), g.Count(x => x.Address.Role == "replyTo" || x.Address.DifferentReply))]);
            }).ToArray();
    }

    // Retain unchanged address aggregates. Removing the last reference in one
    // folder can still leave another copy in an archive or in Sent.
    internal static Correspondence[] UpdateSummary(Snapshot? prior, Dictionary<string, FolderHistory> folders)
    {
        if (prior == null) return Summarize(folders.Values);
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in folders.Keys.Union(prior.Folders.Keys))
        {
            var old = prior.Folders.GetValueOrDefault(path)?.Messages;
            var fresh = folders.GetValueOrDefault(path)?.Messages;
            if (ReferenceEquals(old, fresh)) continue;
            MarkChanges(old, fresh);
            MarkChanges(fresh, old);
        }
        void MarkChanges(Dictionary<uint, Correspondence>? before, Dictionary<uint, Correspondence>? after)
        {
            if (before == null) return;
            foreach (var (uid, message) in before)
                if (!ReferenceEquals(message, after?.GetValueOrDefault(uid)))
                    foreach (var address in message.Addresses) touched.Add(address.Email);
        }
        if (touched.Count == 0) return prior.Summary;
        if (touched.Count > prior.Summary.Length / 2) return Summarize(folders.Values);
        return prior.Summary.Where(m => !touched.Contains(m.Addresses[0].Email))
            .Concat(Summarize(folders.Values, touched)).ToArray();
    }

    private static Status Describe(Snapshot s, long bytes) => new("Current", s.Updated, s.Full,
        s.Folders.Count, s.Folders.Count, s.Summary.Length, bytes, Messages: s.Folders.Values.Sum(f => f.Messages.Count));

    private async Task UpdateAsync(Entry e, TimeSpan priority, TimeSpan full, CancellationToken stopping)
    {
        var now = DateTimeOffset.UtcNow;
        var request = Interlocked.Exchange(ref e.Requested, 0);
        var manual = request > 0;
        var rebuilding = request == 2;
        if (!manual && now < e.Retry) return;
        if (!manual && e.Started && e.Settings.Paused)
        {
            e.Info = e.Info with { State = "Paused", Stale = true };
            lock (e) e.Next = null;
            return;
        }
        if (priority >= TimeSpan.FromMinutes(1))
        {
            priority = TimeSpan.FromMinutes(e.Settings.Priority);
            full = TimeSpan.FromMinutes(e.Settings.Full);
        }
        if (e.Current is { } current)
        {
            var night = new DateTimeOffset(now.UtcDateTime.Date.AddHours(2), TimeSpan.Zero);
            if (night <= current.Checked) night = night.AddDays(1);
            lock (e) e.Next = new[] { current.Updated + priority, current.Full + full, night }.Min();
        }
        var work = Due(e.Current, now, manual || !e.Started || e.Info.Stale, priority, full);
        if (work == Work.None) return;
        var metrics = new IndexMetrics();
        IndexMetrics.Active.Value = metrics;
        long written = 0;
        var failed = false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        limit.CancelAfter(TimeSpan.FromMinutes(10));
        var ct = limit.Token;
        try
        {
            await CheckAccess(e.Account);
            var (file, protector) = Storage(e.Account);
            if (!e.Started && File.Exists(file + ".settings"))
            {
                try
                {
                    var settings = JsonSerializer.Deserialize<Schedule>(protector.CreateProtector("schedule")
                        .Unprotect(await File.ReadAllBytesAsync(file + ".settings", ct)));
                    if (settings is { Valid: true }) e.Settings = settings;
                }
                catch (Exception ex) when (ex is CryptographicException or JsonException)
                {
                    e.Settings = new(Paused: true);
                }
            }
            if (!e.Started && File.Exists(file))
            {
                try
                {
                    var bytes = await File.ReadAllBytesAsync(file, ct);
                    var saved = JsonSerializer.Deserialize<Snapshot>(protector.Unprotect(bytes));
                    if (saved != null)
                    {
                        saved = saved with { Summary = Summarize(saved.Folders.Values) };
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
            if (e.Settings.Paused && !manual)
            {
                e.Info = e.Info with { State = "Paused", Stale = true };
                return;
            }
            if (rebuilding) work = Work.Check;
            var imap = (ImapProviderService)service;
            var cfg = await imap.ResolveConfigAsync(e.Account.Id);
            if (!e.Account.HasSameConnection(cfg.Account)) throw new ProviderOperationException("Account changed.");
            var previous = rebuilding ? null : e.Current;
            var sources = work == Work.Priority
                ? previous!.Folders.Where(p => p.Value.Priority).Select(p => new ContactFolder(p.Key, p.Value.Sent, true)).ToArray()
                : await imap.ContactFoldersAsync(cfg, null, [], ct);
            if (sources.Length == 0) throw new ProviderOperationException("Empty folder listing.");
            var folders = work == Work.Priority ? new Dictionary<string, FolderHistory>(previous!.Folders) : [];
            var targets = sources.Where(f => work != Work.Priority || f.Priority).ToArray();
            e.Info = e.Info with { State = "Updating", Completed = 0, Total = targets.Length };
            foreach (var source in targets)
            {
                ct.ThrowIfCancellationRequested();
                var old = previous?.Folders.GetValueOrDefault(source.Path);
                folders[source.Path] = await imap.RefreshFolderAsync(cfg, source, old, () => CheckAccess(e.Account), ct, work == Work.Check);
                e.Info = e.Info with { Completed = e.Info.Completed + 1 };
            }
            await CheckAccess(e.Account);
            if (work == Work.Check)
            {
                // Check for renamed, reclassified or newly created folders during a long scan.
                var verified = await imap.ContactFoldersAsync(cfg, null, [], ct);
                if (!sources.Select(f => (f.Path, f.Sent, f.Priority)).ToHashSet().SetEquals(verified.Select(f => (f.Path, f.Sent, f.Priority))))
                    throw new ProviderOperationException("Contact folder listing changed during reconciliation.");
            }
            var end = DateTimeOffset.UtcNow;
            var next = new Snapshot(end, work == Work.Priority ? previous!.Full : end,
                work == Work.Check ? end : previous!.Checked, folders);
            var changed = previous == null || previous.Folders.Count != folders.Count ||
                folders.Any(p => !previous.Folders.TryGetValue(p.Key, out var old) ||
                    !ReferenceEquals(p.Value.Messages, old.Messages));
            if (changed)
            {
                next = next with { Summary = UpdateSummary(previous, folders) };
                var encrypted = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(next));
                var temp = file + "." + Guid.NewGuid().ToString("N");
                try
                {
                    await File.WriteAllBytesAsync(temp, encrypted, ct);
                    await CheckAccess(e.Account);
                    File.Move(temp, file, true);
                    written = encrypted.Length;
                }
                finally { File.Delete(temp); }
            }
            else next = next with { Summary = previous!.Summary };
            await CheckAccess(e.Account);
            e.Current = next;
            e.Info = Describe(next, changed ? written : e.Info.Bytes);
            if (work == Work.Check || previous == null) RetireLegacy(cfg, next);
            e.Failures = 0;
            e.Retry = default;
            logger.LogInformation("Contact index {Kind} complete, {Folders} folders, {Addresses} addresses, {Commands} commands, {Traffic} bytes, {Written} bytes written, extensions {Features}",
                work, e.Info.Total, e.Info.Addresses, metrics.Commands, metrics.Bytes, written, metrics.Capabilities);
        }
        catch (Exception ex) when (!stopping.IsCancellationRequested)
        {
            e.Info = e.Info with { State = "Retry pending", Stale = true };
            failed = true;
            e.Retry = DateTimeOffset.UtcNow.AddSeconds(Math.Min(900, Math.Min(priority.TotalSeconds, 60) * (1 << Math.Min(e.Failures++, 4))));
            lock (e) e.Next = e.Retry;
            logger.LogWarning("Contact index refresh failed ({Type}). Retaining prior generation.", ex.GetType().Name);
        }
        finally
        {
            IndexMetrics.Active.Value = null;
            var end = DateTimeOffset.UtcNow;
            lock (e)
                e.History = [new Run(end, (end - now).TotalSeconds, failed, metrics.Bytes,
                    metrics.Commands, metrics.Headers, metrics.Removed, metrics.Skipped, written, metrics.Capabilities),
                    .. e.History.Where(r => r.End > end.AddDays(-1)).Take(1439)];
            e.Ready.TrySetResult();
        }
    }

    // Only retire authenticated, reproducible v1 cache files for this exact mailbox.
    private void RetireLegacy(ImapAccountConfig cfg, Snapshot current)
    {
        var root = Path.Combine(ConfigurationPaths.GetDataDirectory(), "correspondents");
        foreach (var (path, history) in current.Folders)
        {
            var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                accountId = cfg.Account.Id, cfg.Account.Owner, cfg.Account.OrganizationId, cfg.ImapHost,
                cfg.ImapPort, cfg.Username, self = SenderAddress(cfg.Account), FullName = path, sent = history.Sent
            })));
            var file = Path.Combine(root, key + ".bin");
            if (!File.Exists(file)) continue;
            try
            {
                keys.CreateProtector("Adjutant.MailHistory.v1", key, history.Validity.ToString())
                    .Unprotect(File.ReadAllBytes(file));
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException)
            {
                logger.LogDebug("Legacy contact cache retained.");
            }
        }
    }

    internal async Task<IEnumerable<Correspondence>> ReadAsync(AccountInfo account, string? folder,
        List<string> warnings, CancellationToken ct, bool aggregate = false)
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
        if (entry.Info.Stale || DateTimeOffset.UtcNow - current.Full > TimeSpan.FromMinutes(entry.Settings.Full + 5))
            warnings.Add($"Last complete index from {current.Full:u}. Refresh pending.");
        return aggregate ? current.Summary : current.Folders.Values.SelectMany(f => f.Messages.Values);
    }
}
