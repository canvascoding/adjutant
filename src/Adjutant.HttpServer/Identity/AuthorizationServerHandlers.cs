using Microsoft.AspNetCore;
using Adjutant.HttpServer.Security;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Validation;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Adjutant.HttpServer.Identity;

/// <summary>
/// Before OpenIddict looks up the client, a URL client_id is resolved through its metadata document,
/// so the built-in client, redirect URI and PKCE checks then run against what the document says.
/// </summary>
internal sealed class ResolveClientMetadataDocument(ClientMetadataDocuments documents, PublicProfile? profile = null)
    : IOpenIddictServerHandler<OpenIddictServerEvents.ProcessAuthenticationContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<OpenIddictServerEvents.ProcessAuthenticationContext>()
            .UseScopedHandler<ResolveClientMetadataDocument>()
            .SetOrder(OpenIddictServerHandlers.ValidateClientId.Descriptor.Order - 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public async ValueTask HandleAsync(OpenIddictServerEvents.ProcessAuthenticationContext context)
    {
        if (profile is not null)
        {
            var request = context.Request;
            var canonical = profile.Origin.AbsoluteUri;
            if (context.ClientId != PublicProfile.Client ||
                (context.EndpointType == OpenIddictServerEndpointType.Authorization &&
                    (request.RedirectUri != PublicProfile.Redirect || request.CodeChallengeMethod != "S256" ||
                     request.GetResources().Length != 1)) ||
                (request.RedirectUri is not null && request.RedirectUri != PublicProfile.Redirect) ||
                request.GetResources().Any(r => !McpResource.IsThisResource(r, canonical)))
            {
                context.Reject(Errors.InvalidRequest, "Invalid client, redirect, resource or PKCE.");
                return;
            }
        }
        if (!ClientMetadataDocuments.IsMetadataDocumentClientId(context.ClientId))
            return;

        if (await documents.EnsureRegisteredAsync(context.ClientId!, context.CancellationToken) is { } error)
            context.Reject(
                error: context.EndpointType == OpenIddictServerEndpointType.Authorization ? Errors.InvalidRequest : Errors.InvalidClient,
                description: error);
    }
}

/// <summary>
/// Discovery: says that URL client_ids (metadata documents) are accepted, and where dynamic client
/// registration is, neither of which OpenIddict has built in.
/// </summary>
internal sealed class AttachClientRegistrationMetadata(PublicProfile? profile = null)
    : IOpenIddictServerHandler<OpenIddictServerEvents.HandleConfigurationRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<OpenIddictServerEvents.HandleConfigurationRequestContext>()
            .UseSingletonHandler<AttachClientRegistrationMetadata>()
            .SetOrder(OpenIddictServerHandlers.Discovery.AttachAdditionalMetadata.Descriptor.Order + 1_000)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public ValueTask HandleAsync(OpenIddictServerEvents.HandleConfigurationRequestContext context)
    {
        context.Metadata["client_id_metadata_document_supported"] = true;
        if (profile is not null)
        {
            context.TokenEndpointAuthenticationMethods.Clear();
            context.TokenEndpointAuthenticationMethods.Add("none");
            context.RevocationEndpointAuthenticationMethods.Clear();
            context.RevocationEndpointAuthenticationMethods.Add("none");
        }
        else if (context.Issuer is { } issuer)
            context.Metadata["registration_endpoint"] = new Uri(issuer, DynamicClientRegistration.Path.TrimStart('/')).AbsoluteUri;
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// An access token is only good at the MCP endpoint if it was issued for this server (RFC 8707
/// audience). The canonical URI can come from the request, so it is added here rather than
/// configured once; the slash-less form is accepted too.
/// </summary>
internal sealed class RequireMcpAudience : IOpenIddictValidationHandler<OpenIddictValidationEvents.ValidateTokenContext>
{
    public static OpenIddictValidationHandlerDescriptor Descriptor { get; } =
        OpenIddictValidationHandlerDescriptor.CreateBuilder<OpenIddictValidationEvents.ValidateTokenContext>()
            .UseSingletonHandler<RequireMcpAudience>()
            .SetOrder(OpenIddictValidationHandlers.Protection.ValidateAudiences.Descriptor.Order - 500)
            .SetType(OpenIddictValidationHandlerType.Custom)
            .Build();

    public ValueTask HandleAsync(OpenIddictValidationEvents.ValidateTokenContext context)
    {
        var request = context.Transaction.GetHttpRequest()
            ?? throw new InvalidOperationException("The ASP.NET Core request isn't available.");
        var canonical = McpResource.Canonical(request);
        context.ValidAudiences.Add(canonical);
        context.ValidAudiences.Add(canonical.TrimEnd('/'));
        return ValueTask.CompletedTask;
    }
}
