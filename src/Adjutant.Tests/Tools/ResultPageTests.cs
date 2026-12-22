using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Services;
using Adjutant.Core.Tools;
using ModelContextProtocol;
using System.Text;
using System.Text.Json;
using static Adjutant.Core.Providers.ImapProviderService;

namespace Adjutant.Tests.Tools;

[TestClass]
public sealed class ResultPageTests
{
    [TestMethod]
    public void PagesAreBoundToCallerFilterToolAndAccountAndRejectModifiedOffsets()
    {
        static string Scope(string account = "one", string tool = "history", string query = "test") =>
            ListPages.Scope([], new { account, tool, query }, 10);
        try
        {
            PageCaller.Id = "first";
            var initial = ListPages.Start(Scope(), "contacts", Enumerable.Range(0, 100), 10, []);
            var cursor = JsonSerializer.Deserialize<JsonElement>(initial).GetProperty("nextCursor").GetString()!;
            void Reject(string scope, string token) =>
                Assert.Throws<McpException>(() => ListPages.Continue(scope, token, 10));
            Reject(Scope("other"), cursor);
            Reject(Scope(tool: "book"), cursor);
            Reject(Scope(query: "changed"), cursor);
            Reject(Scope(), cursor.Replace(".10.", ".20."));
            Reject(Scope(), ListPages.Token(new string('0', 48), 10));
            var first = ListPages.Continue(Scope(), cursor, 10);
            Assert.AreEqual(first, ListPages.Continue(Scope(), cursor, 10));
            PageCaller.Id = "second";
            Reject(Scope(), cursor);
        }
        finally { PageCaller.Id = null; }
    }

    [TestMethod]
    public void ByteCapDoesNotSkipOrDuplicateLongUnicodeRows()
    {
        var values = Enumerable.Range(0, 97).Select(n => n + new string('漢', 300)).ToArray();
        var page = ListPages.Start("unicode", "contacts", values, 30, []);
        var seen = new List<string>();
        while (true)
        {
            Assert.IsTrue(Encoding.UTF8.GetByteCount(page) <= 16384);
            var data = JsonSerializer.Deserialize<JsonElement>(page);
            seen.AddRange(data.GetProperty("contacts").EnumerateArray().Select(e => e.GetString()!));
            var cursor = data.GetProperty("nextCursor").GetString();
            Assert.AreEqual(cursor != null, data.GetProperty("hasMore").GetBoolean());
            if (cursor == null) break;
            page = ListPages.Continue("unicode", cursor, 30);
        }
        CollectionAssert.AreEqual(values, seen);
    }

    [TestMethod]
    public void SkipsRequireReliableGenerationAndUnchangedFolderRole()
    {
        var source = new ContactFolder("Sent", true, true);
        var prior = new FolderHistory(4, true, [], 42, true);
        Assert.IsTrue(Unchanged(prior, 4, 42, source));
        Assert.IsFalse(Unchanged(prior, 5, 42, source));
        Assert.IsFalse(Unchanged(prior, 4, 43, source));
        Assert.IsFalse(Unchanged(prior with { ModSeq = 0 }, 4, 0, source));
        Assert.IsFalse(Unchanged(prior, 4, 42, source with { Sent = false }));
    }

    [TestMethod]
    public void SummariesIncludeNamelessAddressesAndHistoricalAliases()
    {
        var when = DateTime.UtcNow;
        var rows = MailContactIndex.Summarize([new(1, false, new()
        {
            [1] = new(when, [new("a@lab.test", "", "receivedFrom", false)]),
            [2] = new(when, [new("b@lab.test", "Ümit", "sentTo", false)]),
            [3] = new(when.AddDays(1), [new("B@lab.test", "López", "cc", false)])
        })]);
        Assert.AreEqual(2, rows.Length);
        var alias = rows.SelectMany(x => x.Addresses).OfType<SummaryUse>().Single(x => x.Occurrences == 2);
        Assert.AreEqual("López", alias.Name);
        Assert.IsTrue(alias.Search.Contains("UMIT") && alias.Search.Contains("LOPEZ"));
        Assert.AreEqual(1, alias.Copies);
        Assert.AreEqual(1, alias.Sent);
    }
}
