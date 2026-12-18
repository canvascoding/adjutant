using System.Security.Claims;
using System.Text.Encodings.Web;
using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Adjutant.HttpServer.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Adjutant.HttpServer.Security;

/// <summary>
/// Authenticates MCP clients by API key, presented either as
/// <c>Authorization: Bearer &lt;key&gt;</c> or <c>X-Api-Key: &lt;key&gt;</c>.
///
/// This is an authentication scheme rather than middleware on purpose: <c>MapMcp()</c> spreads
/// itself over <c>POST /</c>, <c>GET /sse</c>, and <c>POST /message</c>, so a path-prefix
/// predicate would be brittle. Attaching an authorization policy to the endpoints lets routing
/// decide what is protected, and leaves room for an MCP OAuth 2.1 scheme to be added to the
/// same policy later without touching the endpoint wiring.
/// </summary>
public sealed class McpApiKeyHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "McpApiKey";

    /// <summary>Authorization policy that guards the MCP and attachment endpoints.</summary>
    public const string PolicyName = "McpClient";
    internal const string OptionalPolicyName = "OptionalMcpClient";

    /// <summary>Header accepted as an alternative to <c>Authorization: Bearer</c>.</summary>
    public const string ApiKeyHeader = "X-Api-Key";

    /// <summary>Claim carrying the id of the key that authenticated the request, for audit logs.</summary>
    public const string KeyIdClaimType = "mcp:key_id";
    internal const string OwnerClaimType = "mcp:key_owner";
    internal const string OrganizationClaimType = "mcp:key_organization";

    private const string BearerPrefix = "Bearer ";

    private readonly IMcpKeyStore _keyStore;
    private readonly IOptionsMonitor<AdminAuthConfiguration> _adminAuth;
    private readonly IAdminUserStore _users;

    public McpApiKeyHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory loggerFactory,
        UrlEncoder encoder,
        IMcpKeyStore keyStore,
        IOptionsMonitor<AdminAuthConfiguration> adminAuth,
        IAdminUserStore users)
        : base(options, loggerFactory, encoder)
    {
        _keyStore = keyStore;
        _adminAuth = adminAuth;
        _users = users;
    }

    /// <summary>
    /// True when the owner of a key may still use it: a key without an owner, or an owner who is
    /// on the allow-list and not disabled by an administrator.
    /// </summary>
    public static bool IsOwnerAllowed(string? owner, AdminAuthConfiguration config, IAdminUserStore users) =>
        owner is null || (AdminEmailAllowList.IsAllowed(owner, config.AllowedEmails) && users.IsEnabled(owner));

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Context.RequestServices.GetService<PublicProfile>() is not null)
            return Task.FromResult(AuthenticateResult.NoResult());
        var presented = ExtractKey(Request);

        // No credential at all is not a failure — it lets the policy issue a clean challenge
        // rather than logging a warning for every unauthenticated probe.
        if (presented is null)
            return Task.FromResult(AuthenticateResult.NoResult());

        // The owner is checked inside Validate, so a refused key is not marked as used.
        string? refusedKeyId = null;
        var config = _adminAuth.CurrentValue;
        var key = _keyStore.Validate(presented, candidate =>
        {
            if (IsOwnerAllowed(candidate.Owner, config, _users))
                return true;
            refusedKeyId = candidate.Id;
            return false;
        });
        if (key is null)
        {
            if (refusedKeyId is not null)
            {
                // The owner's email is personal data; the key ID identifies the key.
                Logger.LogWarning(
                    "Rejected MCP request with API key {KeyId}: the key owner is no longer allowed or is disabled. Path={Path} RemoteIp={RemoteIp}",
                    refusedKeyId, Request.Path, Context.Connection.RemoteIpAddress);
            }
            else
            {
                Logger.LogWarning(
                    "Rejected MCP request with an invalid API key. Path={Path} RemoteIp={RemoteIp}",
                    Request.Path, Context.Connection.RemoteIpAddress);
            }
            return Task.FromResult(AuthenticateResult.Fail("Invalid API key."));
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, key.Label),
                new Claim(KeyIdClaimType, key.Id),
                new Claim(OrganizationClaimType, key.OrganizationId)
            ],
            SchemeName);
        if (key.Owner is not null)
            identity.AddClaim(new Claim(OwnerClaimType, key.Owner));
        foreach (var accountId in key.AllowedAccounts ?? [])
            identity.AddClaim(new Claim(McpAccountSelection.ClaimType, accountId));

        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;

        // When MCP OAuth is offered, the challenge points OAuth-capable clients at the protected
        // resource metadata (RFC 9728), which is how they discover the authorization server. Clients
        // configured with a key never see this: they send the key and are not challenged.
        var oauth = Context.RequestServices.GetService<OAuthAvailability>()?.IsAvailable == true;
        Response.Headers.WWWAuthenticate = oauth
            ? $"Bearer realm=\"adjutant\", resource_metadata=\"{McpResource.ResourceMetadataUrl(Request)}\""
            : "Bearer realm=\"adjutant\"";

        await Response.WriteAsJsonAsync(new
        {
            error = Context.RequestServices.GetService<PublicProfile>() is not null ? "OAuth authorization required." : oauth
                ? "Unauthorized. Sign in with OAuth, or provide an MCP API key via 'Authorization: Bearer <key>' " +
                  $"or the '{ApiKeyHeader}' header."
                : "Unauthorized. Provide an MCP API key via 'Authorization: Bearer <key>' " +
                  $"or the '{ApiKeyHeader}' header."
        });
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        await Response.WriteAsJsonAsync(new { error = "The supplied MCP credential is not permitted to use this endpoint." });
    }

    private static string? ExtractKey(HttpRequest request)
    {
        var authorization = request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrEmpty(authorization) &&
            authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var value = authorization[BearerPrefix.Length..].Trim();
            if (value.Length > 0)
                return value;
        }

        var headerKey = request.Headers[ApiKeyHeader].FirstOrDefault();
        return string.IsNullOrWhiteSpace(headerKey) ? null : headerKey.Trim();
    }
}
