using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Adjutant.HttpServer.Endpoints;

/// <summary>
/// Checks, when an attachment link is used, that the credential that created it would still be
/// accepted: the API key is not revoked or expired, the OAuth approval is not revoked, and the
/// owner is still on the sign-in allow list and not disabled. Without this, revoking a credential would leave the
/// links it made usable for the rest of their lifetime.
/// </summary>
internal static class AttachmentLinkCredentials
{
    public static async Task<bool> StillValidAsync(
        McpCallerContext caller, IServiceProvider services, CancellationToken cancellationToken)
    {
        // An anonymous caller (a server that does not require a credential) has nothing to revoke.
        if (caller.CredentialId is not { } credentialId)
            return true;

        if (!Security.McpApiKeyHandler.IsOwnerAllowed(caller.UserId,
                services.GetRequiredService<IOptionsMonitor<AdminAuthConfiguration>>().CurrentValue,
                services.GetRequiredService<IAdminUserStore>()))
            return false;

        var key = services.GetRequiredService<IMcpKeyStore>().FindForRevalidation(credentialId);
        if (key is not null)
            return string.Equals(key.Owner, caller.UserId, StringComparison.OrdinalIgnoreCase) &&
                key.OrganizationId == caller.OrganizationId &&
                key.IsUsable((services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());

        // Not an API key, so an OAuth approval (authorization) ID.
        var authorizations = services.GetService<IOpenIddictAuthorizationManager>();
        if (authorizations is null)
            return false;
        var authorization = await authorizations.FindByIdAsync(credentialId, cancellationToken);
        return authorization is not null
            && await authorizations.HasStatusAsync(authorization, Statuses.Valid, cancellationToken);
    }
}
