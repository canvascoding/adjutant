using Adjutant.HttpServer.Endpoints;
using ModelContextProtocol;

namespace Adjutant.Tests.Security;

[TestClass]
public class ChatGptFilesTests
{
    private static readonly ChatGptFiles.DownloadPolicy Hosts = ChatGptFiles.DownloadHosts(["files.oaiusercontent.com"]);

    [TestMethod]
    [DataRow("sdmntprnortheu.oaiusercontent.com")]
    [DataRow("oaisdmntprnortheu.blob.core.windows.net")]
    [DataRow("sdmntprwestus2.oaiusercontent.com")]
    [DataRow("sdmntprcentralus.oaiusercontent.com")]
    [DataRow("download-new3.oaiusercontent.com")]
    public void NativeDownloadsRequireTrustedHostAndSignedFile(string host)
    {
        var hosts = ChatGptFiles.DownloadHosts(null);
        var url = $"https://{host}/files/photo.webp?se=2099-01-01T10%3A00%3A00Z&sp=r&sig=a%2Bb%2Fc%3D";
        Assert.AreEqual(url, ChatGptFiles.ValidateUrl(url, hosts).AbsoluteUri);
        Assert.ThrowsExactly<McpException>(() => ChatGptFiles.ValidateUrl(url, ChatGptFiles.DownloadHosts(["files.test"])));
        foreach (var bad in new[] { url.Replace(host, "other." + host), url.Replace(host, host + ".example.org"),
            url.Replace("https://", "http://"), url.Replace(host, host + ":9443"), url.Replace(host, "user@" + host),
            url.Replace("/files/photo.webp", "/"), url.Split('?')[0], url.Replace("sig=", "ignored="),
            url.Replace("se=", "missing="), url + "&sig=other", url + "&se=other",
            url.Replace("2099", "2001"), url.Replace("2099", "xxx"), url.Replace(host, "@" + host),
            url.Replace(host, "ｓ" + host[1..]), url + "#fragment" })
            Assert.ThrowsExactly<McpException>(() => ChatGptFiles.ValidateUrl(bad, hosts));
    }

    [TestMethod]
    public void NewAzureAccountsCanOnlyUseTheCorrespondingOpenAiCdn()
    {
        const string path = "/files/a%2Bb.png?se=2099-10-10T00%3A00%3A00.123Z&sig=a%2Bb%2Fc%3D";
        const string source = "https://oaisdmntprwestus2.blob.core.windows.net" + path;
        Assert.AreEqual("https://sdmntprwestus2.oaiusercontent.com" + path,
            ChatGptFiles.ValidateUrl(source, ChatGptFiles.DownloadHosts(null)).AbsoluteUri);
        Assert.ThrowsExactly<McpException>(() => ChatGptFiles.ValidateUrl(source, Hosts));
        Assert.ThrowsExactly<McpException>(() => ChatGptFiles.ValidateUrl(source.Split('?')[0], ChatGptFiles.DownloadHosts(null)));
    }

    [TestMethod]
    [DataRow("oaiusercontent.com")]
    [DataRow("sdmntprwestus2.evil.oaiusercontent.com")]
    [DataRow("sdmntprwestus2.oaiusercontent.com.")]
    [DataRow("xn--bcher-kva.oaiusercontent.com")]
    [DataRow("oaisdmntprwestus2.blob.core.windows.net.evil.test")]
    [DataRow("other.blob.core.windows.net")]
    [DataRow("fakeoaiusercontent.com")]
    [DataRow("169.254.169.254")]
    public void SignedLookingQueriesDoNotAuthorizeOtherHosts(string host)
    {
        Assert.ThrowsExactly<McpException>(() => ChatGptFiles.ValidateUrl(
            $"https://{host}/files/photo.webp?se=2099-01-01T10:00:00Z&sig=test", ChatGptFiles.DownloadHosts(null)));
    }

    [TestMethod]
    public void SignedQueryIsPreserved()
    {
        const string signed = "https://files.oaiusercontent.com/source?sig=a%2Bb%2Fc%3D&date=1";
        Assert.AreEqual(signed, ChatGptFiles.ValidateUrl(signed, Hosts).AbsoluteUri);
    }

    [TestMethod]
    [DataRow("https://files.oaiusercontent.com.example.org/a")]
    [DataRow("https://files.oaiusercontent.com@localhost/a")]
    [DataRow("https://user:pass@files.oaiusercontent.com/a")]
    [DataRow("https://files.oaiusercontent.com:444/a")]
    [DataRow("https://files.oaiusercontent.com/a#other")]
    [DataRow("http://files.oaiusercontent.com/a")]
    [DataRow("https://[::1]/a")]
    [DataRow("https://127.0.0.1/a")]
    public void RejectsUntrustedUrls(string url)
    {
        Assert.ThrowsExactly<McpException>(() => ChatGptFiles.ValidateUrl(url, Hosts));
    }

    [TestMethod]
    [DataRow("sandbox:/mnt/data/private.png", "Missing native HTTPS")]
    [DataRow("https://chatgpt.com/private?sig=secret", "Host not enabled")]
    [DataRow("https://files.oaiusercontent.com.evil.test/private", "Host not enabled")]
    [DataRow("https://secret@files.oaiusercontent.com/private", "Unsafe URL")]
    [DataRow("https://files.oaiusercontent.com:444/private", "Unsafe URL")]
    public void RejectionDoesNotEchoSignedData(string input, string reason)
    {
        var error = Assert.ThrowsExactly<McpException>(() => ChatGptFiles.ValidateUrl(input, Hosts));
        StringAssert.Contains(error.Message, reason);
        Assert.IsFalse(error.Message.Contains("private") || error.Message.Contains("secret") ||
            error.Message.Contains("evil.test"));
    }

    [TestMethod]
    public async Task SizeLimitIsInclusiveAndAppliesWithoutLengthHeader()
    {
        byte[] data = [1, 0, 255, 42];
        var bytes = await ChatGptFiles.ReadLimitedAsync(new MemoryStream(data), data.Length, default);
        CollectionAssert.AreEqual(data, bytes);
        await Assert.ThrowsExactlyAsync<McpException>(() =>
            ChatGptFiles.ReadLimitedAsync(new MemoryStream(data), data.Length - 1, default));
        await Assert.ThrowsExactlyAsync<McpException>(() =>
            ChatGptFiles.ReadLimitedAsync(Stream.Null, 100, default));
    }
}
