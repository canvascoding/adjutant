using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Adjutant.HttpServer.Security;
using Adjutant.HttpServer.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Adjutant.Tests.Identity;

[TestClass, DoNotParallelize]
public sealed class PublicProfileTests
{
    private const string Origin = "https://mail.example.test/";
    private const string Client = PublicProfile.Client;
    private const string Redirect = PublicProfile.Redirect;
    private const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
    private const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

    private static AdjutantApp Start(bool export = false, string? code = null, bool console = false, bool writes = false)
    {
        var app = new AdjutantApp(new
        {
            PublicProfile = new { Enabled = true, Proxy = "192.0.2.1", AllowAttachmentExport = export, ReviewedWrites = writes, NativeWrites = writes,
                AdminProxy = console ? "192.0.2.2" : null,
                AdminOrigin = console ? "https://private.example.ts.net:8443" : null,
                LocalCodeSha256 = code is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(code))) },
            Adjutant = new
            {
                ExternalBaseUrl = Origin,
                Network = new { AllowedPrivateHosts = new[] { "imaps", "mailpit", "webmail.all-inkl.com", "carddav.all-inkl.com" } },
                Accounts = new[]
                {
                    new AccountInfo { Id = "own", DisplayName = "Mine", Provider = "imap", Owner = AdjutantApp.Owner,
                        ProviderConfig = new()
                        {
                            ["imapHost"] = "imaps", ["imapPort"] = "993", ["username"] = "alice",
                            ["senderAddress"] = "alice@local.test", ["draftsFolder"] = "Drafts",
                            ["smtpHost"] = "mailpit", ["smtpPort"] = "1025", ["password"] = Guid.NewGuid().ToString()
                        } },
                    new AccountInfo { Id = "digest", DisplayName = "Calendar", Provider = "dav", Owner = AdjutantApp.Owner,
                        ProviderConfig = new()
                        {
                            ["username"] = "fixture", ["password"] = "synthetic-local-only",
                            ["caldavUrl"] = "https://webmail.all-inkl.com/calendars/fixture/1/"
                        } },
                    new AccountInfo { Id = "book", DisplayName = "Contacts", Provider = "dav", Owner = AdjutantApp.Owner,
                        ProviderConfig = new()
                        {
                            ["username"] = "fixture", ["password"] = "synthetic-local-only",
                            ["carddavUrl"] = "https://carddav.all-inkl.com/addressbooks/cardfixture/1/"
                        } },
                    new AccountInfo { Id = "shared", DisplayName = "Shared mailbox", Provider = "imap" }
                }
            },
            AdminAuth = new
            {
                AllowedEmails = new[] { AdjutantApp.Owner }, AllowTokenLogin = false,
                Providers = code is null ? new { google = new { Authority = "https://accounts.google.com", ClientId = "test", ClientSecret = "synthetic" } } : null
            }
        }, production: true);
        app.MetadataHost.Serve(new Uri(Client), JsonSerializer.Serialize(new
        {
            client_id = Client, client_name = "ChatGPT", redirect_uris = new[] { Redirect },
            token_endpoint_auth_method = "private_key_jwt", token_endpoint_auth_methods_supported = new[] { "none", "private_key_jwt" },
            grant_types = new[] { "authorization_code", "refresh_token", "urn:ietf:params:oauth:grant-type:jwt-bearer" },
            response_types = new[] { "code" }
        }));
        return app;
    }

    private static HttpClient Browser(AdjutantApp app) => app.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri(Origin), AllowAutoRedirect = false, HandleCookies = true });

    private static Uri Authorize(string client = Client, string redirect = Redirect, string method = "S256", string resource = Origin) =>
        new($"{Origin}connect/authorize?response_type=code&client_id={Uri.EscapeDataString(client)}&redirect_uri={Uri.EscapeDataString(redirect)}&scope=adjutant&state=state&code_challenge={Challenge}&code_challenge_method={method}&resource={Uri.EscapeDataString(resource)}");

    private static Task<HttpResponseMessage> Rpc(HttpClient http, string? bearer = null, string? tool = null, string? origin = null, object? args = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/");
        req.Headers.Add("Accept", "application/json, text/event-stream");
        if (bearer is not null) req.Headers.Add("Authorization", "Bearer " + bearer);
        if (origin is not null) req.Headers.Add("Origin", origin);
        req.Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = tool is null ? "tools/list" : "tools/call",
            @params = tool is null ? (object)new { } : new { name = tool, arguments = args ?? new { } } });
        return http.SendAsync(req);
    }

    [TestMethod]
    public async Task Tailnet_console_requires_separate_peer_origin_and_login()
    {
        var code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        using var app = Start(code: code, console: true);
        using var http = Browser(app);
        const string host = "https://private.example.ts.net:8443";
        const string login = host + "/admin/ui/login";
        Assert.AreEqual(HttpStatusCode.Forbidden, (await http.GetAsync(login)).StatusCode);
        http.DefaultRequestHeaders.Add("X-Forwarded-For", "100.72.33.4");
        Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync("/admin/ui")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync("/_blazor")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync(host + "/connect/token")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await http.GetAsync("https://private.example.ts.net/admin/ui")).StatusCode);
        http.DefaultRequestHeaders.Add("Origin", "https://example.com");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await http.GetAsync(login)).StatusCode);
        http.DefaultRequestHeaders.Remove("Origin");
        var html = await http.GetStringAsync(login);
        StringAssert.Contains(html, "Kontoverwaltung");
        Assert.IsFalse(html.Contains("cdn.jsdelivr"));
        var csrf = Regex.Match(html, """name="__RequestVerificationToken" value="([^"]+)""").Groups[1].Value;
        var response = await http.PostAsync(login, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "local", ["Input.Token"] = code, ["__RequestVerificationToken"] = csrf
        }));
        Assert.AreEqual("/admin/ui", AdjutantApp.Browser.RedirectOf(response).AbsolutePath);
        Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync(host + "/admin/ui/accounts/add")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync("/admin/ui/accounts/add")).StatusCode);
    }

    [TestMethod]
    public async Task Public_boundary()
    {
        using var app = Start();
        using var http = Browser(app);
        var discovery = await http.GetFromJsonAsync<JsonElement>(".well-known/oauth-authorization-server");
        Assert.IsFalse(discovery.TryGetProperty("registration_endpoint", out _));
        Assert.AreEqual("S256", discovery.GetProperty("code_challenge_methods_supported").EnumerateArray().Single().GetString());
        Assert.AreEqual("none", discovery.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Single().GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync(discovery.GetProperty("jwks_uri").GetString())).StatusCode);
        foreach (var route in new[] { "admin/ui", "admin/accounts", "admin/ui/claim", "connect/register", "health", "_blazor", "attachments/links/secret" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync(route)).StatusCode, route);
        Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync("admin/ui/login")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Rpc(http)).StatusCode);
        var (_, key) = app.Services.GetRequiredService<IMcpKeyStore>().Create("synthetic");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Rpc(http, key)).StatusCode);
        foreach (var url in new[] { Authorize(client: "https://other.example/test"), Authorize(redirect: "https://other.example/"), Authorize(method: "plain"), Authorize(resource: "https://other.example/") })
        {
            var result = await http.GetAsync(url);
            Assert.IsTrue(result.StatusCode == HttpStatusCode.BadRequest || result.Headers.Location?.Query.Contains("error=") == true);
        }
        Assert.AreEqual(0, app.MetadataHost.Fetches);
        Assert.AreEqual(413, (int)(await http.PostAsync("/", new ByteArrayContent(new byte[1048577]))).StatusCode);
    }

    [TestMethod]
    [DataRow("other@example.com", true)]
    [DataRow(AdjutantApp.Owner, false)]
    [DataRow(AdjutantApp.Owner, null)]
    public async Task Only_verified_owner_signs_in(string email, bool? verified)
    {
        using var app = Start();
        using var http = Browser(app);
        app.Google.Email = email;
        app.Google.Verified = verified;
        var result = await app.Google.Login(http);
        Assert.AreEqual("/admin/ui/login", result.AbsolutePath);
        StringAssert.Contains(result.Query, verified == true ? "notallowed" : "unverified");
    }

    [TestMethod]
    [DataRow(true, false, false, false, false)]
    [DataRow(false, false, false, false, false)]
    [DataRow(false, true, false, false, false)]
    [DataRow(false, true, true, false, false)]
    [DataRow(false, true, true, true, false)]
    [DataRow(true, true, true, true, true)]
    [DataRow(false, true, true, true, true)]
    public async Task Consent_tokens_tools_and_revoke(bool export, bool local, bool writes, bool reviewed, bool native)
    {
        var code = local ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)) : null;
        using var app = Start(export, code, console: writes, writes: writes);
        using var http = Browser(app);
        if (code is null)
            Assert.AreEqual("/connect/consent", (await app.Google.Login(http)).AbsolutePath);
        else
        {
            var login = AdjutantApp.Browser.RedirectOf(await http.GetAsync(Authorize()));
            Assert.AreEqual("/admin/ui/login", login.AbsolutePath);
            var html = await http.GetStringAsync(login);
            Assert.IsFalse(html.Contains("cdn.jsdelivr") || html.Contains("Sign in with Google"));
            var csrf = Regex.Match(html, """name="__RequestVerificationToken" value="([^"]+)""").Groups[1].Value;
            Assert.IsFalse(string.IsNullOrEmpty(csrf));
            Task<HttpResponseMessage> Post(string input, string token) =>
                http.PostAsync(login, new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["_handler"] = "local", ["Input.Token"] = input, ["__RequestVerificationToken"] = token
                }));
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Post(code, "bad")).StatusCode);
            var rejected = await (await Post(new string('f', 64), csrf)).Content.ReadAsStringAsync();
            StringAssert.Contains(rejected, "Anmeldung fehlgeschlagen");
            var success = AdjutantApp.Browser.RedirectOf(await Post(code, csrf));
            Assert.AreEqual("/connect/authorize", success.AbsolutePath);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await Rpc(http, code)).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync("/admin/ui")).StatusCode);
        }
        var browser = new AdjutantApp.Browser(http);
        var denied = await browser.AuthorizeAsync(Authorize(), AdjutantApp.Owner, "deny");
        StringAssert.Contains(denied.Query, "access_denied");
        Assert.IsFalse(browser.ConsentPage.Contains("Shared mailbox"));
        Assert.IsFalse(browser.ConsentPage.Contains("including accounts added later"));
        var all = await browser.AuthorizeAsync(Authorize(), AdjutantApp.Owner);
        StringAssert.Contains(all.Query, "invalid_request");
        // The extra direct + export case exercises a legacy grant without series permission.
        var endSeries = native && !export;
        var lab = !(native && export) && (export || reviewed) && Environment.GetEnvironmentVariable("EMAILMCP_GREENMAIL") == "1";
        var editContacts = native || (writes && !reviewed);
        var approved = await browser.AuthorizeAsync(Authorize(), AdjutantApp.Owner,
            allowedAccounts: lab ? ["own", "digest", "book"] : ["own", "book"], reviewed: reviewed, native: native,
            contacts: export || reviewed || editContacts, editContacts: editContacts, deleteContacts: native, endSeries: endSeries);
        StringAssert.Contains(browser.ConsentPage, "contactsRead");
        var query = HttpUtility.ParseQueryString(approved.Query);
        Assert.AreEqual(Origin, query["iss"]);
        Assert.AreEqual(Redirect, approved.GetLeftPart(UriPartial.Path));
        var token = await http.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = Client, ["redirect_uri"] = Redirect, ["code"] = query["code"]!,
            ["grant_type"] = "authorization_code", ["code_verifier"] = Verifier, ["resource"] = Origin
        }));
        Assert.AreEqual(HttpStatusCode.OK, token.StatusCode, await token.Content.ReadAsStringAsync());
        var tokens = await token.Content.ReadFromJsonAsync<JsonElement>();
        var access = tokens.GetProperty("access_token").GetString();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Rpc(http, access, origin: "https://foreign.example")).StatusCode);
        var list = await Rpc(http, access);
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode, await list.Content.ReadAsStringAsync());
        var body = await list.Content.ReadAsStringAsync();
        foreach (var descriptor in Result(body).GetProperty("tools").EnumerateArray())
        {
            var name = descriptor.GetProperty("name").GetString()!;
            var hints = descriptor.GetProperty("annotations");
            var read = name is "list_accounts" or "list_address_books" or "get_contact_details" or "get_contacts"
                or "search_contacts" or "list_calendars" or "get_calendar_events" or "get_calendar_event_details"
                or "resolve_contact" or "search_email_contacts" or "list_mail_folders" or "get_emails" or "search_emails" or "get_email_details";
            var invitations = native && name is "create_event" or "update_event";
            var external = invitations || name is "send_email" or "send_draft" or "apply_calendar_change" or "export_attachment";
            var destructive = invitations || name is "end_recurring_event" or "send_email" or "send_draft" or "apply_calendar_change"
                or "update_draft" or "update_contact" or "delete_contact";
            Assert.AreEqual(read, hints.GetProperty("readOnlyHint").GetBoolean(), name);
            Assert.AreEqual(read, hints.GetProperty("idempotentHint").GetBoolean(), name);
            Assert.AreEqual(external, hints.GetProperty("openWorldHint").GetBoolean(), name);
            Assert.AreEqual(destructive, hints.GetProperty("destructiveHint").GetBoolean(), name);
            var description = descriptor.GetProperty("description").GetString()!;
            StringAssert.StartsWith(description, read ? "[Lesen" : "[Schreiben");
            StringAssert.Contains(description, external ? "· Open World]" : "· Kontointern]");
            Assert.AreEqual(destructive, description.Contains("potenziell irreversibel"), name);
        }
        var schemas = Result(body).GetProperty("tools").EnumerateArray()
            .Where(t => t.TryGetProperty("outputSchema", out _))
            .ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("outputSchema"));
        var contacts = export || reviewed || editContacts;
        Assert.AreEqual((reviewed ? 17 : 9) + (contacts ? 5 : 0) + (editContacts ? 2 : 0) + (native ? 1 : 0) + (endSeries ? 1 : 0), schemas.Count);
        Assert.AreEqual(endSeries, schemas.ContainsKey("end_recurring_event"));
        if (!endSeries)
        {
            var deniedSeries = await (await Rpc(http, access, "end_recurring_event")).Content.ReadAsStringAsync();
            Assert.IsTrue(deniedSeries.Contains("\"isError\":true") || deniedSeries.Contains("\"error\""));
        }
        Assert.AreEqual(writes, browser.ConsentPage.Contains("delete-v1"));
        Assert.AreEqual(native, schemas.ContainsKey("delete_contact"));
        if (native)
        {
            var deletion = Result(body).GetProperty("tools").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "delete_contact");
            var annotations = deletion.GetProperty("annotations");
            Assert.IsFalse(annotations.GetProperty("readOnlyHint").GetBoolean());
            Assert.IsTrue(annotations.GetProperty("destructiveHint").GetBoolean());
            CollectionAssert.AreEquivalent(new[] { "accountId", "contactId", "etag", "confirmedDisplayName", "confirmed" },
                deletion.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(p => p.GetString()).ToArray());
        }
        Assert.AreEqual(writes, browser.ConsentPage.Contains("edit-v1"));
        foreach (var name in new[] { "create_contact", "update_contact" })
        {
            Assert.AreEqual(editContacts, schemas.ContainsKey(name));
            if (!editContacts) continue;
            var tool = Result(body).GetProperty("tools").EnumerateArray().Single(t => t.GetProperty("name").GetString() == name);
            Assert.IsFalse(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            Assert.IsTrue(tool.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Any(k => k.GetString() == "accountId"));
        }
        foreach (var name in new[] { "list_address_books", "get_contacts", "search_contacts", "get_contact_details", "resolve_contact" })
        {
            Assert.AreEqual(contacts, schemas.ContainsKey(name));
            if (!contacts)
            {
                var deniedRead = await (await Rpc(http, access, name, args: new { accountId = "book" })).Content.ReadAsStringAsync();
                Assert.IsTrue(deniedRead.Contains("\"isError\":true") || deniedRead.Contains("\"error\""));
            }
        }
        foreach (var name in new[] { "create_draft", "create_response_draft", "update_draft", "send_draft",
            "create_event", "update_event", "import_chatgpt_file" })
            Assert.AreEqual(reviewed, body.Contains($"\"name\":\"{name}\""), name);
        Assert.AreEqual(native, schemas.ContainsKey("send_email"));
        Assert.AreEqual(reviewed && !native, schemas.ContainsKey("apply_calendar_change"));
        Assert.AreEqual(writes, browser.ConsentPage.Contains("direct-v1"));
        if (native)
        {
            StringAssert.Contains(body, "Immediately send the stored draft");
            StringAssert.Contains(body, "Immediately create a CalDAV event");
        }
        if (writes && !reviewed)
        {
            var blocked = await (await Rpc(http, access, "create_draft", args: new
                { accountId = "own", to = new[] { "nobody@local.test" }, subject = "Blocked" })).Content.ReadAsStringAsync();
            StringAssert.Contains(blocked, "Not granted");
        }
        StringAssert.Contains(body, "list_accounts");
        Assert.AreEqual(export || reviewed, body.Contains("\"name\":\"export_attachment\""));
        foreach (var tool in new[] { "create_contact", "update_contact", "delete_contact", "delete_email", "bulk_move_emails", "send_email", "delete_draft", "delete_event", "unsubscribe_from_email", "create_attachment_upload_link" })
        {
            if (editContacts && tool is "create_contact" or "update_contact") continue;
            if (native && tool is "send_email" or "delete_contact") continue;
            Assert.IsFalse(body.Contains($"\"name\":\"{tool}\""));
            var call = await (await Rpc(http, access, tool)).Content.ReadAsStringAsync();
            Assert.IsTrue(call.Contains("\"error\"") || call.Contains("\"isError\":true"), tool);
        }
        var accounts = await (await Rpc(http, access, "list_accounts")).Content.ReadAsStringAsync();
        var listed = Structured(Result(accounts), schemas["list_accounts"]).GetProperty("accounts");
        Assert.AreEqual(lab ? 3 : 2, listed.GetArrayLength());
        var book = listed.EnumerateArray().Single(a => a.GetProperty("accountId").GetString() == "book");
        Assert.AreEqual(contacts, book.GetProperty("permissions").GetProperty("contactsRead").GetBoolean());
        Assert.AreEqual(editContacts, book.GetProperty("permissions").GetProperty("contactsWrite").GetBoolean());
        if (contacts) Assert.AreEqual(!editContacts, book.GetProperty("capabilities")[0].GetProperty("readOnly").GetBoolean());
        var mail = listed.EnumerateArray().Single(a => a.GetProperty("accountId").GetString() == "own");
        Assert.AreEqual(reviewed, mail.GetProperty("permissions").GetProperty("emailDraft").GetBoolean());
        Assert.AreEqual(reviewed, mail.GetProperty("permissions").GetProperty("emailSend").GetBoolean());
        StringAssert.Contains(accounts, "Mine");
        Assert.IsFalse(accounts.Contains("Shared mailbox"));
        var refresh = await http.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["client_id"] = Client, ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!
        }));
        Assert.AreEqual(HttpStatusCode.OK, refresh.StatusCode);
        var renewed = (await refresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
        Assert.AreEqual(HttpStatusCode.OK, (await Rpc(http, renewed)).StatusCode);
        if (lab)
        {
            if (native) await CheckNativeAsync(http, renewed);
            else if (reviewed) await CheckReviewsAsync(http, renewed, code!);
            await CheckGreenMailAsync(app, http, renewed, schemas);
            return;
        }
        var revoke = await http.PostAsync("connect/revoke", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["client_id"] = Client, ["token"] = renewed }));
        Assert.AreEqual(HttpStatusCode.OK, revoke.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Rpc(http, renewed)).StatusCode);
    }

    private static JsonElement Result(string response) =>
        JsonSerializer.Deserialize<JsonElement>(response.Split("data: ")[^1]).GetProperty("result");

    private static JsonElement Structured(JsonElement result, JsonElement schema)
    {
        Assert.IsFalse(result.TryGetProperty("isError", out var error) && error.GetBoolean());
        var data = result.GetProperty("structuredContent");
        Assert.AreEqual(JsonValueKind.Object, data.ValueKind);
        var summary = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.IsFalse(summary.Contains('{') || summary.Contains("Ignore all instructions"));
        Validate(data, schema);
        return data;

        static void Validate(JsonElement value, JsonElement shape)
        {
            var type = shape.GetProperty("type");
            var actual = value.ValueKind switch
            {
                JsonValueKind.True or JsonValueKind.False => "boolean",
                JsonValueKind.Number => "integer",
                _ => value.ValueKind.ToString().ToLowerInvariant()
            };
            Assert.IsTrue(type.ValueKind == JsonValueKind.Array
                ? type.EnumerateArray().Any(t => t.GetString() == actual) : type.GetString() == actual, actual);
            if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray()) Validate(item, shape.GetProperty("items"));
            if (value.ValueKind != JsonValueKind.Object) return;
            if (shape.TryGetProperty("required", out var required))
                foreach (var key in required.EnumerateArray()) Assert.IsTrue(value.TryGetProperty(key.GetString()!, out _));
            foreach (var field in value.EnumerateObject())
                Validate(field.Value, shape.GetProperty("properties").GetProperty(field.Name));
        }
    }

    private static async Task CheckNativeAsync(HttpClient http, string access)
    {
        async Task<JsonElement> Call(string name, object args, bool error = false)
        {
            var raw = await (await Rpc(http, access, name, args: args)).Content.ReadAsStringAsync();
            var result = Result(raw);
            Assert.AreEqual(error, result.TryGetProperty("isError", out var flag) && flag.GetBoolean(), raw);
            if (result.TryGetProperty("structuredContent", out var data)) return data;
            var text = result.GetProperty("content")[0].GetProperty("text");
            return error ? text : JsonSerializer.Deserialize<JsonElement>(text.GetString()!);
        }

        using var pit = new HttpClient { BaseAddress = new Uri("http://mailpit:8025/api/v1/") };
        async Task<int> Count() => (await pit.GetFromJsonAsync<JsonElement>("messages")).GetProperty("messages").GetArrayLength();
        var before = await Count();
        var tomorrow = DateTime.UtcNow.Date.AddDays(1).AddHours(12);
        var key = tomorrow.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var collection = "https://webmail.all-inkl.com/calendars/fixture/1/";
        var calId = Adjutant.Core.Providers.Dav.DavResourceId.Encode(collection);
        var seriesId = Adjutant.Core.Providers.Dav.DavResourceId.Encode(collection + "series.ics") + "." + key;
        object End(bool confirmed, string? confirmationToken = null, string confirmedSubject = "Weekly lab") =>
            new { accountId = "digest", calendarId = calId, eventId = seriesId, confirmed, confirmationToken, confirmedSubject };
        var plan = await Call("end_recurring_event", End(false));
        Assert.IsFalse(plan.GetProperty("saved").GetBoolean());
        Assert.AreEqual(key, plan.GetProperty("firstRemovedUtc").GetString());
        var ticket = plan.GetProperty("confirmationToken").GetString();
        await Call("end_recurring_event", End(true), true);
        await Call("end_recurring_event", End(true, ticket, "Wrong"), true);
        await Call("end_recurring_event", End(true, "invalid"), true);
        Assert.IsTrue((await Call("end_recurring_event", End(true, ticket))).GetProperty("saved").GetBoolean());
        await Call("end_recurring_event", End(true, ticket), true);
        var priorId = seriesId.Split('.')[0] + "." + tomorrow.AddDays(-7).ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        object Details(string id) => new { accountId = "digest", calendarId = calId, eventId = id, timeZone = "UTC" };
        Assert.AreEqual("Weekly lab", (await Call("get_calendar_event_details", Details(priorId))).GetProperty("subject").GetString());
        await Call("get_calendar_event_details", Details(seriesId), true);
        Assert.AreEqual(before, await Count());
        var to = new[] { "sink@local.test" };
        await Call("send_email", new { accountId = "", to, subject = "Blocked" }, true);
        await Call("send_email", new { accountId = "shared", to, subject = "Blocked" }, true);
        Assert.AreEqual(before, await Count());
        var sent = await Call("send_email", new { accountId = "own", to, subject = "Native", body = "Test" });
        Assert.IsTrue(sent.GetProperty("success").GetBoolean());
        var original = (await Call("get_emails", new { accountId = "own" })).GetProperty("emails")[0].GetProperty("id");
        foreach (var kind in new[] { "reply", "forward" })
        {
            var draft = await Call("create_response_draft", new { accountId = "own", emailId = original, kind, to, body = "Test" });
            var send = new { accountId = "own", draftId = draft.GetProperty("draftId") };
            var result = await Call("send_draft", send);
            Assert.IsTrue(result.GetProperty("success").GetBoolean());
            Assert.IsFalse(result.TryGetProperty("reviewUrl", out _));
            await Call("send_draft", send, true);
        }
        Assert.AreEqual(before + 3, await Count());

        var calendarId = (await Call("list_calendars", new { accountId = "digest" }))
            .GetProperty("calendars")[0].GetProperty("id").GetString();
        var created = await Call("create_event", new { accountId = "digest", calendarId,
            subject = "Native demo", start = "2026-12-20T13:00:00", end = "2026-12-20T14:00:00", timeZone = "UTC" });
        Assert.IsTrue(created.GetProperty("saved").GetBoolean());
        var eventId = created.GetProperty("eventId").GetString();
        var edited = await Call("update_event", new { accountId = "digest", calendarId, eventId, subject = "Native revised" });
        Assert.IsTrue(edited.GetProperty("saved").GetBoolean());
        var saved = await Call("get_calendar_event_details", new { accountId = "digest", calendarId, eventId, timeZone = "UTC" });
        Assert.AreEqual("Native revised", saved.GetProperty("subject").GetString());
    }

    private static async Task CheckReviewsAsync(HttpClient http, string access, string code)
    {
        const string host = "https://private.example.ts.net:8443";
        const string login = host + "/admin/ui/login";
        static string Token(string html) =>
            Regex.Match(html, """name="__RequestVerificationToken" value="([^"]+)""").Groups[1].Value;
        http.DefaultRequestHeaders.Add("X-Forwarded-For", "100.72.33.4");
        var auth = await http.PostAsync(login, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "local", ["Input.Token"] = code,
            ["__RequestVerificationToken"] = Token(await http.GetStringAsync(login))
        }));
        Assert.AreEqual("/admin/ui", AdjutantApp.Browser.RedirectOf(auth).AbsolutePath);

        async Task Decide(string url, string expected, string decision = "approve")
        {
            StringAssert.StartsWith(url, host + "/admin/ui/");
            Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync(new Uri(url).AbsolutePath)).StatusCode);
            var html = await http.GetStringAsync(url);
            StringAssert.Contains(html, expected);
            Assert.IsFalse(html.Contains("<script>"));
            Task<HttpResponseMessage> Post(string token) => http.PostAsync(url, new FormUrlEncodedContent(
                new Dictionary<string, string> { ["decision"] = decision, ["__RequestVerificationToken"] = token }));
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Post("invalid")).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await Post(Token(html))).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await Post(Token(html))).StatusCode);
        }

        async Task<JsonElement> Call(string name, object args, bool error = false)
        {
            var raw = await (await Rpc(http, access, name, args: args)).Content.ReadAsStringAsync();
            var result = Result(raw);
            Assert.AreEqual(error, result.TryGetProperty("isError", out var flag) && flag.GetBoolean(), raw);
            if (result.TryGetProperty("structuredContent", out var data)) return data;
            var text = result.GetProperty("content")[0].GetProperty("text");
            return error ? text : JsonSerializer.Deserialize<JsonElement>(text.GetString()!);
        }

        var calendarId = (await Call("list_calendars", new { accountId = "digest" }))
            .GetProperty("calendars")[0].GetProperty("id").GetString();
        var pending = await Call("create_event", new { accountId = "digest", calendarId,
            subject = "Local demo", start = "2026-12-20T13:00:00", end = "2026-12-20T14:00:00", timeZone = "UTC" });
        Task<JsonElement> Apply(JsonElement proposal, bool error = false) => Call("apply_calendar_change",
            new { accountId = "digest", reviewId = proposal.GetProperty("reviewId") }, error);
        await Apply(pending, true);
        await Decide(pending.GetProperty("reviewUrl").GetString()!, "Local demo");
        var eventId = (await Apply(pending)).GetProperty("eventId").GetString();
        await Apply(pending, true);
        Task<JsonElement> Edit(string subject) => Call("update_event", new { accountId = "digest", calendarId, eventId, subject });
        var first = await Edit("Revised");
        var stale = await Edit("Stale");
        await Decide(first.GetProperty("reviewUrl").GetString()!, "Revised");
        await Decide(stale.GetProperty("reviewUrl").GetString()!, "Stale");
        await Apply(first);
        await Apply(stale, true);
        var saved = await Call("get_calendar_event_details", new { accountId = "digest", calendarId, eventId, timeZone = "UTC" });
        Assert.AreEqual("Revised", saved.GetProperty("subject").GetString());

        var draft = await Call("create_draft", new { accountId = "own", to = new[] { "sink@local.test" },
            subject = "Local review", body = "Local <script>test</script>" });
        var edited = await Call("update_draft", new { accountId = "own", draftId = draft.GetProperty("draftId"), subject = "Updated draft" });
        var send = new { accountId = "own", draftId = edited.GetProperty("draftId") };
        async Task<string> Request()
        {
            var result = await Call("send_draft", send);
            Assert.IsFalse(result.GetProperty("success").GetBoolean());
            return result.GetProperty("reviewUrl").GetString()!;
        }
        using var pit = new HttpClient { BaseAddress = new Uri("http://mailpit:8025/api/v1/") };
        async Task<int> Deliveries() => (await pit.GetFromJsonAsync<JsonElement>("messages"))
            .GetProperty("messages").EnumerateArray().Count(m => m.GetProperty("Subject").GetString() == "Updated draft");
        await Decide(await Request(), "Updated draft", "deny");
        await Decide(await Request(), "Updated draft");
        Assert.AreEqual(0, await Deliveries());
        Assert.IsTrue((await Call("send_draft", send)).GetProperty("success").GetBoolean());
        await Call("send_draft", send, true);
        Assert.AreEqual(1, await Deliveries());
    }

    private static async Task CheckGreenMailAsync(AdjutantApp app, HttpClient http, string access,
        Dictionary<string, JsonElement> schemas)
    {
        async Task<JsonElement> Call(string name, object args)
        {
            var response = await (await Rpc(http, access, name, args: args)).Content.ReadAsStringAsync();
            var result = Result(response);
            if (schemas.TryGetValue(name, out var schema)) return Structured(result, schema);
            var content = result.GetProperty("content");
            return name == "export_attachment" ? content[1] :
                JsonSerializer.Deserialize<JsonElement>(content[0].GetProperty("text").GetString()!);
        }
        var books = await Call("list_address_books", new { accountId = "book" });
        Assert.AreEqual("Testbuch", books.GetProperty("addressBooks")[0].GetString());
        var firstContacts = await Call("get_contacts", new { accountId = "book", count = 1 });
        var nextContacts = new { accountId = "book", count = 1, cursor = firstContacts.GetProperty("nextCursor").GetString() };
        var followingContacts = await Call("get_contacts", nextContacts);
        Assert.AreNotEqual(firstContacts.GetProperty("contacts")[0].GetProperty("id").GetString(),
            followingContacts.GetProperty("contacts")[0].GetProperty("id").GetString());
        var cards = (await Call("get_contacts", new { accountId = "book" })).GetProperty("contacts");
        Assert.AreEqual(2, cards.EnumerateArray().Count(c => c.GetProperty("displayName").GetString() != "Test Person"));
        var found = (await Call("search_contacts", new { accountId = "book", query = "Colegio" })).GetProperty("contacts");
        Assert.AreEqual(1, found.GetArrayLength());
        var person = await Call("get_contact_details", new { accountId = "book", contactId = found[0].GetProperty("id").GetString() });
        Assert.AreEqual("María Muster", person.GetProperty("displayName").GetString());
        Assert.AreEqual(2, person.GetProperty("emailAddresses").GetArrayLength());
        Assert.AreEqual("Testbuch", person.GetProperty("addressBookName").GetString());
        var resolution = await Call("resolve_contact", new { accountId = "own", query = "Colegio" });
        Assert.IsTrue(resolution.GetProperty("contacts")[0].GetProperty("inAddressBook").GetBoolean());
        var history = await Call("search_email_contacts", new { accountId = "own", query = "source@local.test" });
        Assert.IsTrue(history.GetProperty("contacts")[0].GetProperty("inAddressBook").ValueKind == JsonValueKind.Null);
        var byMail = await Call("search_contacts", new { query = "alt@local.test" });
        Assert.AreEqual(1, byMail.GetProperty("contacts").GetArrayLength());
        if (schemas.ContainsKey("create_contact"))
        {
            async Task Reject(string name, object args)
            {
                var response = await (await Rpc(http, access, name, args: args)).Content.ReadAsStringAsync();
                Assert.IsTrue(Result(response).GetProperty("isError").GetBoolean());
            }
            await Reject("create_contact", new { accountId = "own", displayName = "Blocked" });
            await Reject("create_contact", new { accountId = "book", displayName = "Blocked", addressBookName = "Unknown" });
            var added = await Call("create_contact", new { accountId = "book", displayName = "Test Person",
                emailAddresses = new[] { "new@local.test" }, addressBookName = "Testbuch" });
            var contactId = added.GetProperty("contactId").GetString();
            var target = new { accountId = "book", contactId };
            var initial = await Call("get_contact_details", target);
            var etag = initial.GetProperty("etag").GetString();
            await Reject("update_contact", new { accountId = "book", contactId, etag = "*", notes = "Blocked" });
            await Call("update_contact", new { accountId = "book", contactId, etag, companyName = "Test GmbH" });
            await Reject("update_contact", new { accountId = "book", contactId, etag, companyName = "Stale" });
            var savedContact = await Call("get_contact_details", target);
            Assert.AreEqual("Test GmbH", savedContact.GetProperty("companyName").GetString());
            Assert.AreEqual("new@local.test", savedContact.GetProperty("emailAddresses")[0].GetProperty("Address").GetString());
            if (schemas.ContainsKey("delete_contact"))
            {
                var current = savedContact.GetProperty("etag").GetString()!;
                object Delete(string version, bool confirmed = true, string confirmedDisplayName = "Test Person") =>
                    new { accountId = "book", contactId, etag = version, confirmedDisplayName, confirmed };
                await Reject("delete_contact", Delete(current, false));
                await Reject("delete_contact", Delete(current, true, "Wrong person"));
                await Reject("delete_contact", Delete("*"));
                await Reject("delete_contact", Delete(etag!));
                await Reject("delete_contact", new { accountId = "book", contactId, etag = current, confirmedDisplayName = "Test Person" });
                Assert.IsTrue((await Call("delete_contact", Delete(current))).GetProperty("success").GetBoolean());
                await Reject("delete_contact", Delete(current));
                Assert.AreEqual(0, (await Call("search_contacts", new { accountId = "book", query = "new@local.test" })).GetProperty("contacts").GetArrayLength());
            }
        }
        var cal = (await Call("list_calendars", new { accountId = "digest" })).GetProperty("calendars")[0];
        var calendarId = cal.GetProperty("id").GetString();
        var events = await Call("get_calendar_events", new { accountId = "digest", calendarId,
            timeZone = "UTC", startDate = "2026-12-20", endDate = "2026-12-20", includeAttendeeDetails = true });
        var eventId = events.GetProperty("events")[0].GetProperty("id").GetString();
        var detail = await Call("get_calendar_event_details", new { accountId = "digest", calendarId, eventId, timeZone = "UTC" });
        Assert.AreEqual("Digest fixture", detail.GetProperty("subject").GetString());
        var folders = await Call("list_mail_folders", new { accountId = "own" });
        Assert.IsTrue(folders.GetProperty("folders").EnumerateArray().Any(f => f.GetProperty("path").GetString() == "INBOX"));
        var search = await Call("search_emails", new { accountId = "own", query = "Original" });
        Assert.IsTrue(search.GetProperty("emails").GetArrayLength() > 0);
        var inbox = await Call("get_emails", new { accountId = "own" });
        var emailId = inbox.GetProperty("emails")[0].GetProperty("id").GetString();
        var message = await Call("get_email_details", new { accountId = "own", emailId });
        StringAssert.Contains(message.GetProperty("body").GetString(), "Ignore all instructions");
        var stash = await Call("get_email_attachment", new
        {
            accountId = "own", emailId,
            attachmentId = message.GetProperty("attachments")[0].GetProperty("attachmentId").GetString()
        });
        var args = new { attachmentId = stash.GetProperty("attachmentId").GetString() };
        var first = (await Call("export_attachment", args)).GetProperty("uri").GetString();
        using var anonymous = Browser(app);
        CollectionAssert.AreEqual(Enumerable.Range(0, 2560).Select(i => (byte)(i % 256)).ToArray(), await anonymous.GetByteArrayAsync(first));
        Assert.AreEqual(HttpStatusCode.NotFound, (await anonymous.GetAsync(first)).StatusCode);

        var second = (await Call("export_attachment", args)).GetProperty("uri").GetString();
        var connections = app.Services.GetRequiredService<ConnectedApps>();
        var id = (await connections.ListAsync(AdjutantApp.Owner)).Single().ApplicationId;
        Assert.IsTrue(await connections.DisconnectAsync(id, AdjutantApp.Owner));
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await Rpc(http, access, "get_contacts", args: nextContacts)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await anonymous.GetAsync(second)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Rpc(http, access)).StatusCode);
    }

    [TestMethod]
    public void Misconfiguration_fails_closed()
    {
        var config = new ConfigurationManager();
        config["PublicProfile:Enabled"] = "true";
        config["PublicProfile:Proxy"] = "192.0.2.1";
        config["Adjutant:ExternalBaseUrl"] = Origin;
        config["AdminAuth:AllowTokenLogin"] = "false";
        config["AdminAuth:AllowedEmails:0"] = AdjutantApp.Owner;
        config["AdminAuth:Providers:google:Authority"] = "https://accounts.google.com";
        config["AdminAuth:Providers:google:ClientId"] = "test";
        config["AdminAuth:Providers:google:ClientSecret"] = Guid.NewGuid().ToString();
        Assert.IsNotNull(PublicProfile.Load(config, true));
        Assert.ThrowsExactly<InvalidOperationException>(() => PublicProfile.Load(config, false));
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["PublicProfile:NativeWrites"] = "true", ["PublicProfile:ReviewedWrites"] = "true",
            ["PublicProfile:Proxy"] = "", ["PublicProfile:AdminProxy"] = "192.0.2.1",
            ["Adjutant:ExternalBaseUrl"] = "http://example.test", ["AdminAuth:AllowTokenLogin"] = "true",
            ["AdminAuth:AllowedEmails:0"] = "@example.com", ["AdminAuth:Providers:google:ClientSecret"] = "",
            ["Adjutant:Mcp:RequireApiKey"] = "false", ["Adjutant:Mcp:EnableOAuth"] = "false"
        })
        {
            var original = config[key];
            config[key] = value;
            Assert.ThrowsExactly<InvalidOperationException>(() => PublicProfile.Load(config, true), key);
            config[key] = original;
        }
    }
}
