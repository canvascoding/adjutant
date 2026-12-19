using System.Security.Claims;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Adjutant.HttpServer.Identity;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Adjutant.HttpServer.Security;

/// <param name="users">
/// Read when a caller context is built, so a credential of a user who is no longer an enabled
/// instance administrator loses the legacy shared scope at once.
/// </param>
internal sealed class HttpMcpCallerContextAccessor(
    IHttpContextAccessor http,
    IAdminUserStore users,
    ILogger<HttpMcpCallerContextAccessor> logger, PublicProfile? profile = null) : IMcpCallerContextAccessor
{
    private readonly AsyncLocal<McpCallerContext?> _activeCaller = new();
    private static readonly McpCallerContext Anonymous = new(null, null, []);

    public McpCallerContext Current =>
        _activeCaller.Value ?? GetCaller(http.HttpContext?.User) ?? Anonymous;

    public async ValueTask<CallToolResult> InvokeToolAsync(
        RequestContext<CallToolRequestParams> request,
        McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        bool requireCredential,
        CancellationToken cancellationToken)
    {
        // The transport attaches the validated principal to the message. Keep its scope with the
        // tool invocation even when the SDK dispatches the call outside the HTTP request.
        var caller = GetCaller(request.User) ?? GetCaller(http.HttpContext?.User);
        if (caller is null && requireCredential)
            throw new McpException("An authenticated MCP credential is required.");

        var previous = _activeCaller.Value;
        _activeCaller.Value = caller ?? Anonymous;
        try
        {
            // The credential ID identifies the caller; the user ID is a sign-in email, so it is not logged.
            logger.LogInformation("MCP tool {Tool} called with credential {CredentialId}",
                request.Params?.Name, caller?.CredentialId ?? "anonymous");
            return await next(request, cancellationToken);
        }
        finally
        {
            _activeCaller.Value = previous;
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> as <paramref name="caller"/>, for a request that carries no
    /// credential but acts on behalf of an earlier authenticated one (an attachment link).
    /// </summary>
    public async Task<T> RunAsAsync<T>(McpCallerContext caller, Func<Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(caller);
        // The role may have changed since the link was made; read it again.
        if (caller.UserId is { } owner)
            caller = caller with { IsInstanceAdmin = profile is null && users.IsInstanceAdmin(owner) };
        var previous = _activeCaller.Value;
        _activeCaller.Value = caller;
        try
        {
            return await action();
        }
        finally
        {
            _activeCaller.Value = previous;
        }
    }

    private McpCallerContext? GetCaller(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is not ClaimsIdentity { IsAuthenticated: true } identity)
            return null;

        var allowedAccounts = identity.FindAll(McpAccountSelection.ClaimType).Select(c => c.Value).ToArray();
        if (identity.AuthenticationType == McpApiKeyHandler.SchemeName
            && identity.FindFirst(McpApiKeyHandler.KeyIdClaimType)?.Value is { } keyId)
        {
            var owner = identity.FindFirst(McpApiKeyHandler.OwnerClaimType)?.Value;
            return new McpCallerContext(owner,
                keyId, allowedAccounts,
                identity.FindFirst(McpApiKeyHandler.OrganizationClaimType)?.Value ?? AccountInfo.DefaultOrganizationId,
                IsInstanceAdmin: profile is null && owner is not null && users.IsInstanceAdmin(owner));
        }

        if (identity.FindFirst(Claims.Subject)?.Value is { } subject
            && identity.GetAuthorizationId() is { } authorizationId)
        {
            var owner = subject == AuthorizationEndpoint.AdminTokenSubject ? null : subject;
            return new McpCallerContext(owner, authorizationId, allowedAccounts,
                IsInstanceAdmin: profile is null && owner is not null && users.IsInstanceAdmin(owner))
                { EndSeries = profile?.IsNative(principal) == true && principal.HasClaim(AuthorizationEndpoint.EndSeriesClaim, "yes"),
                    ContactsDelete = profile?.CanDeleteContacts(principal) == true,
                    ContactsWrite = profile?.CanEditContacts(principal) == true,
                    ContactsRead = profile is not null && principal.HasClaim(AuthorizationEndpoint.ContactsClaim, "yes"),
                    ReviewedWrites = profile?.IsReviewed(principal) == true, NativeWrites = profile?.IsNative(principal) == true };
        }

        return null;
    }
}
