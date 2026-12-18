using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.HttpServer.Endpoints;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Adjutant.Tests.Identity;

/// <summary>
/// Single-use links that let an agent move attachment bytes with curl, without the MCP credential.
/// </summary>
[TestClass]
[DoNotParallelize]
public class AttachmentLinkTests
{
    private const string OtherOwner = "other@example.com";

    [TestMethod]
    public async Task Upload_size_checked_before_copy()
    {
        await using var app = OwnersApp();
        var (key, _) = Keys(app);
        using var http = Authorized(app, key);
        using var body = new MultipartFormDataContent
        {
            { new ByteArrayContent(new byte[10 * 1024 * 1024 + 1]), "file", "large.bin" }
        };
        Assert.AreEqual(413, (int)(await http.PostAsync("/attachments", body)).StatusCode);
    }

    [TestMethod]
    public async Task An_upload_link_stores_the_file_as_its_creator_and_works_once()
    {
        await using var app = OwnersApp();
        var (ownerKey, otherKey) = Keys(app);
        await using var mcp = await OpenToolClientAsync(app, ownerKey);
        using var link = await CallAsync(mcp, "create_attachment_upload_link");
        var url = link.RootElement.GetProperty("url").GetString()!;
        StringAssert.StartsWith(url, AdjutantApp.Origin + AttachmentEndpoints.LinkPath + "/");

        using var anonymous = app.CreateClient();
        using var response = await anonymous.PostAsync(url, FilePart("report body", "report.pdf"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("no-store", response.Headers.CacheControl?.ToString());
        var stored = await response.Content.ReadFromJsonAsync<AttachmentEndpoints.UploadResponse>();
        Assert.AreEqual("report.pdf", stored!.Name);
        var path = $"/attachments/{stored.AttachmentId}";
        Assert.AreEqual("report body", await Authorized(app, ownerKey).GetStringAsync(path));
        Assert.AreEqual(HttpStatusCode.NotFound, (await Authorized(app, otherKey).GetAsync(path)).StatusCode,
            "the upload belongs to the link's creator, not to anyone");

        using var again = await anonymous.PostAsync(url, FilePart("second", "second.pdf"));
        Assert.AreEqual(HttpStatusCode.NotFound, again.StatusCode, "a link works once");
    }

    [TestMethod]
    public async Task A_download_link_returns_the_bytes_once_and_leaves_the_attachment_for_send_email()
    {
        await using var app = OwnersApp();
        var (ownerKey, _) = Keys(app);
        var attachmentId = await UploadAsync(app, ownerKey, "invoice bytes", "invoice.pdf");
        await using var mcp = await OpenToolClientAsync(app, ownerKey);
        using var link = await CallAsync(mcp, "create_attachment_download_link", new() { ["attachmentId"] = attachmentId });
        Assert.AreEqual("invoice.pdf", link.RootElement.GetProperty("name").GetString());
        var url = link.RootElement.GetProperty("url").GetString()!;

        using var anonymous = app.CreateClient();
        using var response = await anonymous.GetAsync(url);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("invoice bytes", await response.Content.ReadAsStringAsync());
        Assert.AreEqual("no-store", response.Headers.CacheControl?.ToString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await anonymous.GetAsync(url)).StatusCode, "a link works once");
        Assert.AreEqual("invoice bytes", await Authorized(app, ownerKey).GetStringAsync($"/attachments/{attachmentId}"),
            "downloading does not consume the attachment");
    }

    [TestMethod]
    public async Task A_download_link_cannot_be_made_for_an_attachment_the_caller_cannot_read()
    {
        await using var app = OwnersApp();
        var (ownerKey, otherKey) = Keys(app);
        var attachmentId = await UploadAsync(app, ownerKey, "private", "private.pdf");
        await using var other = await OpenToolClientAsync(app, otherKey);

        var result = await other.CallToolAsync("create_attachment_download_link",
            new Dictionary<string, object?> { ["attachmentId"] = attachmentId });

        Assert.IsTrue(result.IsError == true);
        StringAssert.Contains(((TextContentBlock)result.Content.Single()).Text, "was not found");
    }

    [TestMethod]
    public async Task A_download_link_rechecks_access_when_it_is_used()
    {
        await using var app = OwnersApp();
        var (ownerKey, _) = Keys(app);
        var attachmentId = await UploadAsync(app, ownerKey, "short lived", "x.pdf");
        await using var mcp = await OpenToolClientAsync(app, ownerKey);
        using var link = await CallAsync(mcp, "create_attachment_download_link", new() { ["attachmentId"] = attachmentId });
        Assert.AreEqual(HttpStatusCode.NoContent,
            (await Authorized(app, ownerKey).DeleteAsync($"/attachments/{attachmentId}")).StatusCode);

        using var response = await app.CreateClient().GetAsync(link.RootElement.GetProperty("url").GetString());

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task A_download_link_keeps_the_account_scope_of_its_creator()
    {
        await using var app = new AdjutantApp(AdjutantApp.DefaultSettings(accounts:
        [
            new AccountInfo { Id = "allowed", DisplayName = "Allowed", Provider = "imap" },
            new AccountInfo { Id = "excluded", DisplayName = "Excluded", Provider = "imap" }
        ]));
        var (_, scopedKey) = app.Services.GetRequiredService<IMcpKeyStore>().Create("scoped", allowedAccounts: ["allowed"]);
        var excluded = app.Services.GetRequiredService<IAttachmentStore>()
            .Put("excluded.txt", "text/plain", "secret"u8.ToArray(), sourceAccountId: "excluded")!;
        await using var mcp = await OpenToolClientAsync(app, scopedKey);

        var result = await mcp.CallToolAsync("create_attachment_download_link",
            new Dictionary<string, object?> { ["attachmentId"] = excluded.Id });

        Assert.IsTrue(result.IsError == true, "a scoped key cannot get a link to another account's attachment");
    }

    [TestMethod]
    public async Task Links_need_an_authenticated_tool_call_and_unknown_or_wrong_method_tokens_are_refused()
    {
        await using var app = OwnersApp();
        var (ownerKey, _) = Keys(app);
        using var anonymous = app.CreateClient();
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await anonymous.PostAsync($"{AttachmentEndpoints.LinkPath}/not-a-token", FilePart("x", "x.txt"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await anonymous.GetAsync($"{AttachmentEndpoints.LinkPath}/not-a-token")).StatusCode);

        await using var mcp = await OpenToolClientAsync(app, ownerKey);
        using var link = await CallAsync(mcp, "create_attachment_upload_link");
        var url = link.RootElement.GetProperty("url").GetString()!;
        Assert.AreEqual(HttpStatusCode.NotFound, (await anonymous.GetAsync(url)).StatusCode, "an upload link does not download");
        Assert.AreEqual(HttpStatusCode.Created, (await anonymous.PostAsync(url, FilePart("x", "x.txt"))).StatusCode,
            "using the wrong method does not burn the link");

        // Without a credential the MCP endpoint itself refuses, so no link can be minted.
        using var noKey = await app.CreateClient().PostAsync("/", JsonContent.Create(new { }));
        Assert.AreEqual(HttpStatusCode.Unauthorized, noKey.StatusCode);
    }

    [TestMethod]
    public void A_link_expires_and_cannot_be_redeemed_twice()
    {
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var store = new AttachmentLinkStore(time);
        var caller = new McpCallerContext(AdjutantApp.Owner, "key", []);

        var first = store.Create(AttachmentLinkKind.Upload, caller)!;
        Assert.AreEqual(43, first.Token.Length);
        Assert.AreSame(first, store.Redeem(first.Token, AttachmentLinkKind.Upload));
        Assert.IsNull(store.Redeem(first.Token, AttachmentLinkKind.Upload));

        var late = store.Create(AttachmentLinkKind.Download, caller, "id")!;
        time.Advance(AttachmentLinkStore.Lifetime);
        Assert.IsNull(store.Redeem(late.Token, AttachmentLinkKind.Download));
    }

    [TestMethod]
    public void Open_links_are_capped()
    {
        var store = new AttachmentLinkStore();
        for (var i = 0; i < AttachmentLinkStore.MaxOpenLinks; i++)
            Assert.IsNotNull(store.Create(AttachmentLinkKind.Upload,
                new McpCallerContext(AdjutantApp.Owner, $"key-{i / AttachmentLinkStore.MaxOpenLinksPerCredential}", [])));

        Assert.IsNull(store.Create(AttachmentLinkKind.Upload, new McpCallerContext(AdjutantApp.Owner, "fresh-key", [])));
    }

    [TestMethod]
    public void One_credential_cannot_take_every_open_link()
    {
        var store = new AttachmentLinkStore();
        var greedy = new McpCallerContext(AdjutantApp.Owner, "greedy", []);
        for (var i = 0; i < AttachmentLinkStore.MaxOpenLinksPerCredential; i++)
            Assert.IsNotNull(store.Create(AttachmentLinkKind.Upload, greedy));

        Assert.IsNull(store.Create(AttachmentLinkKind.Upload, greedy));
        Assert.IsNotNull(store.Create(AttachmentLinkKind.Upload, new McpCallerContext(OtherOwner, "other", [])),
            "another credential can still get a link");
    }

    [TestMethod]
    public async Task A_link_stops_working_when_its_credential_is_revoked()
    {
        await using var app = OwnersApp();
        var keys = app.Services.GetRequiredService<IMcpKeyStore>();
        var (key, secret) = keys.Create("owner", owner: AdjutantApp.Owner);
        var attachmentId = await UploadAsync(app, secret, "revoked bytes", "r.pdf");
        await using var mcp = await OpenToolClientAsync(app, secret);
        using var upload = await CallAsync(mcp, "create_attachment_upload_link");
        using var download = await CallAsync(mcp, "create_attachment_download_link", new() { ["attachmentId"] = attachmentId });

        Assert.IsTrue(keys.Revoke(key.Id, AdjutantApp.Owner));

        using var anonymous = app.CreateClient();
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await anonymous.PostAsync(upload.RootElement.GetProperty("url").GetString(), FilePart("x", "x.txt"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await anonymous.GetAsync(download.RootElement.GetProperty("url").GetString())).StatusCode);
    }

    [TestMethod]
    public async Task Resource_link_requires_a_trusted_origin_and_rechecks_ownership_and_revocation()
    {
        await using var app = OwnersApp();
        var keys = app.Services.GetRequiredService<IMcpKeyStore>();
        var (key, secret) = keys.Create("owner", owner: AdjutantApp.Owner);
        var (_, otherKey) = keys.Create("other", owner: OtherOwner);
        var id = await UploadAsync(app, secret, "private", "private.pdf");
        await using var owner = await OpenToolClientAsync(app, secret);
        await using var other = await OpenToolClientAsync(app, otherKey);
        var arguments = new Dictionary<string, object?> { ["attachmentId"] = id };
        var noOrigin = await owner.CallToolAsync("export_attachment", arguments);
        Assert.IsTrue(noOrigin.IsError == true);
        StringAssert.Contains(noOrigin.Content.OfType<TextContentBlock>().Single().Text, "ExternalBaseUrl");

        app.UpdateSettings(new
        {
            Adjutant = new { ExternalBaseUrl = "https://mail.example.test" },
            AdminAuth = new { AllowedEmails = new[] { AdjutantApp.Owner, OtherOwner } }
        });
        var denied = await other.CallToolAsync("export_attachment", arguments);
        Assert.IsTrue(denied.IsError == true);
        Assert.IsFalse(denied.Content.OfType<ResourceLinkBlock>().Any());
        var result = await owner.CallToolAsync("export_attachment", arguments);
        var link = result.Content.OfType<ResourceLinkBlock>().Single();
        StringAssert.StartsWith(link.Uri, "https://mail.example.test/attachments/links/");
        Assert.IsTrue(keys.Revoke(key.Id, AdjutantApp.Owner));
        using var anonymous = app.CreateClient();
        Assert.AreEqual(HttpStatusCode.NotFound, (await anonymous.GetAsync(link.Uri)).StatusCode);
    }

    private static AdjutantApp OwnersApp() =>
        new(AdjutantApp.DefaultSettings(allowedEmails: [AdjutantApp.Owner, OtherOwner]));

    private static (string Owner, string Other) Keys(AdjutantApp app)
    {
        var keys = app.Services.GetRequiredService<IMcpKeyStore>();
        var (_, owner) = keys.Create("owner", owner: AdjutantApp.Owner);
        var (_, other) = keys.Create("other", owner: OtherOwner);
        return (owner, other);
    }

    private static HttpClient Authorized(AdjutantApp app, string key)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    private static MultipartFormDataContent FilePart(string content, string name) =>
        new() { { new StringContent(content), "file", name } };

    private static async Task<string> UploadAsync(AdjutantApp app, string key, string content, string name)
    {
        using var response = await Authorized(app, key).PostAsync("/attachments", FilePart(content, name));
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AttachmentEndpoints.UploadResponse>())!.AttachmentId;
    }

    private static async Task<McpClient> OpenToolClientAsync(AdjutantApp app, string key)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(AdjutantApp.Origin + "/") }, Authorized(app, key));
        return await McpClient.CreateAsync(transport);
    }

    private static async Task<JsonDocument> CallAsync(McpClient client, string tool, Dictionary<string, object?>? arguments = null)
    {
        var result = await client.CallToolAsync(tool, arguments ?? []);
        var text = ((TextContentBlock)result.Content.Single()).Text;
        Assert.IsFalse(result.IsError == true, text);
        return JsonDocument.Parse(text);
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now = _now.Add(by);
    }
}
