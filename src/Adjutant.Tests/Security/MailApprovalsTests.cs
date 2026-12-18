using Adjutant.Core.Security;
using Adjutant.Tests.Helpers;
using MimeKit;
using ModelContextProtocol;

namespace Adjutant.Tests.Security;

[TestClass]
public class MailApprovalsTests
{
    private sealed class Caller : IMcpCallerContextAccessor
    {
        public McpCallerContext Current { get; set; } = new(null, "client", []);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _time = new();
    private readonly Caller _caller = new();
    private readonly MailboxAddress _sender = MailboxAddress.Parse("alice@local.test");
    private readonly MimeMessage _message = new();
    private readonly MailApprovals _queue;

    public MailApprovalsTests()
    {
        _queue = new(_caller, _time);
        _message.From.Add(_sender);
        _message.To.Add(MailboxAddress.Parse("bob@local.test"));
        _message.Body = new TextPart("plain") { Text = "before" };
    }

    private void Send() => _queue.Require(TestData.CreateAccount(provider: "imap"), "draft", _sender, _message);

    private MailApprovals.Review Request()
    {
        var error = Assert.ThrowsExactly<McpException>(Send);
        var id = Guid.Parse(error.Message.Split("mail-review/")[1][..36]);
        return _queue.Find(id)!;
    }

    [TestMethod]
    public void ExpiredOrDeclinedRequestsCannotBeApproved()
    {
        var item = Request();
        Assert.IsTrue(_queue.Decide(item, false));
        Assert.IsFalse(_queue.Decide(item, true));
        item = Request();
        _time.Now = _time.Now.AddMinutes(6);
        Assert.IsFalse(_queue.Decide(item, true));
        Assert.AreNotEqual(item.Id, Request().Id);
    }

    [TestMethod]
    public void OnlyOneConcurrentRetryCanConsumeApproval()
    {
        Assert.IsTrue(_queue.Decide(Request(), true));
        using var buffer = new MemoryStream();
        _message.WriteTo(buffer);
        var bytes = buffer.ToArray();
        int sent = 0;
        Parallel.For(0, 8, _ =>
        {
            using var copy = MimeMessage.Load(new MemoryStream(bytes));
            try
            {
                _queue.Require(TestData.CreateAccount(provider: "imap"), "draft", _sender, copy);
                Interlocked.Increment(ref sent);
            }
            catch (McpException) { }
        });
        Assert.AreEqual(1, sent);
    }

    [TestMethod]
    public void ApprovalExpiresAndCannotBeReusedAfterAccountChanges()
    {
        var item = Request();
        Assert.IsTrue(_queue.Decide(item, true));
        _time.Now = item.Expires;
        var replacement = Request();
        Assert.AreNotEqual(item.Id, replacement.Id);
        Assert.IsTrue(_queue.Decide(replacement, true));
        _queue.Invalidate(replacement.Account.Id);
        Assert.AreNotEqual(replacement.Id, Request().Id);
    }

    [TestMethod]
    public void ApprovalBindsCredentialAndFullMimeContent()
    {
        var first = Request();
        Assert.IsTrue(_queue.Decide(first, true));
        var original = _caller.Current;
        _caller.Current = new(null, "other", []);
        Assert.AreNotEqual(first.Id, Request().Id);
        _caller.Current = original;
        Send();
        foreach (Action change in new Action[] {
            () => _message.Subject = "new",
            () => _message.Cc.Add(_sender),
            () => _message.Bcc.Add(_sender),
            () => _message.To.Add(_sender),
            () => _message.Body = new TextPart("plain") { Text = "after" },
            () => _message.Body = new MimePart("application", "octet-stream")
                { Content = new MimeContent(new MemoryStream([1, 2, 3])) }
        })
        {
            var review = Request();
            Assert.IsTrue(_queue.Decide(review, true));
            change();
            Assert.AreNotEqual(review.Id, Request().Id);
        }
    }
}
