using System.Security.Claims;
using System.Text.Json;
using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.HttpServer.BlazorAdmin;
using Adjutant.HttpServer.Security;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Adjutant.HttpServer.Identity;

/// <summary>
/// The OAuth authorization endpoint for MCP clients. OpenIddict has already checked the client,
/// redirect URI and PKCE by the time this runs. It makes sure the server's owner is signed in to the
/// admin console (Google or Microsoft, allow-listed), shows the consent page, and on "Allow" issues a
/// code for a token whose audience is this server's MCP endpoint and nothing else.
/// Adapted from MarimerLLC/scheduler.
/// </summary>
internal static class AuthorizationEndpoint
{
    public const string Path = "/connect/authorize";
    internal const string EndSeriesClaim = "adjutant_end_series";
    internal const string ContactDeleteClaim = "adjutant_contacts_delete";
    internal const string ContactWriteClaim = "adjutant_contacts_write";
    internal const string ContactsClaim = "adjutant_contacts_read";
    public const string ConsentPath = "/connect/consent";
    public const string DecisionField = "decision";
    public const string Allow = "allow";
    public const string AllowedAccountsProperty = "allowedAccounts";
    internal const string AdminTokenSubject = "admin";

    /// <summary>Public tool access the user approved. Absent for legacy sessions.</summary>
    internal const string ProfileClaim = "mcp:public_profile";

    /// <summary>Claim (in tokens) naming the provider that vouched for the owner, as in the console cookie.</summary>
    public const string ProviderClaim = "idp";

    /// <summary>Claim (in tokens) carrying the provider subject bound to the owner's address, for revalidation.</summary>
    public const string AdminSubjectClaim = "admin_sub";

    /// <summary>A sign-in older than this is redone when the client asks for prompt=login or a max_age.</summary>
    private static readonly TimeSpan FreshSignIn = TimeSpan.FromMinutes(1);

    private static readonly HashSet<string> GrantableScopes =
        [Scopes.OpenId, Scopes.Email, Scopes.Profile, Scopes.OfflineAccess, McpResource.Scope];

    public static void MapAuthorizationEndpoint(this WebApplication app) =>
        // Antiforgery is checked by hand below: only the consent form's POST carries a token, while a
        // client's own authorization request (GET, or a form POST per OpenID Connect) never does.
        app.MapMethods(Path, [HttpMethods.Get, HttpMethods.Post], AuthorizeAsync).DisableAntiforgery();

    /// <summary>
    /// Whether a console session may approve an MCP client. A break-glass admin-token session has no
    /// verified identity behind it, so outside Development it can't hand out tokens.
    /// </summary>
    public static bool CanApprove(ClaimsPrincipal? user, bool development) =>
        user?.Identity?.IsAuthenticated == true &&
        (development || user.FindFirst(AdminOidc.ProviderClaimType)?.Value != AdminSessionPolicy.TokenProvider);

    private static async Task<IResult> AuthorizeAsync(
        HttpContext http,
        IAntiforgery antiforgery,
        IOptionsMonitor<AdminAuthConfiguration> adminAuth,
        IAdminUserStore adminUsers,
        IAdminTokenStore adminTokens,
        IHostEnvironment environment,
        IAccountRegistry accounts,
        IOpenIddictApplicationManager applications,
        IOpenIddictAuthorizationManager authorizations)
    {
        var request = http.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenID Connect request can't be retrieved.");

        // RFC 8707: this server issues tokens for its own MCP endpoint only.
        var resource = McpResource.Canonical(http.Request);
        if (request.GetResources().Any(r => !McpResource.IsThisResource(r, resource)))
            return Reject(Errors.InvalidTarget, $"This server only issues tokens for {resource}.");

        var isConsentPost = HttpMethods.IsPost(http.Request.Method) && http.Request.HasFormContentType
            && http.Request.Form.ContainsKey(DecisionField);

        // The console cookie is only trusted while the session still passes the console's own rules
        // (allow-list, bound subject, token login still enabled).
        var signedIn = await http.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        var user = signedIn.Succeeded ? signedIn.Principal : null;
        var valid = AdminSessionPolicy.Evaluate(user, adminAuth.CurrentValue, adminUsers, adminTokens) == AdminSessionPolicy.Reason.None;
        if (!valid || (!isConsentPost && NeedsFreshSignIn(request, signedIn.Properties)))
        {
            if (request.HasPromptValue(PromptValues.None))
                return Reject(Errors.LoginRequired, "You aren't signed in to this Adjutant server.");
            return Results.Challenge(
                new AuthenticationProperties { RedirectUri = http.Request.PathBase + http.Request.Path + RequestParameters(http.Request) },
                [CookieAuthenticationDefaults.AuthenticationScheme]);
        }

        if (!isConsentPost)
        {
            if (request.HasPromptValue(PromptValues.None))
                return Reject(Errors.ConsentRequired, "Connecting an app needs your approval on the consent page.");
            // The consent page also explains when this session can't approve (an admin-token login).
            return Results.Redirect(http.Request.PathBase + ConsentPath + RequestParameters(http.Request));
        }

        if (!await antiforgery.IsRequestValidAsync(http))
            return Results.BadRequest("The consent form expired. Start connecting the app again.");
        if (http.Request.Form[DecisionField] != Allow)
            return Reject(Errors.AccessDenied, "You didn't allow the app to connect.");
        // Over Funnel even Development doesn't let a token session approve: the token is tailnet-only.
        if (user is null || !CanApprove(user, environment.IsDevelopment() && !FunnelRequest.IsFunnel(http)))
            return Reject(Errors.AccessDenied, "Connecting an app needs a Google or Microsoft sign-in, not the admin token.");

        var owner = AdminSessionPolicy.GetOwner(user);
        var profile = http.RequestServices.GetService<PublicProfile>();
        var hardened = profile is not null;
        if (hardened && (owner is null || http.Request.Form[McpAccountSelection.ModeField] != McpAccountSelection.Selected))
            return Reject(Errors.InvalidRequest, "Explicit account selection required.");
        string[] allowedAccounts;
        try
        {
            allowedAccounts = await McpAccountSelection.ResolveAsync(accounts, owner, !hardened && adminUsers.IsInstanceAdmin(owner),
                http.Request.Form[McpAccountSelection.ModeField].ToString(),
                http.Request.Form[McpAccountSelection.AccountField]);
        }
        catch (ArgumentException ex)
        {
            return Reject(Errors.InvalidRequest, ex.Message);
        }

        var provider = user.FindFirstValue(AdminOidc.ProviderClaimType) ?? AdminSessionPolicy.TokenProvider;
        var subject = owner ?? AdminTokenSubject;

        var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType, Claims.Name, Claims.Role);
        if (profile is not null)
            identity.SetClaim(ProfileClaim, http.Request.Form["reviewedWrites"].ToString() switch
            {
                "direct-v1" when profile.NativeWrites => PublicProfile.NativeGrant,
                "yes" when profile.ReviewedWrites => PublicProfile.ReviewedGrant,
                _ => profile.ReadGrant
            });
        if (profile?.NativeWrites == true && identity.HasClaim(ProfileClaim, PublicProfile.NativeGrant) &&
            http.Request.Form["endSeries"] == "future-v1")
            identity.SetClaim(EndSeriesClaim, "yes");
        var contactMode = http.Request.Form["contactsRead"].ToString();
        if (profile?.NativeWrites == true && contactMode == "delete-v1")
            identity.SetClaim(ContactDeleteClaim, "yes");
        if (profile?.NativeWrites == true && contactMode is "edit-v1" or "delete-v1")
            identity.SetClaim(ContactWriteClaim, "yes");
        if (profile is not null && contactMode is "yes" or "edit-v1" or "delete-v1")
            identity.SetClaim(ContactsClaim, "yes");
        identity.SetClaim(Claims.Subject, subject)
            .SetClaim(Claims.Name, user.FindFirstValue(ClaimTypes.Name) ?? subject)
            .SetClaim(ProviderClaim, provider);
        if (owner is not null)
            identity.SetClaim(Claims.Email, owner);
        if (user.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } adminSubject)
            identity.SetClaim(AdminSubjectClaim, adminSubject);
        foreach (var accountId in allowedAccounts)
            identity.AddClaim(new Claim(McpAccountSelection.ClaimType, accountId));

        // offline_access is always granted so the connection survives the one-hour access token; MCP
        // clients don't all ask for it, and the authorization server may issue a refresh token at its
        // discretion.
        identity.SetScopes(request.GetScopes().Where(GrantableScopes.Contains).Append(McpResource.Scope).Append(Scopes.OfflineAccess).Distinct());
        identity.SetResources(resource);
        identity.SetDestinations(static claim => claim.Type is Claims.Email or Claims.Name
            ? [Destinations.AccessToken, Destinations.IdentityToken]
            : [Destinations.AccessToken]);

        var principal = new ClaimsPrincipal(identity);
        if (allowedAccounts.Length > 0)
        {
            // Use a separate grant for each consent, even when the same client connects twice.
            // OpenIddict carries the account claims through the code and refresh token.
            var ct = http.RequestAborted;
            var application = await applications.FindByClientIdAsync(request.ClientId!, ct)
                ?? throw new InvalidOperationException("The approved OAuth client no longer exists.");
            var authorization = new OpenIddictAuthorizationDescriptor
            {
                ApplicationId = await applications.GetIdAsync(application, ct),
                CreationDate = DateTimeOffset.UtcNow,
                Principal = principal,
                Status = Statuses.Valid,
                Subject = subject,
                Type = AuthorizationTypes.AdHoc
            };
            authorization.Scopes.UnionWith(principal.GetScopes());
            authorization.Properties[AllowedAccountsProperty] = JsonSerializer.SerializeToElement(allowedAccounts);
            identity.SetAuthorizationId(await authorizations.GetIdAsync(await authorizations.CreateAsync(authorization, ct), ct));
        }

        return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    private static bool NeedsFreshSignIn(OpenIddictRequest request, AuthenticationProperties? properties)
    {
        long? maxAge = request.HasPromptValue(PromptValues.Login) ? 0 : request.MaxAge;
        if (maxAge is null)
            return false;
        var limit = TimeSpan.FromSeconds(maxAge.Value) > FreshSignIn ? TimeSpan.FromSeconds(maxAge.Value) : FreshSignIn;
        return properties?.IssuedUtc is not { } issued || DateTimeOffset.UtcNow - issued > limit;
    }

    /// <summary>The authorization request's parameters as a query string, without the consent form's own fields.</summary>
    private static QueryString RequestParameters(HttpRequest request)
    {
        IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> source =
            request.HasFormContentType ? request.Form : request.Query;
        return QueryString.Create(source.Where(p => IsOAuthParameter(p.Key)));
    }

    internal static bool IsOAuthParameter(string name) =>
        !string.Equals(name, "contactsRead", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(name, "reviewedWrites", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(name, DecisionField, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(name, McpAccountSelection.ModeField, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(name, McpAccountSelection.AccountField, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(name, "__RequestVerificationToken", StringComparison.OrdinalIgnoreCase);

    private static IResult Reject(string error, string description) =>
        Results.Forbid(
            new AuthenticationProperties(new Dictionary<string, string?>
            {
                [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
                [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
            }),
            [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
}
