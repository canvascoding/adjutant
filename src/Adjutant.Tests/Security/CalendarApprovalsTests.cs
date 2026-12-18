using Adjutant.Core.Models;
using Adjutant.Core.Security;
using ModelContextProtocol;

namespace Adjutant.Tests.Security;

[TestClass]
public sealed class CalendarApprovalsTests
{
    private sealed class Caller : IMcpCallerContextAccessor
    {
        public McpCallerContext Current { get; set; } = new("owner", "client", ["cal"]) { ReviewedWrites = true };
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static AccountInfo Account(bool write = true, string user = "test") => new()
    {
        Id = "cal", Provider = "dav", DisplayName = "Calendar", Owner = "owner",
        ProviderConfig = new() { ["caldavUrl"] = "https://calendar.test/", ["username"] = user },
        Permissions = new() { CalendarWrite = write }
    };

    private readonly Clock _time = new();
    private readonly Caller _caller = new();
    private readonly CalendarApprovals _queue;
    private readonly CalendarApprovals.Change _change = new(new Uri("https://calendar.test/event.ics"),
        "Calendar", null, "immutable", null);

    public CalendarApprovalsTests() => _queue = new(_caller, _time, new("https://private.example.ts.net"));

    [TestMethod]
    public void ApprovalRequiresSameConnectionAndActiveGrant()
    {
        var id = _queue.Request(Account(), _change).Id;
        Assert.IsTrue(_queue.Decide(_queue.Find(id)!, true));
        void Reject(AccountInfo account) => Assert.ThrowsExactly<McpException>(() => _queue.Consume(id, account));
        Reject(Account(write: false));
        Reject(Account(user: "different"));
        var original = _caller.Current;
        _caller.Current = original with { CredentialId = "other" };
        Reject(Account());
        _caller.Current = original with { ReviewedWrites = false };
        Reject(Account());
        _caller.Current = original;
        _time.Now = _time.Now.AddMinutes(5);
        Reject(Account());
        Assert.IsNull(_queue.Find(id));
    }

    [TestMethod]
    public void DeclineIsFinalAndApprovalCanBeConsumedOnlyOnce()
    {
        var rejected = _queue.Find(_queue.Request(Account(), _change).Id)!;
        Assert.IsTrue(_queue.Decide(rejected, false));
        Assert.IsFalse(_queue.Decide(rejected, true));
        var id = _queue.Request(Account(), _change).Id;
        Assert.IsTrue(_queue.Decide(_queue.Find(id)!, true));
        var count = 0;
        Parallel.For(0, 12, _ =>
        {
            try
            {
                Assert.AreSame(_change, _queue.Consume(id, Account()));
                Interlocked.Increment(ref count);
            }
            catch (McpException) { }
        });
        Assert.AreEqual(1, count);
    }
}
