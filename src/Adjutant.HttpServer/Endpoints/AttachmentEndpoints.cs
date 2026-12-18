using Adjutant.Core.Services;
using Adjutant.HttpServer.Security;

namespace Adjutant.HttpServer.Endpoints;

public static class AttachmentEndpoints
{
    /// <summary>
    /// Maps the attachment endpoints and returns the group, so the caller can attach the same
    /// authorization policy that guards the MCP endpoint.
    /// </summary>
    public static RouteGroupBuilder MapAttachmentEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/attachments")
            .WithTags("Attachments")
            .DisableAntiforgery();

        group.MapPost("/", UploadAsync)
            .WithName("UploadAttachment")
            .WithSummary("Upload a binary attachment for use in send_email.")
            .Produces<UploadResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status507InsufficientStorage);

        group.MapGet("/{attachmentId}", DownloadAsync)
            .WithName("DownloadAttachment")
            .WithSummary("Read the bytes of a stored attachment without consuming it. Entry remains in the store until send_email consumes it, DELETE removes it, or TTL expires.")
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapDelete("/{attachmentId}", DeleteAsync)
            .WithName("DeleteAttachment")
            .WithSummary("Remove an attachment from the store before its TTL.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }

    /// <summary>The path of the attachment link endpoints; a link is this path plus its token.</summary>
    public const string LinkPath = "/attachments/links";

    /// <summary>
    /// Maps the attachment link endpoints. They take no credential: the single-use token in the
    /// path stands for the caller that created it with an MCP tool (<see cref="AttachmentLinkStore"/>).
    /// </summary>
    public static RouteGroupBuilder MapAttachmentLinkEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup(LinkPath)
            .WithTags("Attachments")
            .DisableAntiforgery()
            .AllowAnonymous();

        group.MapPost("/{token}", UploadByLinkAsync)
            .WithName("UploadAttachmentByLink")
            .WithSummary("Upload one file with a single-use link from create_attachment_upload_link.")
            .Produces<UploadResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{token}", DownloadByLinkAsync)
            .WithName("DownloadAttachmentByLink")
            .WithSummary("Download one attachment with a single-use link from create_attachment_download_link.")
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }

    private static async Task<IResult> UploadByLinkAsync(
        string token,
        HttpRequest request,
        AttachmentLinkStore links,
        HttpMcpCallerContextAccessor callers,
        IAttachmentStore store,
        ILogger<InMemoryAttachmentStore> logger,
        CancellationToken cancellationToken)
    {
        NoStore(request.HttpContext.Response);
        if (links.Redeem(token, AttachmentLinkKind.Upload) is not { } link)
            return LinkNotFound();
        if (!await AttachmentLinkCredentials.StillValidAsync(link.Caller, request.HttpContext.RequestServices, cancellationToken))
            return LinkNotFound();

        return await callers.RunAsAsync(link.Caller, () => UploadAsync(request, store, logger, cancellationToken));
    }

    private static async Task<IResult> DownloadByLinkAsync(
        string token,
        HttpResponse response,
        AttachmentLinkStore links,
        HttpMcpCallerContextAccessor callers,
        IAttachmentStore store,
        CancellationToken cancellationToken)
    {
        NoStore(response);
        if (links.Redeem(token, AttachmentLinkKind.Download) is not { } link)
            return LinkNotFound();
        if (!await AttachmentLinkCredentials.StillValidAsync(link.Caller, response.HttpContext.RequestServices, cancellationToken))
            return LinkNotFound();

        // The store checks access again as the link's caller: the attachment may have been sent or
        // deleted, or its account taken out of the caller's scope, since the link was made.
        return await callers.RunAsAsync(link.Caller, () => Task.FromResult(DownloadAsync(link.AttachmentId!, store)));
    }

    private static IResult LinkNotFound() =>
        Results.Problem(
            title: "Link not found",
            detail: "The link is unknown, expired, or already used. Ask for a new link.",
            statusCode: StatusCodes.Status404NotFound);

    // The URL is the credential, so keep the response out of caches and the link out of referrers.
    private static void NoStore(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.XContentTypeOptions = "nosniff";
    }

    private static IResult DownloadAsync(
        string attachmentId,
        IAttachmentStore store)
    {
        var entry = store.TryRead(attachmentId);
        if (entry == null)
        {
            return Results.Problem(
                title: "Attachment not found",
                detail: "No accessible attachment was found for that ID.",
                statusCode: StatusCodes.Status404NotFound);
        }

        return Results.File(
            entry.Bytes,
            contentType: entry.ContentType ?? "application/octet-stream",
            fileDownloadName: entry.Name);
    }

    private static IResult DeleteAsync(
        string attachmentId,
        IAttachmentStore store)
    {
        return store.TryDelete(attachmentId)
            ? Results.NoContent()
            : Results.Problem(
                title: "Attachment not found",
                detail: "No accessible attachment was found for that ID.",
                statusCode: StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> UploadAsync(
        HttpRequest request,
        IAttachmentStore store,
        ILogger<InMemoryAttachmentStore> logger,
        CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType)
        {
            return Results.Problem(
                title: "Multipart form-data required",
                detail: "POST a multipart/form-data body with exactly one file part.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var max = request.HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<AttachmentStoreOptions>>().Value.MaxBytesPerAttachment;
        var limit = (long)max + 64 * 1024;
        if (request.ContentLength > limit) return Results.StatusCode(413);
        if (request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = Math.Min(size.MaxRequestBodySize ?? limit, limit);
        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(cancellationToken);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == 413)
        {
            return Results.StatusCode(413);
        }
        catch (Exception)
        {
            return Results.Problem(
                title: "Invalid multipart body",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (form.Files.Count != 1)
        {
            return Results.Problem(
                title: "Exactly one file required",
                detail: $"Got {form.Files.Count} file parts; expected 1.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var file = form.Files[0];

        if (file.Length > max) return Results.StatusCode(413);
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, cancellationToken);
        var bytes = ms.ToArray();

        var result = store.TryPut(file.FileName, file.ContentType, bytes, out var stored);
        if (result != AttachmentPutResult.Stored || stored is null)
        {
            logger.LogWarning("Attachment upload rejected ({Reason}): size={Size}", result, bytes.Length);
            return result switch
            {
                AttachmentPutResult.TooLarge => Results.Problem(
                    title: "Attachment too large",
                    detail: "Each upload must be 10 MB or less.",
                    statusCode: StatusCodes.Status413PayloadTooLarge),
                // 413, not 507 or 429: the limit is this caller's own share, and the server itself
                // still has room. HTTP clients and resilience handlers retry 429 and 5xx on their
                // own, which cannot help until the caller sends or deletes attachments, or they expire.
                AttachmentPutResult.OwnerQuotaFull => Results.Problem(
                    title: "Attachment quota full",
                    detail: "Your attachment quota is full. Send or delete attachments you uploaded, " +
                            "or wait for them to expire, then try again.",
                    statusCode: StatusCodes.Status413PayloadTooLarge),
                _ => Results.Problem(
                    title: "Attachment store full",
                    detail: "Server attachment cache is at capacity. Try again in a few minutes.",
                    statusCode: StatusCodes.Status507InsufficientStorage),
            };
        }

        return Results.Created(
            $"/attachments/{stored.Id}",
            new UploadResponse(stored.Id, stored.Name, stored.ContentType, bytes.Length, stored.ExpiresAt));
    }

    public sealed record UploadResponse(
        string AttachmentId,
        string Name,
        string? ContentType,
        long Size,
        DateTimeOffset ExpiresAt);
}
