using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Web;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Adjutant.Tests.Identity;

/// <summary>Test-only backchannel. Exercise the real nonce, correlation cookie and signed ID token checks.</summary>
internal sealed class LocalGoogle : HttpMessageHandler
{
    private const string Issuer = "https://accounts.google.com";
    private readonly SymmetricSecurityKey _key = new(RandomNumberGenerator.GetBytes(64));
    private string? _nonce;
    public string Email { get; set; } = AdjutantApp.Owner;
    public bool? Verified { get; set; } = true;

    public void Configure(OpenIdConnectOptions options)
    {
        options.Configuration = new OpenIdConnectConfiguration
        {
            Issuer = Issuer,
            AuthorizationEndpoint = Issuer + "/authorize",
            TokenEndpoint = Issuer + "/token",
            SigningKeys = { _key }
        };
        options.Backchannel = new HttpClient(this);
    }

    public async Task<Uri> Login(HttpClient http)
    {
        var challenge = await http.GetAsync("/admin/auth/login/google?returnUrl=/connect/consent");
        var url = AdjutantApp.Browser.RedirectOf(challenge);
        Assert.AreEqual(Issuer, url.GetLeftPart(UriPartial.Authority));
        var request = HttpUtility.ParseQueryString(url.Query);
        Assert.AreEqual("https://mail.example.test/admin/auth/signin/google", request["redirect_uri"]);
        Assert.AreEqual("S256", request["code_challenge_method"]);
        _nonce = request["nonce"];
        var callback = await http.PostAsync(request["redirect_uri"], new FormUrlEncodedContent(new Dictionary<string, string>
            { ["state"] = request["state"]!, ["code"] = "synthetic" }));
        return AdjutantApp.Browser.RedirectOf(callback);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.AreEqual(Issuer + "/token", request.RequestUri!.AbsoluteUri);
        var claims = new Dictionary<string, object> { ["email"] = Email, ["sub"] = "local-subject", ["nonce"] = _nonce! };
        if (Verified is bool value) claims["email_verified"] = value;
        var id = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer, Audience = "test", Claims = claims,
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256)
        });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { id_token = id, access_token = "synthetic", token_type = "Bearer" })
        });
    }
}
