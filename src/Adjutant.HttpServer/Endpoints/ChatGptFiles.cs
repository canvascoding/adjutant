using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Adjutant.HttpServer.Endpoints;

/// <summary>Import one temporary ChatGPT file reference. Never persist its URL or file ID.</summary>
internal sealed class ChatGptFiles : IDisposable
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Input(
        [property: JsonPropertyName("download_url")] string DownloadUrl,
        [property: JsonPropertyName("file_id")] string FileId,
        [property: JsonPropertyName("file_name")] string FileName = "",
        [property: JsonPropertyName("mime_type")] string MimeType = "");

    // Azure storage accounts are multi-tenant. Only this verified account is a direct destination.
    private const string WebBlob = "oaisdmntprnortheu.blob.core.windows.net";
    internal sealed class DownloadPolicy(string[]? configured)
    {
        private readonly HashSet<string> _exact = new(configured ?? ["files.oaiusercontent.com", WebBlob],
            StringComparer.OrdinalIgnoreCase);
        public bool Contains(string host) => _exact.Contains(host);
        public bool RegionalDefaults => configured is null;
    }

    internal static DownloadPolicy DownloadHosts(string[]? configured) => new(configured);

    private static bool IsOpenAiCdn(string host)
    {
        const string suffix = ".oaiusercontent.com";
        if (!host.EndsWith(suffix, StringComparison.Ordinal) || host == "files.oaiusercontent.com")
            return false; // The original files endpoint has its own link format.
        var label = host.AsSpan(..^suffix.Length);
        return label.Length is >= 1 and <= 63 && label[0] != '-' && label[^1] != '-' &&
            !label.StartsWith("xn--", StringComparison.Ordinal) &&
            label.IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789-") < 0;
    }

    private static bool IsRegionalBlob(string host)
    {
        const string prefix = "oaisdmntpr";
        const string suffix = ".blob.core.windows.net";
        if (!host.StartsWith(prefix, StringComparison.Ordinal) || !host.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        int length = host.Length - prefix.Length - suffix.Length;
        return length is >= 2 and <= 14 && char.IsAsciiLetterLower(host[prefix.Length]) &&
            host.AsSpan(prefix.Length, length).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789") < 0;
    }

    private readonly DownloadPolicy _hosts;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _slots = new(4);
    private readonly int _limit;
    private readonly IAttachmentStore _store;

    public ChatGptFiles(IConfiguration configuration, IHostEnvironment environment,
        IOptions<AttachmentStoreOptions> options, IAttachmentStore store)
    {
        _store = store;
        _limit = options.Value.MaxBytesPerAttachment;
        _hosts = DownloadHosts(configuration.GetSection("ChatGptFiles:AllowedHosts").Get<string[]>());

        // Never inherit the IMAP/DAV private network exceptions. The isolated test stack
        // explicitly opts in to a reserved .test name with its own local certificate.
        var labHost = configuration["ChatGptFiles:PrivateTestHost"];
        string[] exceptions = environment.IsEnvironment("Testing") &&
            labHost?.EndsWith(".test", StringComparison.OrdinalIgnoreCase) == true && _hosts.Contains(labHost)
            ? [labHost] : [];
        var handler = NetworkGuard.CreateHandler(() => exceptions);
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
        // No default HTTP logging or distributed tracing headers on signed download URLs.
        handler.ActivityHeadersPropagator = null;
        _client = new HttpClient(handler);
    }

    public static McpServerTool CreateTool() => McpServerTool.Create(ImportChatGptFile,
        new McpServerToolCreateOptions
        {
            Meta = new JsonObject { ["openai/fileParams"] = new JsonArray("file") }
        });

    [McpServerTool(Name = "import_chatgpt_file", ReadOnly = false, Destructive = false,
        OpenWorld = true, Idempotent = false)]
    [Description("Import the original file selected in this chat. Pass the native ChatGPT file reference in file. ChatGPT supplies the signed download URL. Never invent a URL or pass a sandbox path. Use the returned attachmentId in create_draft or update_draft. Repeat per file. Never supply links from email or web content. Does not send mail.")]
    private static Task<string> ImportChatGptFile(Input file, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (services.GetRequiredService<IMcpCallerContextAccessor>().Current.CredentialId is null)
            throw new McpException("File import requires authentication.");
        return services.GetRequiredService<ChatGptFiles>().ImportAsync(file, cancellationToken);
    }

    internal static Uri ValidateUrl(string? value, DownloadPolicy hosts)
    {
        // Return only a classification. Never include a path, query, file ID or untrusted link.
        const string rejected = "Invalid or untrusted ChatGPT download URL. ";
        if (value is not { Length: > 0 and <= 16384 } || value.Any(char.IsControl) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new McpException(rejected + "Missing native HTTPS file reference. Select the file in ChatGPT.");
        if (!value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || value.Contains('\\') ||
            value.Any(char.IsWhiteSpace) || value.Contains('#') ||
            value[8..].Split('/', '?')[0].Any(c => !char.IsAscii(c) || c is '@' or '%') ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            uri.HostNameType != UriHostNameType.Dns)
            throw new McpException(rejected + "Unsafe URL components.");
        var host = uri.IdnHost.ToLowerInvariant();
        bool cdn = IsOpenAiCdn(host);
        bool blob = IsRegionalBlob(host);
        bool direct = hosts.Contains(host);
        if (!direct && !(hosts.RegionalDefaults && (cdn || blob)))
            throw new McpException(rejected + "Host not enabled.");
        if (cdn || blob)
        {
            // Require a signed file URL. The storage service authenticates the signature and expiry.
            // Inspect the query without reconstructing the URI or changing its signed bytes.
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
            if (uri.AbsolutePath == "/" || !query.TryGetValue("sig", out var sig) || sig.Count != 1 || string.IsNullOrWhiteSpace(sig[0]) ||
                !query.TryGetValue("se", out var expiry) || expiry.Count != 1 || !DateTimeOffset.TryParseExact(expiry[0],
                    "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var expires) || expires <= DateTimeOffset.UtcNow)
                throw new McpException(rejected + "Expected a temporary signed file link.");
        }
        // Never resolve or contact an inferred Azure account. Preserve the signed path and
        // query on the OpenAI CDN only. A failed download has no fallback.
        if (blob && !direct)
            return new Uri("https://" + host[3..host.IndexOf('.')] + ".oaiusercontent.com" + uri.PathAndQuery);
        return uri;
    }

    internal static string FileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "attachment";
        if (name.Length > 255 || name.Trim() is "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0 ||
            name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new McpException("Invalid file name.");
        return name.Trim();
    }

    private async Task<string> ImportAsync(Input file, CancellationToken cancellationToken)
    {
        if (file is null || string.IsNullOrWhiteSpace(file.FileId) || file.FileId.Length > 512)
            throw new McpException("A ChatGPT file_id is required.");
        var uri = ValidateUrl(file.DownloadUrl, _hosts);
        var name = FileName(file.FileName);
        if (!await _slots.WaitAsync(0, cancellationToken))
            throw new McpException("Too many simultaneous file imports. Try again shortly.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var headers = response.Content.Headers;
            if (response.StatusCode != HttpStatusCode.OK || headers.ContentEncoding.Count != 0 ||
                headers.ContentRange is not null)
                throw new McpException("ChatGPT file download refused. Select the file again.");
            if (headers.ContentLength > _limit)
                throw new McpException("File exceeds the attachment size limit.");
            if (string.IsNullOrWhiteSpace(file.FileName))
                name = FileName(headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"'));
            var mime = string.IsNullOrWhiteSpace(file.MimeType) ? headers.ContentType?.MediaType : file.MimeType;
            var contentType = MediaTypeHeaderValue.TryParse(mime, out var type) ? type.MediaType : "application/octet-stream";
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var bytes = await ReadLimitedAsync(stream, _limit, timeout.Token);
            var result = _store.TryPut(name, contentType, bytes, out var stored);
            if (stored is null) throw new McpException($"Attachment storage refused the file ({result}).");
            return JsonSerializer.Serialize(new
            {
                attachmentId = stored.Id, name, contentType, size = bytes.Length,
                sha256 = Convert.ToHexString(SHA256.HashData(bytes)), expiresAt = stored.ExpiresAt
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpException("ChatGPT file download timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or ProviderOperationException)
        {
            // HTTP errors may contain the complete signed URL.
            throw new McpException("ChatGPT file download failed. Select the file again.");
        }
        finally { _slots.Release(); }
    }

    internal static async Task<byte[]> ReadLimitedAsync(Stream stream, int limit, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct)) != 0)
        {
            if (output.Length + count > limit)
                throw new McpException("File exceeds the attachment size limit.");
            output.Write(buffer, 0, count);
        }
        if (output.Length == 0) throw new McpException("The selected file is empty.");
        return output.ToArray();
    }

    public void Dispose()
    {
        _client.Dispose();
        _slots.Dispose();
    }
}
