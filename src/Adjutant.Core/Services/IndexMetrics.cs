using MailKit;

namespace Adjutant.Core.Services;

// Count protocol bytes and tagged commands only in the worker's execution context.
// Never retain a command, payload, endpoint or authentication material.
internal sealed class IndexMetrics : IProtocolLogger
{
    internal static readonly AsyncLocal<IndexMetrics?> Active = new();
    internal string? Capabilities;
    internal void RecordCapabilities(MailKit.Net.Imap.ImapCapabilities supported)
    {
        const MailKit.Net.Imap.ImapCapabilities tracked = MailKit.Net.Imap.ImapCapabilities.ListStatus |
            MailKit.Net.Imap.ImapCapabilities.CondStore | MailKit.Net.Imap.ImapCapabilities.QuickResync;
        Capabilities = (supported & tracked).ToString();
    }
    internal long Bytes;
    internal int Commands, Headers, Skipped, Removed;
    public IAuthenticationSecretDetector? AuthenticationSecretDetector { get; set; }
    public void LogConnect(Uri uri) { }
    public void LogServer(byte[] buffer, int offset, int count)
    {
        if (Active.Value is { } stats) stats.Bytes += count;
    }
    public void LogClient(byte[] buffer, int offset, int count)
    {
        if (Active.Value is not { } stats) return;
        stats.Bytes += count;
        var line = buffer.AsSpan(offset, count);
        while (!line.IsEmpty)
        {
            if (line.Length > 9 && line[0] is >= 65 and <= 90 && line[1] is >= 48 and <= 57 && line[9] == 32)
                stats.Commands++;
            var newline = line.IndexOf((byte)10);
            if (newline < 0) break;
            line = line[(newline+1)..];
        }
    }
    public void Dispose() { }
}
