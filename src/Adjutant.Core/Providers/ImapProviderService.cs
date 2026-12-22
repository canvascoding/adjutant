using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.Core.Utilities;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Text;
using System.Collections.Concurrent;
using System.Net.Sockets;

namespace Adjutant.Core.Providers;

/// <summary>
/// Provider service for any IMAP/SMTP-accessible mailbox. Email-only — calendar and
/// contact methods throw <see cref="NotSupportedException"/>. Defaults are tuned for
/// Gmail (host names, sent/trash folders) but every value can be overridden per
/// account, so the provider works for any IMAP host.
/// </summary>
public partial class ImapProviderService : IImapProviderService, IAsyncDisposable, IDisposable
{
    public const string DefaultImapHost = "imap.gmail.com";
    public const int DefaultImapPort = 993;
    public const string DefaultSmtpHost = "smtp.gmail.com";
    public const int DefaultSmtpPort = 587;
    public const string DefaultInbox = "INBOX";
    public const string DefaultSent = "[Gmail]/Sent Mail";
    public const string DefaultTrash = "[Gmail]/Trash";
    public const string DefaultJunk = "[Gmail]/Spam";

    private const string ProviderName = "imap";

    private const MessageSummaryItems EnvelopeItems =
        MessageSummaryItems.Envelope |
        MessageSummaryItems.Flags |
        MessageSummaryItems.UniqueId |
        MessageSummaryItems.BodyStructure |
        MessageSummaryItems.InternalDate |
        MessageSummaryItems.Headers;

    private readonly IAccountRegistry _accountRegistry;
    private readonly PasswordProtector _passwordProtector;
    private readonly IOptionsMonitor<AdjutantConfiguration> _configuration;
    private readonly ILogger<ImapProviderService> _logger;

    // Gmail (and most IMAP hosts) cap the number of simultaneous connections per
    // account and aggressively throttle repeated AUTHENTICATE attempts. Opening a
    // fresh, separately-authenticated connection on every call — and closing it
    // abruptly via Dispose() without a graceful LOGOUT — leaves connection slots
    // lingering server-side, so a burst of calls exhausts the limit and stalls the
    // next AUTHENTICATE. Instead we keep one authenticated connection per account,
    // reuse it across calls, and dispose it gracefully. A per-account gate
    // serializes access because a single ImapClient can only run one command at a time.
    private readonly ConcurrentDictionary<string, PooledImapConnection> _imapConnections = new(StringComparer.OrdinalIgnoreCase);
    private readonly MailApprovals? _approvals;
    private volatile bool _disposed;

    public ImapProviderService(
        IAccountRegistry accountRegistry,
        PasswordProtector passwordProtector,
        IOptionsMonitor<AdjutantConfiguration> configuration,
        ILogger<ImapProviderService> logger,
        MailApprovals? approvals = null)
    {
        _accountRegistry = accountRegistry;
        _passwordProtector = passwordProtector;
        _configuration = configuration;
        _logger = logger;
        _approvals = approvals;
        OpenImap = OpenImapAsync;
        accountRegistry.OnAccountChanged(Invalidate);
    }

    /// <summary>Opens and authenticates an IMAP connection. Tests replace it with a fake.</summary>
    internal Func<ImapAccountConfig, CancellationToken, Task<ImapClient>> OpenImap { get; set; }

    /// <summary>
    /// Closes the pooled connection of an account that was removed or reconfigured. A call that
    /// holds the connection now finishes first; the next call opens a new connection.
    /// </summary>
    internal void Invalidate(string accountId)
    {
        _approvals?.Invalidate(accountId);
        if (_disposed || !_imapConnections.TryRemove(accountId, out var conn))
            return;

        conn.Retired = true;
        _ = CloseRetiredAsync(conn);
    }

    private async Task CloseRetiredAsync(PooledImapConnection conn)
    {
        try
        {
            await conn.Gate.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            await EvictClientAsync(conn);
        }
        finally
        {
            conn.Gate.Release();
        }
    }

    // ── ID encoding ──────────────────────────────────────────────────

    /// <summary>
    /// Encodes a stable, portable email ID as <c>folder/uidvalidity/uid</c>. Folder names
    /// containing literal slashes (Gmail uses <c>[Gmail]/Trash</c> etc.) are preserved as-is —
    /// parsing splits on the last two slashes so internal slashes inside the folder name
    /// don't confuse it.
    /// </summary>
    public static string FormatEmailId(string folder, uint uidValidity, uint uid) =>
        $"{folder}/{uidValidity}/{uid}";

    /// <summary>
    /// Parses an ID created by <see cref="FormatEmailId"/>. Throws if the format is invalid —
    /// callers must surface a user-facing error rather than silently misinterpret.
    /// </summary>
    public static (string Folder, uint UidValidity, uint Uid) ParseEmailId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("Email ID is required.", nameof(id));

        var lastSlash = id.LastIndexOf('/');
        if (lastSlash <= 0)
            throw new ProviderOperationException(
                $"Email ID '{id}' is not in IMAP format. Expected '<folder>/<uidvalidity>/<uid>'.");

        var secondLastSlash = id.LastIndexOf('/', lastSlash - 1);
        if (secondLastSlash <= 0)
            throw new ProviderOperationException(
                $"Email ID '{id}' is not in IMAP format. Expected '<folder>/<uidvalidity>/<uid>'.");

        var folder = id[..secondLastSlash];
        if (!uint.TryParse(id[(secondLastSlash + 1)..lastSlash], out var uidValidity) ||
            !uint.TryParse(id[(lastSlash + 1)..], out var uid))
        {
            throw new ProviderOperationException(
                $"Email ID '{id}' is not in IMAP format. UID validity and UID must be unsigned integers.");
        }

        return (folder, uidValidity, uid);
    }

    // ── Account configuration ────────────────────────────────────────

    internal async Task<ImapAccountConfig> ResolveConfigAsync(string accountId)
    {
        var account = await _accountRegistry.GetAccountAsync(accountId)
            ?? throw new ProviderOperationException($"Account '{accountId}' not found in registry.");

        var pc = account.ProviderConfig;

        var imapHost = Get(pc, "imapHost", DefaultImapHost);
        var smtpHost = Get(pc, "smtpHost", DefaultSmtpHost);
        var username = Get(pc, "username", "");
        var storedPassword = Get(pc, "password", "");

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(storedPassword))
            throw new ProviderOperationException(
                $"Account '{accountId}' is missing username or password in providerConfig.");

        return new ImapAccountConfig(
            AccountId: account.Id,
            ImapHost: imapHost,
            ImapPort: GetInt(pc, "imapPort", DefaultImapPort),
            SmtpHost: smtpHost,
            SmtpPort: GetInt(pc, "smtpPort", DefaultSmtpPort),
            Username: username,
            Password: _passwordProtector.Unprotect(storedPassword),
            InboxFolder: Get(pc, "inboxFolder", DefaultInbox),
            SentFolder: Get(pc, "sentFolder", DefaultSent),
            TrashFolder: Get(pc, "trashFolder", DefaultTrash),
            JunkFolder: Get(pc, "junkFolder", DefaultJunk),
            Account: account,
            DraftsFolder: pc.TryGetValue("draftsFolder", out var drafts) && !string.IsNullOrWhiteSpace(drafts) ? drafts.Trim() : null);

        static string Get(IDictionary<string, string> d, string key, string fallback) =>
            d.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : fallback;

        static int GetInt(IDictionary<string, string> d, string key, int fallback) =>
            d.TryGetValue(key, out var v) && int.TryParse(v, out var n) && n > 0 ? n : fallback;
    }

    public static string SenderAddress(AccountInfo account)
    {
        var config = account.ProviderConfig;
        return !string.IsNullOrWhiteSpace(config.GetValueOrDefault("senderAddress"))
            ? config["senderAddress"].Trim()
            : config.GetValueOrDefault("username", "").Trim();
    }

    private static MailboxAddress Sender(AccountInfo account)
    {
        var address = SenderAddress(account);
        if (!MailboxAddress.TryParse(address, out var mailbox) || !address.Contains('@') ||
            mailbox.Address != address || address.Any(char.IsControl))
            throw new ProviderOperationException("Configure a valid senderAddress for this account.");
        return mailbox;
    }

    private async Task<ImapClient> OpenImapAsync(ImapAccountConfig cfg, CancellationToken ct)
    {
        var client = new ImapClient(new Services.IndexMetrics());
        try
        {
            await ConnectGuardedAsync(client, cfg.ImapHost, cfg.ImapPort, ct);
            await client.AuthenticateAsync(cfg.Username, cfg.Password, ct);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task<SmtpClient> OpenSmtpAsync(ImapAccountConfig cfg, CancellationToken ct)
    {
        var client = new SmtpClient();
        try
        {
            await ConnectGuardedAsync(client, cfg.SmtpHost, cfg.SmtpPort, ct);
            await client.AuthenticateAsync(cfg.Username, cfg.Password, ct);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Connects through the SSRF guard (<see cref="NetworkGuard"/>). MailKit gets the host name
    /// too, so TLS still validates the certificate against it. MailKit applies its
    /// <see cref="MailService.Timeout"/> only to connections it opens itself, so the guard gets the
    /// same limit; without it, an address that never answers holds the account's connection gate.
    /// </summary>
    private async Task ConnectGuardedAsync(MailService client, string host, int port, CancellationToken ct)
    {
        TimeSpan? timeout = client.Timeout > 0 ? TimeSpan.FromMilliseconds(client.Timeout) : null;
        var socket = await NetworkGuard.ConnectAsync(
            host, port, _configuration.CurrentValue.Network.AllowedPrivateHosts, ct, timeout, _logger);
        try
        {
            var security = port is 993 or 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
            await client.ConnectAsync(socket, host, port, security, ct);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<IMailFolder> OpenFolderAsync(
        ImapClient client, string folderName, FolderAccess access, CancellationToken ct)
    {
        var folder = string.Equals(folderName, "INBOX", StringComparison.OrdinalIgnoreCase)
            ? client.Inbox
            : await client.GetFolderAsync(folderName, ct);

        if (folder is null)
            throw new ProviderOperationException($"IMAP folder '{folderName}' not found.");

        await folder.OpenAsync(access, ct);
        return folder;
    }

    // ── Connection pooling ───────────────────────────────────────────

    /// <summary>
    /// Runs <paramref name="action"/> against a reused, authenticated IMAP connection
    /// for the account. The connection is health-checked (NOOP) before use and
    /// reconnected if dead; a broken connection mid-operation triggers a single
    /// reconnect-and-retry. The connection is kept open for subsequent calls rather
    /// than disposed, avoiding repeated AUTHENTICATE round-trips that IMAP hosts throttle.
    /// </summary>
    internal async Task<T> WithImapAsync<T>(
        ImapAccountConfig cfg, Func<ImapClient, Task<T>> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var conn = _imapConnections.GetOrAdd(cfg.AccountId, _ => new PooledImapConnection());
        await conn.Gate.WaitAsync(ct);
        try
        {
            var (client, reused) = await AcquireClientAsync(conn, cfg, ct);
            try
            {
                return await action(client);
            }
            catch (Exception ex) when (reused && IsConnectionException(ex) && !ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex,
                    "Pooled IMAP connection for {AccountId} broke mid-operation; reconnecting and retrying once.",
                    cfg.AccountId);
                await EvictClientAsync(conn);
                var (retryClient, _) = await AcquireClientAsync(conn, cfg, ct);
                return await action(retryClient);
            }
            catch (Exception ex) when (IsConnectionException(ex))
            {
                await EvictClientAsync(conn);
                throw;
            }
        }
        finally
        {
            // The account was removed or changed during this call: do not keep its connection.
            if (conn.Retired)
                await EvictClientAsync(conn);
            conn.Gate.Release();
        }
    }

    private Task WithImapAsync(ImapAccountConfig cfg, Func<ImapClient, Task> action, CancellationToken ct) =>
        WithImapAsync(cfg, async client =>
        {
            await action(client);
            return true;
        }, ct);

    /// <summary>
    /// Returns the account's cached connection if it is still alive (verified with a
    /// lightweight NOOP), otherwise opens and caches a fresh authenticated connection.
    /// The boolean indicates whether an existing connection was reused.
    /// </summary>
    private async Task<(ImapClient Client, bool Reused)> AcquireClientAsync(
        PooledImapConnection conn, ImapAccountConfig cfg, CancellationToken ct)
    {
        var existing = conn.Client;
        if (existing is not null && conn.Account?.HasSameConnection(cfg.Account) != true)
        {
            // The connection was opened with other settings or credentials (the account changed,
            // or a new account took over its ID). Never let it serve the current configuration.
            await EvictClientAsync(conn);
            existing = null;
        }

        if (existing is { IsConnected: true, IsAuthenticated: true })
        {
            try
            {
                if (Services.IndexMetrics.Active.Value == null) await existing.NoOpAsync(ct);
                return (existing, true);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex,
                    "Cached IMAP connection for {AccountId} failed health check; reconnecting.", cfg.AccountId);
                await EvictClientAsync(conn);
            }
        }
        else if (existing is not null)
        {
            await EvictClientAsync(conn);
        }

        var fresh = await OpenImap(cfg, ct);
        conn.Client = fresh;
        conn.Account = cfg.Account;
        return (fresh, false);
    }

    /// <summary>
    /// Gracefully logs out (so the server releases the connection slot immediately)
    /// and disposes the cached connection. Always uses <see cref="CancellationToken.None"/>
    /// for the LOGOUT so a cancelled operation still disconnects cleanly.
    /// </summary>
    private async Task EvictClientAsync(PooledImapConnection conn)
    {
        var client = conn.Client;
        conn.Client = null;
        conn.Account = null;
        if (client is null) return;

        try
        {
            if (client.IsConnected)
                await client.DisconnectAsync(true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error during graceful IMAP disconnect; disposing anyway.");
        }
        finally
        {
            client.Dispose();
        }
    }

    private static bool IsConnectionException(Exception ex) =>
        ex is ImapProtocolException
            or IOException
            or SocketException
            or ServiceNotConnectedException;

    private sealed class PooledImapConnection
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ImapClient? Client { get; set; }

        /// <summary>
        /// The account that <see cref="Client"/> was opened for. The client serves only an account
        /// with the same owner and settings (<see cref="AccountInfo.HasSameConnection"/>).
        /// </summary>
        public AccountInfo? Account { get; set; }

        /// <summary>Set when the account was removed or changed; the connection is closed after use.</summary>
        public volatile bool Retired;
    }

    // ── Email operations ─────────────────────────────────────────────

    public async Task<IEnumerable<EmailMessage>> GetEmailsAsync(
        string accountId, int count = 20, bool unreadOnly = false, string? folder = null,
        CancellationToken cancellationToken = default)
    {
        var cfg = await ResolveConfigAsync(accountId);
        var requestedFolder = folder;
        return await WithImapAsync<IEnumerable<EmailMessage>>(cfg, async client =>
        {
            var (folder, folderName) = await OpenListFolderAsync(client, cfg, requestedFolder, cancellationToken);

            IList<UniqueId> uids;
            if (unreadOnly)
            {
                uids = await folder.SearchAsync(SearchQuery.NotSeen, cancellationToken);
            }
            else
            {
                uids = (await folder.SearchAsync(SearchQuery.All, cancellationToken)).ToList();
            }

            var newest = uids.OrderByDescending(u => u.Id).Take(count).ToList();
            if (newest.Count == 0)
                return [];

            var summaries = await folder.FetchAsync(newest, EnvelopeItems, cancellationToken);

            return summaries
                .OrderByDescending(s => s.InternalDate ?? s.Date)
                .Select(s => SummaryToEmail(s, folderName, folder.UidValidity, accountId))
                .ToList();
        }, cancellationToken);
    }

    public async Task<IEnumerable<EmailMessage>> SearchEmailsAsync(
        string accountId, string query, int count = 20,
        DateTime? fromDate = null, DateTime? toDate = null, string? folder = null,
        CancellationToken cancellationToken = default)
    {
        var cfg = await ResolveConfigAsync(accountId);
        var requestedFolder = folder;
        return await WithImapAsync<IEnumerable<EmailMessage>>(cfg, async client =>
        {
            var (folder, folderName) = await OpenListFolderAsync(client, cfg, requestedFolder, cancellationToken);

            SearchQuery search = string.IsNullOrWhiteSpace(query)
                ? SearchQuery.All
                : SearchQuery.SubjectContains(query)
                    .Or(SearchQuery.BodyContains(query))
                    .Or(SearchQuery.FromContains(query));

            if (fromDate.HasValue)
                search = search.And(SearchQuery.DeliveredAfter(fromDate.Value));
            if (toDate.HasValue)
                search = search.And(SearchQuery.DeliveredBefore(toDate.Value));

            var uids = (await folder.SearchAsync(search, cancellationToken))
                .OrderByDescending(u => u.Id)
                .Take(count)
                .ToList();

            if (uids.Count == 0)
                return [];

            var summaries = await folder.FetchAsync(uids, EnvelopeItems, cancellationToken);

            return summaries
                .OrderByDescending(s => s.InternalDate ?? s.Date)
                .Select(s => SummaryToEmail(s, folderName, folder.UidValidity, accountId))
                .ToList();
        }, cancellationToken);
    }

    public async Task<EmailMessage?> GetEmailDetailsAsync(
        string accountId, string emailId, CancellationToken cancellationToken = default)
    {
        var (folderName, uidValidity, uid) = ParseEmailId(emailId);
        var cfg = await ResolveConfigAsync(accountId);

        return await WithImapAsync<EmailMessage?>(cfg, async client =>
        {
            var folder = await OpenFolderAsync(client, folderName, FolderAccess.ReadOnly, cancellationToken);

            if (folder.UidValidity != uidValidity)
            {
                _logger.LogWarning(
                    "UIDVALIDITY mismatch for {AccountId} folder {Folder}: id={Stored}, current={Current}. Message no longer addressable.",
                    accountId, folderName, uidValidity, folder.UidValidity);
                return null;
            }

            var message = await folder.GetMessageAsync(new UniqueId(uid), cancellationToken);
            if (message is null) return null;

            var summary = (await folder.FetchAsync(new[] { new UniqueId(uid) }, EnvelopeItems, cancellationToken))
                .FirstOrDefault();
            var isRead = summary?.Flags?.HasFlag(MessageFlags.Seen) ?? true;
            var isDraft = summary?.Flags?.HasFlag(MessageFlags.Draft) ?? false;

            return MessageToEmail(message, folderName, uidValidity, uid, accountId, isRead, isDraft);
        }, cancellationToken);
    }

    public async Task<EmailAttachmentContent?> GetEmailAttachmentContentAsync(
        string accountId, string emailId, string attachmentId,
        CancellationToken cancellationToken = default)
    {
        // IMAP attachment ids are positional: "part-N".
        if (!attachmentId.StartsWith("part-", StringComparison.Ordinal)
            || !int.TryParse(attachmentId.AsSpan(5), out var index)
            || index < 0)
        {
            _logger.LogWarning("Invalid IMAP attachment id {AttachmentId}", attachmentId);
            return null;
        }

        var (folderName, uidValidity, uid) = ParseEmailId(emailId);
        var cfg = await ResolveConfigAsync(accountId);

        return await WithImapAsync<EmailAttachmentContent?>(cfg, async client =>
        {
            var folder = await OpenFolderAsync(client, folderName, FolderAccess.ReadOnly, cancellationToken);

            if (folder.UidValidity != uidValidity)
            {
                _logger.LogWarning("UIDVALIDITY mismatch fetching attachment for {AccountId} {Folder}", accountId, folderName);
                return null;
            }

            var message = await folder.GetMessageAsync(new UniqueId(uid), cancellationToken);
            if (message is null) return null;

            var parts = message.Attachments.OfType<MimePart>().ToList();
            if (index >= parts.Count)
            {
                _logger.LogWarning("Attachment index {Index} out of range (have {Count})", index, parts.Count);
                return null;
            }

            var part = parts[index];
            if (part.Content is null)
            {
                _logger.LogWarning("Attachment part {Index} has no content on message {EmailId}", index, emailId);
                return null;
            }

            using var ms = new MemoryStream();
            await part.Content.DecodeToAsync(ms, cancellationToken);

            return new EmailAttachmentContent
            {
                Name = part.FileName ?? "attachment",
                ContentType = part.ContentType?.MimeType,
                Bytes = ms.ToArray(),
            };
        }, cancellationToken);
    }

    public async Task<string> SendEmailAsync(
        string accountId, string to, string subject, string body,
        string bodyFormat = "html", List<string>? cc = null,
        IReadOnlyList<OutboundEmailAttachment>? attachments = null,
        string? textBody = null,
        string? htmlBody = null,
        List<string>? bcc = null,
        CancellationToken cancellationToken = default)
    {
        var cfg = await ResolveConfigAsync(accountId);

        var message = new MimeMessage();
        message.From.Add(Sender(cfg.Account));
        foreach (var addr in SplitAddresses(to))
            message.To.Add(MailboxAddress.Parse(addr));
        if (cc is { Count: > 0 })
        {
            foreach (var addr in cc)
                message.Cc.Add(MailboxAddress.Parse(addr));
        }
        if (bcc is { Count: > 0 })
        {
            foreach (var addr in bcc)
                message.Bcc.Add(MailboxAddress.Parse(addr));
        }
        message.Subject = subject;

        if (attachments is { Count: > 0 } || bodyFormat.Equals("multipart", StringComparison.OrdinalIgnoreCase))
        {
            var builder = new BodyBuilder();
            if (bodyFormat.Equals("multipart", StringComparison.OrdinalIgnoreCase))
            {
                builder.TextBody = textBody;
                builder.HtmlBody = htmlBody;
            }
            else if (bodyFormat?.Equals("text", StringComparison.OrdinalIgnoreCase) == true)
                builder.TextBody = body;
            else
                builder.HtmlBody = body;

            if (attachments is { Count: > 0 })
            {
                foreach (var att in attachments)
                    MimeAttachmentBuilder.Add(builder, att);
            }

            message.Body = builder.ToMessageBody();
        }
        else
        {
            message.Body = new TextPart(bodyFormat?.Equals("text", StringComparison.OrdinalIgnoreCase) == true
                ? TextFormat.Plain
                : TextFormat.Html)
            { Text = body };
        }

        if (_approvals is not null && !_approvals.AllowsDirect(cfg.Account))
            throw new ProviderOperationException("Direct sending is disabled. Create and review a draft.");
        await SendAndFileAsync(cfg, message, cancellationToken);
        return message.MessageId ?? string.Empty;
    }

    /// <summary>
    /// Sends <paramref name="message"/> over SMTP, then APPENDs it to the Sent folder so it shows
    /// up in the user's Sent box. The APPEND failing is logged, not thrown: the message went out.
    /// </summary>
    private async Task SendAndFileAsync(ImapAccountConfig cfg, MimeMessage message, CancellationToken cancellationToken)
    {
        using (var smtp = await OpenSmtpAsync(cfg, cancellationToken))
        {
            await smtp.SendAsync(message, cancellationToken);
            await smtp.DisconnectAsync(true, cancellationToken);
        }

        try
        {
            await WithImapAsync(cfg, async imap =>
            {
                var sent = await imap.GetFolderAsync(cfg.SentFolder, cancellationToken);
                await sent.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
                await sent.AppendAsync(message, MessageFlags.Seen, DateTimeOffset.Now, cancellationToken);
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to APPEND sent message to {Folder} for account {AccountId}; message was still delivered.",
                cfg.SentFolder, cfg.AccountId);
        }
    }

    // ── Drafts ───────────────────────────────────────────────────────

    /// <summary>
    /// The IMAP keyword for a draft marker: <c>$</c> plus the name, keeping only characters
    /// an IMAP atom allows. Null when there is no marker.
    /// </summary>
    internal static string? MarkerKeyword(string? marker)
    {
        if (string.IsNullOrWhiteSpace(marker))
            return null;
        var atom = new string(marker.Where(c => c is > ' ' and < (char)127 && "(){%*\"\\]".IndexOf(c) < 0).ToArray());
        return atom.Length == 0 ? null : atom.StartsWith('$') ? atom : "$" + atom;
    }

    /// <summary>
    /// The APPEND for a draft: flagged <c>\Draft</c> and <c>\Seen</c>, so mail clients show it
    /// as a draft and not as unread mail, with the given keywords.
    /// </summary>
    internal static AppendRequest BuildDraftAppend(MimeMessage message, IEnumerable<string>? keywords)
    {
        var request = new AppendRequest(message, MessageFlags.Draft | MessageFlags.Seen)
        {
            InternalDate = DateTimeOffset.Now
        };
        var set = keywords?.Where(k => !string.IsNullOrWhiteSpace(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (set is { Count: > 0 })
            request.Keywords = set;
        return request;
    }

    /// <summary>
    /// The account's Drafts folder: the configured <c>draftsFolder</c>, else the server's
    /// SPECIAL-USE \Drafts folder. Never a guess by name: a draft saved to the wrong folder is
    /// one the person never sees.
    /// </summary>
    private static async Task<IMailFolder> ResolveDraftsFolderAsync(
        ImapClient client, ImapAccountConfig cfg, CancellationToken ct)
    {
        if (cfg.DraftsFolder is not null)
        {
            try
            {
                return await client.GetFolderAsync(cfg.DraftsFolder, ct);
            }
            catch (FolderNotFoundException ex)
            {
                throw new ProviderOperationException(
                    $"IMAP folder '{cfg.DraftsFolder}' (the account's 'draftsFolder' setting) was not found on account '{cfg.AccountId}'.", ex);
            }
        }

        return GetSpecialFolder(client, SpecialFolder.Drafts)
            ?? throw new ProviderOperationException(
                $"IMAP account '{cfg.AccountId}' has no known Drafts folder: the server advertises no SPECIAL-USE \\Drafts folder. " +
                "Set 'draftsFolder' in the account's providerConfig to the name of its Drafts folder.");
    }

    /// <summary>Appends a draft to the open Drafts folder and returns its email id.</summary>
    private static async Task<string> AppendDraftAsync(
        IMailFolder drafts, MimeMessage message, IEnumerable<string>? keywords, CancellationToken ct)
    {
        // Servers that don't accept custom keywords would reject the whole APPEND.
        var usable = (drafts.PermanentFlags & MessageFlags.UserDefined) != 0 ? keywords : null;
        var uid = await drafts.AppendAsync(BuildDraftAppend(message, usable), ct);

        if (uid is null && !string.IsNullOrEmpty(message.MessageId))
        {
            // No UIDPLUS: find the new message by its Message-ID.
            var found = await drafts.SearchAsync(SearchQuery.HeaderContains("Message-ID", message.MessageId), ct);
            uid = found.OrderByDescending(u => u.Id).Cast<UniqueId?>().FirstOrDefault();
        }

        if (uid is null)
            throw new ProviderOperationException(
                "The draft was saved, but the IMAP server did not report its id. Find it with get_emails(folder: \"drafts\").");

        return FormatEmailId(drafts.FullName, drafts.UidValidity, uid.Value.Id);
    }

    private sealed record LoadedDraft(IMailFolder Folder, UniqueId Uid, MimeMessage Message, IReadOnlySet<string> Keywords);

    /// <summary>
    /// Opens the Drafts folder read-write and loads the draft. Throws
    /// <see cref="NotADraftException"/> when the id names a message outside the Drafts folder.
    /// </summary>
    private static async Task<LoadedDraft> LoadDraftAsync(
        ImapClient client, ImapAccountConfig cfg, string draftId, CancellationToken ct)
    {
        var (folderName, uidValidity, uid) = ParseEmailId(draftId);
        var drafts = await ResolveDraftsFolderAsync(client, cfg, ct);
        if (!string.Equals(drafts.FullName, folderName, StringComparison.Ordinal))
            throw new NotADraftException(draftId);

        await drafts.OpenAsync(FolderAccess.ReadWrite, ct);
        EnsureUidValidity(drafts, uidValidity, cfg.AccountId, folderName);

        var id = new UniqueId(uid);
        var summary = (await drafts.FetchAsync(new[] { id }, MessageSummaryItems.Flags | MessageSummaryItems.UniqueId, ct))
            .FirstOrDefault()
            ?? throw new ProviderOperationException($"Draft '{draftId}' was not found.");
        if (summary.Flags?.HasFlag(MessageFlags.Deleted) == true)
            throw new NotADraftException(draftId);
        var message = await drafts.GetMessageAsync(id, ct);

        return new LoadedDraft(drafts, id, message,
            summary.Keywords?.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    private static async Task RemoveAsync(ImapClient client, IMailFolder folder, UniqueId uid, CancellationToken ct)
    {
        await folder.AddFlagsAsync(uid, MessageFlags.Deleted, true, ct);
        if ((client.Capabilities & ImapCapabilities.UidPlus) != 0)
            await folder.ExpungeAsync(new[] { uid }, ct);
        else
            await folder.ExpungeAsync(ct);
    }

    public async Task<DraftWriteResult> CreateDraftAsync(
        string accountId, DraftContent draft, CancellationToken cancellationToken = default)
    {
        var cfg = await ResolveConfigAsync(accountId);
        var message = DraftMimeBuilder.CreateNew(draft, Sender(cfg.Account));

        var id = await WithImapAsync(cfg, async client =>
        {
            var drafts = await ResolveDraftsFolderAsync(client, cfg, cancellationToken);
            await drafts.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
            return await AppendDraftAsync(drafts, message, KeywordsFor(draft.Marker), cancellationToken);
        }, cancellationToken);

        return new DraftWriteResult { DraftId = id, EmailId = id, WebLink = null, Threaded = false };
    }

    public async Task<DraftWriteResult> CreateResponseDraftAsync(
        string accountId, string emailId, DraftResponseKind kind, DraftContent draft,
        bool includeOriginalAttachments = true, CancellationToken cancellationToken = default)
    {
        var (folderName, uidValidity, uid) = ParseEmailId(emailId);
        var cfg = await ResolveConfigAsync(accountId);

        var (id, threaded) = await WithImapAsync(cfg, async client =>
        {
            var source = await OpenFolderAsync(client, folderName, FolderAccess.ReadOnly, cancellationToken);
            EnsureUidValidity(source, uidValidity, accountId, folderName);
            var original = await source.GetMessageAsync(new UniqueId(uid), cancellationToken);

            var sender = Sender(cfg.Account);
            var message = DraftMimeBuilder.CreateResponse(
                original, kind, draft, sender.Address, includeOriginalAttachments, sender);

            var drafts = await ResolveDraftsFolderAsync(client, cfg, cancellationToken);
            await drafts.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
            var draftId = await AppendDraftAsync(drafts, message, KeywordsFor(draft.Marker), cancellationToken);
            return (draftId, !string.IsNullOrEmpty(original.MessageId));
        }, cancellationToken);

        return new DraftWriteResult { DraftId = id, EmailId = id, WebLink = null, Threaded = threaded };
    }

    public async Task<DraftWriteResult> UpdateDraftAsync(
        string accountId, string draftId, DraftContent changes, CancellationToken cancellationToken = default)
    {
        var cfg = await ResolveConfigAsync(accountId);

        var (id, threaded) = await WithImapAsync(cfg, async client =>
        {
            var loaded = await LoadDraftAsync(client, cfg, draftId, cancellationToken);
            DraftMimeBuilder.ApplyChanges(loaded.Message, changes);

            // IMAP messages are immutable: append the new version (keeping the old one's
            // keywords, such as the marker), then remove the old one. The id changes.
            var newId = await AppendDraftAsync(loaded.Folder, loaded.Message, loaded.Keywords, cancellationToken);
            _approvals?.Invalidate(cfg.AccountId, draftId);
            await RemoveAsync(client, loaded.Folder, loaded.Uid, cancellationToken);
            return (newId, !string.IsNullOrEmpty(loaded.Message.InReplyTo));
        }, cancellationToken);

        return new DraftWriteResult { DraftId = id, EmailId = id, WebLink = null, Threaded = threaded };
    }

    public async Task DeleteDraftAsync(
        string accountId, string draftId, CancellationToken cancellationToken = default)
    {
        var cfg = await ResolveConfigAsync(accountId);
        await WithImapAsync(cfg, async client =>
        {
            var loaded = await LoadDraftAsync(client, cfg, draftId, cancellationToken);
            _approvals?.Invalidate(cfg.AccountId, draftId);
            await RemoveAsync(client, loaded.Folder, loaded.Uid, cancellationToken);
        }, cancellationToken);
    }

    public async Task<string> SendDraftAsync(
        string accountId, string draftId, string? marker = null, CancellationToken cancellationToken = default)
    {
        var cfg = await ResolveConfigAsync(accountId);

        // Re-read the draft as stored, so edits made by hand are what goes out. Keywords (the
        // marker) are IMAP flags, not part of the MIME, so the Sent copy has none.
        var message = await WithImapAsync(cfg, async client =>
            (await LoadDraftAsync(client, cfg, draftId, cancellationToken)).Message, cancellationToken);

        if (!DraftMimeBuilder.HasRecipients(message))
            throw new ProviderOperationException(
                $"Draft '{draftId}' has no recipients. Add them with update_draft before sending.");
        if (message.From.Count == 0)
            message.From.Add(Sender(cfg.Account));

        _approvals?.Require(cfg.Account, draftId, Sender(cfg.Account), message);
        await SendAndFileAsync(cfg, message, cancellationToken);

        // The message went out; a draft left behind would invite a second send.
        try
        {
            await WithImapAsync(cfg, async client =>
            {
                var loaded = await LoadDraftAsync(client, cfg, draftId, cancellationToken);
                await RemoveAsync(client, loaded.Folder, loaded.Uid, cancellationToken);
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Sent draft for account {AccountId} but could not remove it from Drafts", accountId);
        }

        return message.MessageId ?? string.Empty;
    }

    private static IEnumerable<string>? KeywordsFor(string? marker) =>
        MarkerKeyword(marker) is { } keyword ? [keyword] : null;

    public async Task DeleteEmailAsync(
        string accountId, string emailId, CancellationToken cancellationToken = default)
    {
        var (folderName, uidValidity, uid) = ParseEmailId(emailId);
        var cfg = await ResolveConfigAsync(accountId);

        await WithImapAsync(cfg, async client =>
        {
            var folder = await OpenFolderAsync(client, folderName, FolderAccess.ReadWrite, cancellationToken);
            EnsureUidValidity(folder, uidValidity, accountId, folderName);

            var trash = await client.GetFolderAsync(cfg.TrashFolder, cancellationToken);
            await folder.MoveToAsync(new[] { new UniqueId(uid) }, trash, cancellationToken);
        }, cancellationToken);
    }

    public async Task MarkEmailAsReadAsync(
        string accountId, string emailId, bool isRead, CancellationToken cancellationToken = default)
    {
        var (folderName, uidValidity, uid) = ParseEmailId(emailId);
        var cfg = await ResolveConfigAsync(accountId);

        await WithImapAsync(cfg, async client =>
        {
            var folder = await OpenFolderAsync(client, folderName, FolderAccess.ReadWrite, cancellationToken);
            EnsureUidValidity(folder, uidValidity, accountId, folderName);

            var ids = new[] { new UniqueId(uid) };
            if (isRead)
                await folder.AddFlagsAsync(ids, MessageFlags.Seen, true, cancellationToken);
            else
                await folder.RemoveFlagsAsync(ids, MessageFlags.Seen, true, cancellationToken);
        }, cancellationToken);
    }

    public async Task<string?> MoveEmailAsync(
        string accountId, string emailId, string destinationFolder,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destinationFolder))
            throw new ArgumentException("Destination folder is required.", nameof(destinationFolder));

        var (folderName, uidValidity, uid) = ParseEmailId(emailId);
        var cfg = await ResolveConfigAsync(accountId);

        return await WithImapAsync<string?>(cfg, async client =>
        {
            var folder = await OpenFolderAsync(client, folderName, FolderAccess.ReadWrite, cancellationToken);
            EnsureUidValidity(folder, uidValidity, accountId, folderName);

            var dest = await ResolveFolderAsync(client, cfg, destinationFolder, cancellationToken);
            var moved = await folder.MoveToAsync(new UniqueId(uid), dest, cancellationToken);

            // The new UID is only known when the server supports UIDPLUS (COPYUID).
            return moved is { Validity: > 0 } newUid
                ? FormatEmailId(dest.FullName, newUid.Validity, newUid.Id)
                : null;
        }, cancellationToken);
    }

    /// <summary>
    /// Opens the folder to list or search: the configured inbox by default, otherwise an
    /// alias or folder name resolved like a <c>move_email</c> destination. Returns the name
    /// that email IDs from this folder must carry.
    /// </summary>
    private static async Task<(IMailFolder Folder, string Name)> OpenListFolderAsync(
        ImapClient client, ImapAccountConfig cfg, string? folder, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return (await OpenFolderAsync(client, cfg.InboxFolder, FolderAccess.ReadOnly, ct), cfg.InboxFolder);

        var resolved = await ResolveFolderAsync(client, cfg, folder, ct);
        await resolved.OpenAsync(FolderAccess.ReadOnly, ct);
        return (resolved, resolved.FullName);
    }

    /// <summary>
    /// Maps a destination alias to the folder name configured for the account, or
    /// <c>null</c> when the account has no setting for it (archive, drafts).
    /// </summary>
    internal static string? ResolveConfiguredFolder(WellKnownMailFolder folder, ImapAccountConfig cfg) =>
        folder switch
        {
            WellKnownMailFolder.Inbox => cfg.InboxFolder,
            WellKnownMailFolder.Sent => cfg.SentFolder,
            WellKnownMailFolder.Trash => cfg.TrashFolder,
            WellKnownMailFolder.Spam => cfg.JunkFolder,
            _ => null
        };

    /// <summary>
    /// Resolves a folder alias or name (a <c>move_email</c> destination or a list/search folder). Aliases (<c>trash</c>, <c>spam</c>, ...)
    /// use the account's configured folders, then the server's SPECIAL-USE folders;
    /// anything else is a literal folder name.
    /// </summary>
    private static async Task<IMailFolder> ResolveFolderAsync(
        ImapClient client, ImapAccountConfig cfg, string destination, CancellationToken ct)
    {
        if (!MailFolderAliases.TryParse(destination, out var wellKnown))
            return await client.GetFolderAsync(destination, ct);

        var configured = ResolveConfiguredFolder(wellKnown, cfg);
        if (configured is not null)
        {
            if (string.Equals(configured, "INBOX", StringComparison.OrdinalIgnoreCase))
                return client.Inbox
                    ?? throw new ProviderOperationException($"IMAP account '{cfg.AccountId}' has no INBOX folder.");

            try
            {
                return await client.GetFolderAsync(configured, ct);
            }
            catch (FolderNotFoundException) when (wellKnown == WellKnownMailFolder.Spam)
            {
                // The junk folder default is Gmail's; other hosts usually advertise \Junk.
                return GetSpecialFolder(client, SpecialFolder.Junk)
                    ?? throw new ProviderOperationException(
                        $"IMAP folder '{configured}' for '{destination}' was not found on account " +
                        $"'{cfg.AccountId}', and the server has no \\Junk folder. Set 'junkFolder' in the account's providerConfig.");
            }
        }

        var special = wellKnown switch
        {
            WellKnownMailFolder.Archive =>
                GetSpecialFolder(client, SpecialFolder.Archive) ?? GetSpecialFolder(client, SpecialFolder.All),
            WellKnownMailFolder.Drafts => GetSpecialFolder(client, SpecialFolder.Drafts),
            _ => null
        };
        if (special is not null)
            return special;

        // No SPECIAL-USE folder: fall back to a folder literally named after the alias.
        try
        {
            return await client.GetFolderAsync(destination.Trim(), ct);
        }
        catch (FolderNotFoundException ex)
        {
            throw new ProviderOperationException(
                $"Folder '{destination}' could not be resolved on IMAP account '{cfg.AccountId}': the server " +
                $"advertises no matching SPECIAL-USE folder and has no folder named '{destination.Trim()}'. " +
                "Pass the literal folder name instead.", ex);
        }
    }

    private static IMailFolder? GetSpecialFolder(ImapClient client, SpecialFolder folder)
    {
        if ((client.Capabilities & (ImapCapabilities.SpecialUse | ImapCapabilities.XList)) == 0)
            return null;
        return client.GetFolder(folder);
    }

    // ── Calendar / contact methods are unsupported ───────────────────

    private static NotSupportedException Unsupported(string operation) =>
        new($"Provider '{ProviderName}' does not support {operation}. " +
            "IMAP accounts are email-only; pick a different account for this operation.");

    public Task<IEnumerable<CalendarInfo>> ListCalendarsAsync(string accountId, CancellationToken cancellationToken = default) =>
        throw Unsupported("calendar operations");

    public Task<IEnumerable<CalendarEvent>> GetCalendarEventsAsync(
        string accountId, string? calendarId = null, DateTime? startDate = null, DateTime? endDate = null,
        int count = 50, CancellationToken cancellationToken = default) =>
        throw Unsupported("calendar operations");

    public Task<CalendarEvent?> GetCalendarEventDetailsAsync(
        string accountId, string calendarId, string eventId, CancellationToken cancellationToken = default) =>
        throw Unsupported("calendar operations");

    public Task<EventWriteResult> CreateEventAsync(
        string accountId, string? calendarId, string subject, DateTime start, DateTime end,
        string? location = null, List<string>? attendees = null, string? body = null,
        string? timeZone = null, bool isAllDay = false, string? recurrence = null, bool notifyAttendees = true,
        CancellationToken cancellationToken = default) =>
        throw Unsupported("calendar operations");

    public Task<EventWriteResult> UpdateEventAsync(
        string accountId, string calendarId, string eventId, string? subject = null,
        DateTime? start = null, DateTime? end = null, string? location = null,
        List<string>? attendees = null, string? timeZone = null, bool? isAllDay = null,
        string? body = null, string? recurrence = null, bool notifyAttendees = true,
        CancellationToken cancellationToken = default) =>
        throw Unsupported("calendar operations");

    public Task DeleteEventAsync(
        string accountId, string calendarId, string eventId, CancellationToken cancellationToken = default) =>
        throw Unsupported("calendar operations");

    public Task RespondToEventAsync(
        string accountId, string calendarId, string eventId, string response,
        string? comment = null, CancellationToken cancellationToken = default) =>
        throw Unsupported("calendar operations");

    public Task<IEnumerable<Contact>> GetContactsAsync(
        string accountId, int count = 50, CancellationToken cancellationToken = default) =>
        throw Unsupported("contact operations");

    public Task<IEnumerable<Contact>> SearchContactsAsync(
        string accountId, string query, int count = 50, CancellationToken cancellationToken = default) =>
        throw Unsupported("contact operations");

    public Task<Contact?> GetContactDetailsAsync(
        string accountId, string contactId, CancellationToken cancellationToken = default) =>
        throw Unsupported("contact operations");

    public Task<string> CreateContactAsync(
        string accountId, string displayName, string? givenName = null, string? surname = null,
        List<string>? emailAddresses = null, List<string>? phoneNumbers = null,
        string? jobTitle = null, string? companyName = null, string? notes = null,
        CancellationToken cancellationToken = default) =>
        throw Unsupported("contact operations");

    public Task UpdateContactAsync(
        string accountId, string contactId, string? displayName = null, string? givenName = null,
        string? surname = null, List<string>? emailAddresses = null, List<string>? phoneNumbers = null,
        string? jobTitle = null, string? companyName = null, string? notes = null,
        string? etag = null, CancellationToken cancellationToken = default) =>
        throw Unsupported("contact operations");

    public Task DeleteContactAsync(
        string accountId, string contactId, CancellationToken cancellationToken = default) =>
        throw Unsupported("contact operations");

    // ── Mappers ──────────────────────────────────────────────────────

    private static EmailMessage SummaryToEmail(
        IMessageSummary s, string folder, uint uidValidity, string accountId)
    {
        var envelope = s.Envelope;
        var from = envelope?.From.Mailboxes.FirstOrDefault();
        var hasAttachments = s.Attachments?.Any() ?? false;

        var listUnsub = HeaderValue(s.Headers, "List-Unsubscribe");
        var listUnsubPost = HeaderValue(s.Headers, "List-Unsubscribe-Post");

        return new EmailMessage
        {
            Id = FormatEmailId(folder, uidValidity, s.UniqueId.Id),
            Folder = folder,
            AccountId = accountId,
            Subject = envelope?.Subject ?? string.Empty,
            From = from?.Address ?? string.Empty,
            FromName = from?.Name ?? string.Empty,
            To = envelope?.To.Mailboxes.Select(a => a.Address).ToList() ?? [],
            Cc = envelope?.Cc.Mailboxes.Select(a => a.Address).ToList() ?? [],
            Body = string.Empty,
            BodyFormat = "text",
            ReceivedDateTime = (s.InternalDate ?? envelope?.Date ?? DateTimeOffset.MinValue).UtcDateTime,
            IsRead = s.Flags?.HasFlag(MessageFlags.Seen) ?? false,
            IsDraft = s.Flags?.HasFlag(MessageFlags.Draft) ?? false,
            DraftId = s.Flags?.HasFlag(MessageFlags.Draft) == true ? FormatEmailId(folder, uidValidity, s.UniqueId.Id) : null,
            HasAttachments = hasAttachments,
            UnsubscribeInfo = UnsubscribeHeaderParser.Parse(listUnsub, listUnsubPost)
        };
    }

    private static EmailMessage MessageToEmail(
        MimeMessage m, string folder, uint uidValidity, uint uid, string accountId, bool isRead, bool isDraft = false)
    {
        var from = m.From.Mailboxes.FirstOrDefault();
        var (body, format) = ExtractBody(m);

        // IMAP has no native attachment IDs; use a positional synthetic id.
        // Stable for the lifetime of the message structure on the server.
        var attachments = m.Attachments
            .OfType<MimePart>()
            .Select((p, i) => new EmailAttachment
            {
                Name = p.FileName ?? "(unnamed)",
                Size = p.Content?.Stream?.Length ?? 0,
                ContentType = p.ContentType?.MimeType ?? "application/octet-stream",
                AttachmentId = $"part-{i}",
            })
            .ToList();

        return new EmailMessage
        {
            Id = FormatEmailId(folder, uidValidity, uid),
            AccountId = accountId,
            Subject = m.Subject ?? string.Empty,
            From = from?.Address ?? string.Empty,
            FromName = from?.Name ?? string.Empty,
            To = m.To.Mailboxes.Select(a => a.Address).ToList(),
            Cc = m.Cc.Mailboxes.Select(a => a.Address).ToList(),
            Body = body,
            BodyFormat = format,
            ReceivedDateTime = m.Date.UtcDateTime,
            IsRead = isRead,
            IsDraft = isDraft,
            DraftId = isDraft ? FormatEmailId(folder, uidValidity, uid) : null,
            HasAttachments = attachments.Count > 0,
            Attachments = attachments,
            UnsubscribeInfo = UnsubscribeHeaderParser.Parse(
                m.Headers["List-Unsubscribe"],
                m.Headers["List-Unsubscribe-Post"])
        };
    }

    private static (string Body, string Format) ExtractBody(MimeMessage m)
    {
        if (m.HtmlBody is { Length: > 0 } html)
            return (html, "html");
        if (m.TextBody is { Length: > 0 } text)
            return (text, "text");
        return (string.Empty, "text");
    }

    private static string? HeaderValue(HeaderList? headers, string name)
    {
        if (headers is null) return null;
        var header = headers.FirstOrDefault(h => string.Equals(h.Field, name, StringComparison.OrdinalIgnoreCase));
        return header?.Value;
    }

    private static IEnumerable<string> SplitAddresses(string addresses) =>
        addresses.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void EnsureUidValidity(IMailFolder folder, uint expected, string accountId, string folderName)
    {
        if (folder.UidValidity == expected) return;
        throw new ProviderOperationException(
            $"Email ID is no longer valid: folder '{folderName}' on account '{accountId}' " +
            $"has UIDVALIDITY {folder.UidValidity}, but the ID was created with {expected}. " +
            "Re-list the folder to get current IDs.");
    }

    internal sealed record ImapAccountConfig(
        string AccountId,
        string ImapHost, int ImapPort,
        string SmtpHost, int SmtpPort,
        string Username, string Password,
        string InboxFolder, string SentFolder, string TrashFolder, string JunkFolder,
        AccountInfo Account,
        string? DraftsFolder = null);

    // ── Disposal ─────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var conn in _imapConnections.Values)
        {
            await conn.Gate.WaitAsync();
            try
            {
                await EvictClientAsync(conn);
            }
            finally
            {
                conn.Gate.Release();
                conn.Gate.Dispose();
            }
        }

        _imapConnections.Clear();
        GC.SuppressFinalize(this);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var conn in _imapConnections.Values)
        {
            try { conn.Client?.Dispose(); }
            catch { /* best effort during teardown */ }
            conn.Gate.Dispose();
        }

        _imapConnections.Clear();
        GC.SuppressFinalize(this);
    }
}
