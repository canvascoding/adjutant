using Adjutant.Core.Models;
using Adjutant.Core.Tools;
using ModelContextProtocol;
using System.Text;
using System.Text.Json;

namespace Adjutant.Tests.Tools;

[TestClass]
public class MailPagesTests
{
    [TestMethod]
    public async Task GlobalBudgetAndSnapshotOrderingSurviveTiesAndLongSubjects()
    {
        var messages = Enumerable.Range(0, 101).Select(i => new EmailMessage
        {
            AccountId = i % 2 == 0 ? "one" : "two", Id = $"folder/1/{i}", Folder = "folder",
            Subject = i % 2 == 0 ? new string('ü', 1024) : "short",
            ReceivedDateTime = DateTime.UnixEpoch.AddDays(i / 3), Body = "hidden"
        }).ToList();
        var result = await MailPages.Start("test", messages, [], 100, [], default);
        var ids = new HashSet<string>();
        var last = DateTime.MaxValue;
        while (true)
        {
            Assert.IsTrue(Encoding.UTF8.GetByteCount(result) <= 16384);
            Assert.IsFalse(result.Contains("hidden"));
            using var json = JsonDocument.Parse(result);
            var page = json.RootElement;
            Assert.IsTrue(page.GetProperty("searchComplete").GetBoolean());
            Assert.IsTrue(page.GetProperty("returned").GetInt32() is > 0 and <= 30);
            foreach (var hit in page.GetProperty("emails").EnumerateArray())
            {
                Assert.IsTrue(ids.Add(hit.GetProperty("id").GetString()!));
                var date = hit.GetProperty("receivedDateTime").GetDateTime();
                Assert.IsTrue(date <= last);
                last = date;
            }
            if (!page.GetProperty("hasMore").GetBoolean()) break;
            var cursor = page.GetProperty("nextCursor").GetString()!;
            await Assert.ThrowsExactlyAsync<McpException>(() => MailPages.Continue("other", cursor, 30, [], default));
            result = await MailPages.Continue("test", cursor, 30, [], default);
        }
        Assert.AreEqual(messages.Count, ids.Count);
    }

    [TestMethod]
    public void ChangedMailboxOrOwnerInvalidatesCursor()
    {
        string Scope(string owner, string user) => MailPages.Scope([new AccountInfo
        {
            Id = "same", Provider = "imap", DisplayName = "same", Owner = owner,
            ProviderConfig = new() { ["username"] = user }
        }], new { query = "same" });
        Assert.AreNotEqual(Scope("alice", "one"), Scope("bob", "one"));
        Assert.AreNotEqual(Scope("alice", "one"), Scope("alice", "two"));
    }
}
