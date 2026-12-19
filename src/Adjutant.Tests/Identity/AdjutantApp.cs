using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using Adjutant.Core.Configuration;
using Adjutant.HttpServer.BlazorAdmin;
using Adjutant.HttpServer.Identity;
using Adjutant.HttpServer.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;

namespace Adjutant.Tests.Identity;

/// <summary>
/// The real HTTP server, hosted in-process over a throwaway data directory, with client metadata
/// documents served by <see cref="MetadataHost"/> instead of the internet and a test-only
/// <c>/test/signin</c> that signs the browser in to the admin console as an owner (standing in for
/// the Google or Microsoft round trip).
///
/// The data directory is process-wide (<see cref="ConfigurationPaths.ConfigEnvVariable"/>), so tests
/// using this must not run in parallel with each other.
/// </summary>
internal sealed partial class AdjutantApp : WebApplicationFactory<Adjutant.HttpServer.Program>
{
    public const string Origin = "http://localhost";
    public const string Owner = "owner@example.com";
    public const string TestSignInPath = "/test/signin";

    private readonly string? _previousDataDirectory;

    /// <param name="appSettings">The server's appsettings.json; <see cref="DefaultSettings"/> when null.</param>
    /// <param name="freshInstall">
    /// Start with no appsettings.json in the data directory at all, as a first run of a new
    /// container does; <paramref name="appSettings"/> is ignored.
    /// </param>
    public AdjutantApp(object? appSettings = null, bool freshInstall = false, bool production = false)
    {
        _production = production;
        DataDirectory = Path.Combine(Path.GetTempPath(), "adjutant-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DataDirectory);
        if (!freshInstall)
            WriteSettings(appSettings ?? DefaultSettings());

        _previousDataDirectory = Environment.GetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable);
        Environment.SetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable, DataDirectory);
    }

    private readonly bool _production;
    public string DataDirectory { get; }

    public LocalGoogle Google { get; } = new();
    public FakeMetadataHost MetadataHost { get; } = new();

    /// <summary>An owner allow-list and a configured Google provider (never contacted), so OAuth is offered.</summary>
    public static object DefaultSettings(
        string[]? allowedEmails = null, bool enableOAuth = true, object[]? accounts = null, bool requireApiKey = true) => new
    {
        Adjutant = new { Accounts = accounts ?? [], Mcp = new { EnableOAuth = enableOAuth, RequireApiKey = requireApiKey } },
        AdminAuth = new
        {
            AllowedEmails = allowedEmails ?? [Owner],
            Providers = new
            {
                google = new { Authority = "https://accounts.google.com", ClientId = "test-client", ClientSecret = "test-secret" }
            }
        }
    };

    /// <summary>Rewrites appsettings.json and reloads configuration, as an edit in the console would.</summary>
    public void UpdateSettings(object appSettings)
    {
        WriteSettings(appSettings);
        ((IConfigurationRoot)Services.GetRequiredService<IConfiguration>()).Reload();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(_production ? "Production" : "Development");
        builder.ConfigureTestServices(services =>
        {
            if (_production)
                services.Configure<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>("google", Google.Configure);
            services.AddHttpClient(ClientMetadataDocuments.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => MetadataHost);
            services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, TestSignInStartupFilter>();
        });
    }

    /// <summary>An MCP client for the root endpoint that signs in with the given OAuth options.</summary>
    public async Task<McpClient> ConnectAsync(ClientOAuthOptions oauth)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(Origin + "/"), OAuth = oauth },
            CreateClient());
        return await McpClient.CreateAsync(transport);
    }

    /// <summary>A browser with its own cookies that doesn't follow redirects, so each step can be seen.</summary>
    public Browser CreateBrowser() =>
        new(CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true }));

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Environment.SetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable, _previousDataDirectory);
        try
        {
            Directory.Delete(DataDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // SQLite or the log file may still hold a handle for a moment; a stray temp dir is harmless.
        }
    }

    private void WriteSettings(object appSettings) =>
        File.WriteAllText(Path.Combine(DataDirectory, "appsettings.json"), JsonSerializer.Serialize(appSettings));

    /// <summary>
    /// Maps <c>/test/signin?email=...&amp;returnUrl=...</c>, which issues the admin console cookie the
    /// way a successful Google sign-in does and continues to the return URL.
    /// </summary>
    private sealed class TestSignInStartupFilter : Microsoft.AspNetCore.Hosting.IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (http, nextHandler) =>
            {
                if (http.Request.Host.Host == "mail.example.test")
                    http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
                if (http.Request.Host.Host == "private.example.ts.net")
                    http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.2");
                await nextHandler(http);
            });
            if (app.ApplicationServices.GetService<PublicProfile>() is not null)
            {
                next(app);
                return;
            }
            app.Map(TestSignInPath, signIn => signIn.Run(async context =>
            {
                var email = context.Request.Query["email"].ToString();
                var provider = context.Request.Query["provider"].ToString() is { Length: > 0 } p ? p : AdminOidc.GoogleScheme;
                System.Security.Claims.ClaimsPrincipal principal;
                if (provider == AdminSessionPolicy.TokenProvider)
                {
                    var claims = new List<System.Security.Claims.Claim>
                    {
                        new(System.Security.Claims.ClaimTypes.Name, "admin"),
                        new(AdminOidc.ProviderClaimType, AdminSessionPolicy.TokenProvider)
                    };

                    // ?fingerprint=none leaves the binding out, as a session from before it existed;
                    // any other value is used as given; omitted, the current token's is used.
                    var fingerprint = context.Request.Query["fingerprint"].ToString() switch
                    {
                        "" => context.RequestServices.GetRequiredService<Adjutant.Core.Security.IAdminTokenStore>().Fingerprint,
                        "none" => null,
                        var given => given
                    };
                    if (fingerprint is not null)
                        claims.Add(new(AdminSessionPolicy.TokenFingerprintClaimType, fingerprint));

                    principal = new System.Security.Claims.ClaimsPrincipal(
                        new System.Security.Claims.ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
                }
                else
                {
                    principal = AdminSignInProcessor.BuildAdminPrincipal(email, provider, "subject-" + email);
                }
                await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
                context.Response.Redirect(LocalReturnUrl.Sanitize(context.Request.Query["returnUrl"]));
            }));
            next(app);
        };
    }

    internal sealed partial class Browser(HttpClient http)
    {
        public HttpClient Http { get; } = http;

        /// <summary>The last consent page shown, for checking what the person was told.</summary>
        public string ConsentPage { get; private set; } = "";

        /// <summary>
        /// What the owner does after an MCP client opens the authorization URL: signs in to the console
        /// (if needed) as <paramref name="email"/>, then allows or denies on the consent page. Returns the
        /// redirect to the client's redirect URI.
        /// </summary>
        public async Task<Uri> AuthorizeAsync(
            Uri authorizationUri,
            string email,
            string decision = AuthorizationEndpoint.Allow,
            string[]? allowedAccounts = null,
            Action? beforeApproval = null, bool reviewed = false, bool native = false, bool contacts = false, bool editContacts = false, bool deleteContacts = false, bool endSeries = false)
        {
            var response = await Http.GetAsync(authorizationUri);
            var location = RedirectOf(response);
            if (location.AbsolutePath == AdminSignInProcessor.LoginPath)
            {
                var returnUrl = HttpUtility.ParseQueryString(location.Query)["ReturnUrl"]!;
                response = await Http.GetAsync($"{TestSignInPath}?email={Uri.EscapeDataString(email)}&returnUrl={Uri.EscapeDataString(returnUrl)}");
                response = await Http.GetAsync(RedirectOf(response));
                location = RedirectOf(response);
            }

            Assert.AreEqual(AuthorizationEndpoint.ConsentPath, location.AbsolutePath, "expected the consent page");
            var consent = await Http.GetAsync(location);
            var html = await consent.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, consent.StatusCode, html);
            Assert.AreEqual("DENY", consent.Headers.GetValues("X-Frame-Options").Single());
            ConsentPage = WebUtility.HtmlDecode(html);

            var fields = HiddenInput().Matches(html)
                .Select(m => new KeyValuePair<string, string>(WebUtility.HtmlDecode(m.Groups[1].Value), WebUtility.HtmlDecode(m.Groups[2].Value)))
                .Append(new(AuthorizationEndpoint.DecisionField, decision))
                .Append(new(McpAccountSelection.ModeField, allowedAccounts is null ? McpAccountSelection.All : McpAccountSelection.Selected))
                .ToList();
            if (endSeries) fields.Add(new("endSeries", "future-v1"));
            if (contacts) fields.Add(new("contactsRead", deleteContacts ? "delete-v1" : editContacts ? "edit-v1" : "yes"));
            if (reviewed) fields.Add(new("reviewedWrites", native ? "direct-v1" : "yes"));
            if (allowedAccounts is not null)
                fields.AddRange(allowedAccounts.Select(id => new KeyValuePair<string, string>(McpAccountSelection.AccountField, id)));
            beforeApproval?.Invoke();
            response = await Http.PostAsync(AuthorizationEndpoint.Path, new FormUrlEncodedContent(fields));
            return RedirectOf(response);
        }

        public static Uri RedirectOf(HttpResponseMessage response)
        {
            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode,
                $"expected a redirect from {response.RequestMessage?.RequestUri}, got: {response.Content.ReadAsStringAsync().Result}");
            var location = response.Headers.Location!;
            return location.IsAbsoluteUri ? location : new Uri(response.RequestMessage!.RequestUri!, location);
        }

        [GeneratedRegex("""<input type="hidden" name="([^"]*)" value="([^"]*)"\s*/?>""")]
        private static partial Regex HiddenInput();
    }
}

/// <summary>Serves client ID metadata documents for made-up HTTPS URLs, and counts the fetches.</summary>
internal sealed class FakeMetadataHost : HttpMessageHandler
{
    private readonly Dictionary<Uri, string> _documents = [];

    public int Fetches { get; private set; }

    public void Serve(Uri url, string json) => _documents[url] = json;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Fetches++;
        return Task.FromResult(_documents.TryGetValue(request.RequestUri!, out var json)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    // Shared across the app's handler pipelines; nothing to release.
    protected override void Dispose(bool disposing) { }
}
