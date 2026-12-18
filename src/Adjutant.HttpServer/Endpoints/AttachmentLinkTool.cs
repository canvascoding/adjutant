using System.ComponentModel;
using System.Text.Json;
using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.HttpServer.Identity;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Protocol;

namespace Adjutant.HttpServer.Endpoints;

/// <summary>
/// Hands out single-use links to the attachment endpoints, so an agent can move file bytes with a
/// plain HTTP client (curl) instead of through tool arguments, without holding the MCP
/// credential itself. HTTP server only: the links point at this server's endpoints.
/// </summary>
[McpServerToolType]
public sealed class AttachmentLinkTool(
    IMcpCallerContextAccessor callerContext,
    AttachmentLinkStore links,
    IAttachmentStore attachments,
    IHttpContextAccessor http,
    IOptionsMonitor<AdjutantConfiguration> config,
    IOptions<AttachmentStoreOptions> storeOptions,
    ILogger<AttachmentLinkTool> logger)
{
    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = true, Idempotent = false), Description(
        "Get a single-use URL to upload one local file into the attachment store, for send_email. " +
        "Use it when the file is on the agent's disk: run the returned curl command (multipart/form-data, one part named 'file'), " +
        "no credential needed. The response is JSON with an attachmentId; pass it to send_email as { \"attachmentId\": ... }. " +
        "The URL works once and expires after 5 minutes; get a new one for each file.")]
    public string CreateAttachmentUploadLink()
    {
        var link = Create(AttachmentLinkKind.Upload, attachmentId: null);
        var url = Url(link);
        return JsonSerializer.Serialize(new
        {
            url,
            method = "POST",
            formField = "file",
            maxBytes = storeOptions.Value.MaxBytesPerAttachment,
            expiresAt = link.ExpiresAt,
            example = $"curl -sS -F \"file=@/path/to/file.pdf\" '{url}'",
        });
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = true, Idempotent = false), Description(
        "Get a single-use URL to download the bytes of a stored attachment to the agent's disk, with no size cap from tool results. " +
        "attachmentId is a server-store ID: from get_email_attachment (mode 'stash') or from an upload. " +
        "Run the returned curl command; no credential needed. The attachment stays in the store (send_email can still use it). " +
        "The URL works once and expires after 5 minutes.")]
    public string CreateAttachmentDownloadLink(
        [Description("Required. Server-store attachmentId from get_email_attachment (stash mode) or from an upload. Not the provider-side ID from get_email_details.")] string attachmentId)
    {
        if (string.IsNullOrWhiteSpace(attachmentId))
            throw new McpException($"{nameof(attachmentId)} is required");

        // Checked now as well as on download, so a wrong or inaccessible ID fails here, where the
        // agent can see why, rather than as a 404 from curl.
        var entry = attachments.TryRead(attachmentId)
            ?? throw new McpException(
                $"Attachment '{attachmentId}' was not found, has expired, was already sent, or is outside this credential's scope. " +
                "Stash it again with get_email_attachment.");

        var link = Create(AttachmentLinkKind.Download, entry.Id);
        var url = Url(link);
        return JsonSerializer.Serialize(new
        {
            url,
            method = "GET",
            name = entry.Name,
            contentType = entry.ContentType,
            size = entry.Bytes.LongLength,
            expiresAt = link.ExpiresAt,
            example = $"curl -sS -f -o '{SafeFileName(entry.Name)}' '{url}'",
        });
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = true, Idempotent = false)]
    [Description("Return the original stored file as a single-use HTTPS MCP resource link. Pass the attachmentId from get_email_attachment in stash mode. Only use when the user requests the file. The link expires within five minutes.")]
    public CallToolResult ExportAttachment(string attachmentId)
    {
        if (callerContext.Current.CredentialId is null)
            throw new McpException("File export requires authentication.");
        // Never build a bearer link from a caller-controlled Host header.
        var origin = McpResource.ConfiguredOrigin(config.CurrentValue.ExternalBaseUrl);
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0)
            throw new McpException("Set Adjutant:ExternalBaseUrl to the trusted HTTPS server origin.");
        var entry = attachments.TryRead(attachmentId)
            ?? throw new McpException("Attachment not available. Stash it again with get_email_attachment.");
        var link = Create(AttachmentLinkKind.Download, entry.Id);
        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = "Original file. Download once before " +
                    (entry.ExpiresAt < link.ExpiresAt ? entry.ExpiresAt : link.ExpiresAt).ToString("O") },
                new ResourceLinkBlock
                {
                    Uri = origin.TrimEnd('/') + AttachmentEndpoints.LinkPath + "/" + link.Token,
                    Name = SafeFileName(entry.Name),
                    MimeType = entry.ContentType ?? "application/octet-stream",
                    Size = entry.Bytes.LongLength
                }
            ]
        };
    }

    private AttachmentLink Create(AttachmentLinkKind kind, string? attachmentId)
    {
        var caller = callerContext.Current;
        var link = links.Create(kind, caller, attachmentId)
            ?? throw new McpException("Too many attachment links are open on the server. Try again in a few minutes.");

        // The token is the credential; it is never logged.
        logger.LogInformation("Attachment {Kind} link created for credential {CredentialId}, expires {ExpiresAt:O}",
            kind, caller.CredentialId ?? "anonymous", link.ExpiresAt);
        return link;
    }

    private string Url(AttachmentLink link)
    {
        var origin = http.HttpContext?.Request is { } request
            ? McpResource.Canonical(request, config.CurrentValue.ExternalBaseUrl)
            : McpResource.ConfiguredOrigin(config.CurrentValue.ExternalBaseUrl)
              ?? throw new McpException("The server cannot tell its own address. Set Adjutant:ExternalBaseUrl.");
        return origin.TrimEnd('/') + AttachmentEndpoints.LinkPath + "/" + link.Token;
    }

    // For the example command only: keep the name inside the current directory and the quotes.
    private static string SafeFileName(string name)
    {
        var safe = new string(Path.GetFileName(name)
            .Select(c => c == '\'' || char.IsControl(c) || Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)
            .ToArray());
        return string.IsNullOrWhiteSpace(safe) || safe is "." or ".." ? "attachment" : safe;
    }
}

/// <summary>Expose only export in the read-only profile. No upload or generic link tools.</summary>
[McpServerToolType]
public sealed class ExportOnlyTool(AttachmentLinkTool tool)
{
    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = true, Idempotent = false)]
    [Description("Only on explicit request, return a single-use HTTPS link to the original stashed attachment.")]
    public CallToolResult ExportAttachment(string attachmentId)
        => tool.ExportAttachment(attachmentId);
}
