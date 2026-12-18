using System.Security.Cryptography;
using System.Text;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using MimeKit;
using ModelContextProtocol;

namespace Adjutant.Core.Security;

/// <summary>HTTP only. Approval is consumed before SMTP, even on ambiguous delivery failure.</summary>
public sealed class MailApprovals(IMcpCallerContextAccessor callers, TimeProvider clock, ReviewOrigin? origin = null)
{
    public sealed record Review(Guid Id, AccountInfo Account, string Draft, string Credential,
        string Digest, string Preview, DateTimeOffset Expires, bool Approved = false);

    private readonly Dictionary<Guid, Review> _pending = [];
    private readonly Lock _gate = new();

    private void Prune()
    {
        foreach (var item in _pending.Values.Where(x => x.Expires <= clock.GetUtcNow()).ToArray())
            _pending.Remove(item.Id);
    }

    public void Invalidate(string accountId, string? draft = null)
    {
        lock (_gate)
        {
            foreach (var item in _pending.Values.Where(x =>
                x.Account.Id.Equals(accountId, StringComparison.OrdinalIgnoreCase) &&
                (draft is null || x.Draft == draft)).ToArray())
                _pending.Remove(item.Id);
        }
    }

    public Review? Find(Guid id)
    {
        lock (_gate)
        {
            Prune();
            return _pending.GetValueOrDefault(id);
        }
    }

    public bool Decide(Review item, bool approve)
    {
        lock (_gate)
        {
            Prune();
            if (item.Approved || !ReferenceEquals(_pending.GetValueOrDefault(item.Id), item))
                return false;
            if (approve)
                _pending[item.Id] = item with { Approved = true };
            else
                _pending.Remove(item.Id);
            return true;
        }
    }

    internal bool AllowsDirect(AccountInfo account)
    {
        var caller = callers.Current;
        return caller.NativeWrites && caller.CredentialId is not null && caller.CanAccessAccount(account) &&
            caller.AllowsAccount(account.Id) && AccountActivity.IsActive(account) &&
            AccountCapabilities.IsAllowed(account, AccountPermission.EmailSend);
    }

    public void Require(AccountInfo account, string draft, MailboxAddress sender, MimeMessage message)
    {
        var credential = callers.Current.CredentialId
            ?? throw new McpException("Sending requires an authenticated MCP credential.");
        if (message.From.Count != 1 || message.From[0] is not MailboxAddress from ||
            from.Address != sender.Address || message.Sender is not null ||
            message.Headers.Any(h => h.Field.StartsWith("Resent-", StringComparison.OrdinalIgnoreCase)))
            throw new McpException("Draft sender does not match the configured sender.");

        if (AllowsDirect(account)) return;

        using var hash = SHA256.Create();
        using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
            message.WriteTo(stream);
        var digest = Convert.ToHexString(hash.Hash!);
        var preview = Preview(message);
        lock (_gate)
        {
            Prune();
            var existing = _pending.Values.FirstOrDefault(x => x.Account.Id == account.Id &&
                x.Draft == draft && x.Credential == credential);
            if (existing is not null)
            {
                if (existing.Digest == digest && existing.Account.HasSameConnection(account))
                {
                    if (!existing.Approved)
                        throw Pending(existing.Id);
                    _pending.Remove(existing.Id);
                    return;
                }
                _pending.Remove(existing.Id);
            }

            if (_pending.Count >= 64)
                throw new McpException("Too many pending reviews. Try again later.");
            var id = Guid.NewGuid();
            _pending[id] = new(id, account, draft, credential, digest, preview, clock.GetUtcNow().AddMinutes(5));
            throw Pending(id);
        }
    }

    internal sealed class ReviewRequired(string url) : Exception("Mail review required.")
    {
        public string Url { get; } = url;
    }

    private Exception Pending(Guid id) => origin is null
        ? new McpException($"Not sent. Review at /admin/ui/mail-review/{id} within five minutes. Retry send_draft only after approval.")
        : new ReviewRequired($"{origin.BaseUrl}/admin/ui/mail-review/{id}");

    private static string Preview(MimeMessage message)
    {
        var result = new StringBuilder();
        // Display actual mailbox addresses separately from untrusted display names and body.
        static string Addresses(InternetAddressList list) =>
            string.Join(", ", list.Mailboxes.Select(m => m.Address));
        result.AppendLine($"Von: {Addresses(message.From)}")
            .AppendLine($"An: {Addresses(message.To)}")
            .AppendLine($"Cc: {Addresses(message.Cc)}")
            .AppendLine($"Bcc: {Addresses(message.Bcc)}")
            .AppendLine($"Reply-To: {Addresses(message.ReplyTo)}")
            .AppendLine($"Betreff: {message.Subject}");
        foreach (var part in message.BodyParts)
        {
            result.AppendLine().AppendLine($"[{part.ContentType.MimeType}]");
            if (part is TextPart text && !text.IsAttachment)
                result.AppendLine(text.Text);
            else
            {
                result.AppendLine($"File: {part.ContentDisposition?.FileName ?? part.ContentType.Name ?? "(unnamed)"}");
                using var hash = SHA256.Create();
                using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
                {
                    if (part is MimePart file && file.Content is not null)
                        file.Content.DecodeTo(stream);
                    else
                        part.WriteTo(stream);
                }
                result.AppendLine($"SHA-256: {Convert.ToHexString(hash.Hash!)}");
            }
        }
        if (result.Length > 256_000)
            throw new McpException("Draft too large for full review. Send manually.");
        return result.ToString();
    }
}
