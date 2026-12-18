using System.Net;
using System.Net.Mail;
using Adjutant.Core.Configuration;
using Adjutant.HttpServer.Identity;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;

namespace Adjutant.HttpServer.Security;

/// <summary>Personal, permission-scoped ChatGPT endpoint. Trust socket peers, never an admin header.</summary>
public sealed record PublicProfile(Uri Origin, IPAddress Proxy, IPAddress? AdminProxy, bool Export)
{
    private static readonly object PrivatePeer = new();
    internal static bool IsPrivate(HttpContext? context) => context?.Items[PrivatePeer] is true;
    internal bool ReviewedWrites { get; init; }
    internal bool NativeWrites { get; init; }
    internal bool CanEditContacts(System.Security.Claims.ClaimsPrincipal? principal) =>
        NativeWrites && principal?.HasClaim(AuthorizationEndpoint.ContactsClaim, "yes") == true &&
        principal.HasClaim(AuthorizationEndpoint.ContactWriteClaim, "yes");
    internal bool CanDeleteContacts(System.Security.Claims.ClaimsPrincipal? principal) =>
        CanEditContacts(principal) && principal!.HasClaim(AuthorizationEndpoint.ContactDeleteClaim, "yes");
    internal const string NativeGrant = "chatgpt-direct-v1";
    internal bool IsNative(System.Security.Claims.ClaimsPrincipal? principal) =>
        NativeWrites && principal?.FindFirst(AuthorizationEndpoint.ProfileClaim)?.Value == NativeGrant;
    internal bool CanWrite(System.Security.Claims.ClaimsPrincipal? principal) => IsNative(principal) || IsReviewed(principal);
    internal const string ReviewedGrant = "reviewed-v1";
    internal string ReadGrant => Export ? "read-export" : "read";
    internal bool IsReviewed(System.Security.Claims.ClaimsPrincipal? principal) =>
        ReviewedWrites && principal?.FindFirst(AuthorizationEndpoint.ProfileClaim)?.Value == ReviewedGrant;

    internal Uri? AdminOrigin { get; init; }
    internal LocalAccess? Local { get; init; }
    internal const string Client = "https://chatgpt.com/oauth/client.json";
    internal const string Redirect = "https://chatgpt.com/connector_platform_oauth_redirect";

    internal static PublicProfile? Load(IConfiguration config, bool production)
    {
        if (!config.GetValue<bool>("PublicProfile:Enabled")) return null;
        var auth = config.GetSection("AdminAuth").Get<AdminAuthConfiguration>() ?? new();
        var server = config.GetSection("Adjutant").Get<AdjutantConfiguration>() ?? new();
        var autoForward = Environment.GetEnvironmentVariable("ASPNETCORE_FORWARDEDHEADERS_ENABLED");
        var local = config["PublicProfile:LocalCodeSha256"] is { } digest ? new LocalAccess(digest) : null;
        var privateHost = config["PublicProfile:AdminOrigin"];
        Uri? adminOrigin = null;
        if (privateHost is not null &&
            (!Uri.TryCreate(privateHost, UriKind.Absolute, out adminOrigin) ||
             !adminOrigin.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase) ||
             adminOrigin.Scheme != "https" || adminOrigin.UserInfo.Length != 0 ||
             privateHost != adminOrigin.GetLeftPart(UriPartial.Authority) ||
             config["PublicProfile:AdminProxy"] is null || local is null))
            throw new InvalidOperationException("Private local login requires a Tailscale HTTPS origin and admin proxy.");
        var validIdentity = local is null
            ? auth.ConfiguredProviderSchemes().ToList() is ["google"] && auth.GetProvider("google")?.Authority == "https://accounts.google.com"
            : !auth.ConfiguredProviderSchemes().Any() && (config["PublicProfile:AdminProxy"] is null || adminOrigin is not null);
        if (!production || !server.Mcp.RequireApiKey || !server.Mcp.EnableOAuth ||
            !Uri.TryCreate(server.ExternalBaseUrl, UriKind.Absolute, out var origin) ||
            origin.Scheme != "https" || origin.IsLoopback || origin.UserInfo.Length != 0 ||
            server.ExternalBaseUrl.TrimEnd('/') != origin.GetLeftPart(UriPartial.Authority) ||
            auth.AllowTokenLogin != false || auth.AllowedEmails is not [var email] ||
            !MailAddress.TryCreate(email, out var address) || address.Address != email || email.Contains('*') ||
            !validIdentity ||
            !IPAddress.TryParse(config["PublicProfile:Proxy"], out var proxy) ||
            autoForward == "1" || string.Equals(autoForward, "true", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PublicProfile requires Production, HTTPS origin, explicit proxy, OAuth enforcement and one local or Google identity with token login disabled.");

        var admin = config["PublicProfile:AdminProxy"] is { } ip ? IPAddress.Parse(ip) : null;
        if (adminOrigin?.Host == origin.Host)
            throw new InvalidOperationException("Public and private hosts must be distinct.");
        if (admin?.MapToIPv6().Equals(proxy.MapToIPv6()) == true)
            throw new InvalidOperationException("AdminProxy must be a separate private gateway.");
        var writes = config.GetValue<bool>("PublicProfile:ReviewedWrites");
        var native = config.GetValue<bool>("PublicProfile:NativeWrites");
        if (native && !writes)
            throw new InvalidOperationException("NativeWrites requires the secured ReviewedWrites profile.");
        if (writes && adminOrigin is null)
            throw new InvalidOperationException("Reviewed writes require a private Tailscale console.");
        return new(origin, proxy, admin, config.GetValue<bool>("PublicProfile:AllowAttachmentExport"))
            { Local = local, AdminOrigin = adminOrigin, ReviewedWrites = writes, NativeWrites = native };
    }

    internal static void Configure(WebApplication app, PublicProfile? profile)
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1
        };
        if (profile is not null)
        {
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            options.KnownProxies.Add(profile.Proxy);
            if (profile.AdminProxy is not null) options.KnownProxies.Add(profile.AdminProxy);
            app.Use(async (http, next) =>
            {
                var peer = http.Connection.RemoteIpAddress?.MapToIPv6();
                if (peer is not null && IPAddress.IsLoopback(peer) && http.Request.Path.Value is "/health" or "/health/ready")
                {
                    await next(http);
                    return;
                }
                var admin = peer?.Equals(profile.AdminProxy?.MapToIPv6()) == true;
                if (!admin && peer?.Equals(profile.Proxy.MapToIPv6()) != true)
                {
                    http.Response.StatusCode = 403;
                    return;
                }
                http.Items[PrivatePeer] = admin;
                await next(http);
            });
        }
        app.UseForwardedHeaders(options);
        app.Use(async (http, next) =>
        {
            var request = http.Request;
            var path = request.Path.Value ?? "";
            if (profile is not null && http.Items.TryGetValue(PrivatePeer, out var admin))
            {
                http.Response.Headers.XFrameOptions = "DENY";
                http.Response.Headers["Referrer-Policy"] = admin is true && profile.AdminOrigin is not null ? "same-origin" : "no-referrer";
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                http.Response.Headers.CacheControl = "no-store";
                var tailnet = admin is true ? profile.AdminOrigin : null;
                if (!request.IsHttps || !string.Equals(request.Host.Value, (tailnet ?? profile.Origin).Authority, StringComparison.OrdinalIgnoreCase))
                {
                    http.Response.StatusCode = 403;
                    return;
                }
                if (tailnet is not null)
                {
                    if (FunnelRequest.IsFunnel(http) || !IsTailnetAddress(http.Connection.RemoteIpAddress) ||
                        (request.Headers.TryGetValue("Origin", out var browserOrigin) &&
                         !string.Equals(browserOrigin.ToString(), tailnet.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)))
                    {
                        http.Response.StatusCode = 403;
                        return;
                    }
                    if (path == "/" && HttpMethods.IsGet(request.Method))
                    {
                        http.Response.Redirect("/admin/ui");
                        return;
                    }
                }
                if ((admin is not true && !profile.PublicRoute(path, request.Method)) ||
                    (tailnet is not null && !profile.PrivateRoute(request.Path)))
                {
                    http.Response.StatusCode = 404;
                    return;
                }
                if (path == "/" && request.Query.ContainsKey("access_token"))
                {
                    http.Response.StatusCode = 400;
                    return;
                }
                if (request.ContentLength > 1024 * 1024)
                {
                    http.Response.StatusCode = 413;
                    return;
                }
                if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                    size.MaxRequestBodySize = 1024 * 1024;
            }

            if ((path == "/" || request.Path.StartsWithSegments("/attachments") ||
                 request.Path.StartsWithSegments("/sse") || request.Path.StartsWithSegments("/message")) &&
                request.Headers.TryGetValue("Origin", out var origin) &&
                !string.Equals(origin.ToString(), profile?.Origin.GetLeftPart(UriPartial.Authority) ??
                    McpResource.Canonical(request).TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                http.Response.StatusCode = 403;
                return;
            }
            await next(http);
        });
    }

    private static readonly System.Net.IPNetwork Tail4 = System.Net.IPNetwork.Parse("100.64.0.0/10");
    private static readonly System.Net.IPNetwork Tail6 = System.Net.IPNetwork.Parse("fd7a:115c:a1e0::/48");
    private static bool IsTailnetAddress(IPAddress? address) => address is not null &&
        (Tail4.Contains(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address) || Tail6.Contains(address));

    private bool PrivateRoute(PathString path) =>
        (ReviewedWrites && (path.StartsWithSegments("/admin/ui/mail-review") ||
                            path.StartsWithSegments("/admin/ui/calendar-review"))) ||
        path == "/admin/ui" || path == "/admin/ui/" || path == "/admin/ui/login" ||
        path == "/admin/auth/logout" || path == "/admin/ui/access" ||
        path.StartsWithSegments("/admin/ui/accounts") || path.StartsWithSegments("/_blazor") ||
        path.StartsWithSegments("/_framework") || path.StartsWithSegments("/css") ||
        path.StartsWithSegments("/icons") || path == "/favicon.ico" || path == "/favicon.svg";

    private bool PublicRoute(string path, string method) =>
        path is "/" or "/.well-known/oauth-protected-resource" or "/.well-known/oauth-authorization-server"
            or "/.well-known/openid-configuration" or "/.well-known/jwks" or "/.well-known/jwks.json"
            or "/connect/authorize" or "/connect/consent" or "/connect/token" or "/connect/revoke"
            or "/admin/ui/login" or "/admin/auth/logout"
        || (Local is null && path is "/admin/auth/login/google" or "/admin/auth/signin/google")
        || (method == "GET" && (path.StartsWith("/css/", StringComparison.Ordinal)
            || path.StartsWith("/_framework/", StringComparison.Ordinal)
            || ((Export || ReviewedWrites) && path.StartsWith("/attachments/links/", StringComparison.Ordinal))));
}
