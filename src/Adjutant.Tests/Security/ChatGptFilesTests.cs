using Adjutant.HttpServer.Endpoints;
using ModelContextProtocol;

namespace Adjutant.Tests.Security;

[TestClass]
public class ChatGptFilesTests
{
    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase) { "files.oaiusercontent.com" };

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
