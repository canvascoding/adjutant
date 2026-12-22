using Adjutant.Core.Models;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using static Adjutant.Core.Services.MailContactIndex;

namespace Adjutant.Tests.Tools;

[TestClass]
public sealed class MailContactIndexTests
{
    private sealed class Owners : IAccountOwnerStatus
    {
        public bool IsOwnerEnabled(string owner, string organizationId) => owner == "enabled";
    }

    [TestMethod]
    public void WorkerHonorsMailboxAccess()
    {
        static AccountInfo Account(string owner = "enabled", bool read = true, bool disabled = false, string provider = "imap") =>
            new() { Id = "fixture", DisplayName = "Test", Provider = provider, Owner = owner,
                AdminDisabled = disabled, Permissions = new() { EmailRead = read } };
        var owners = new Owners();
        Assert.IsTrue(Eligible(Account(), owners));
        Assert.IsFalse(Eligible(Account("disabled"), owners));
        Assert.IsFalse(Eligible(Account(disabled: true), owners));
        Assert.IsFalse(Eligible(Account(read: false), owners));
        Assert.IsFalse(Eligible(Account(provider: "dav"), owners));
    }

    [TestMethod]
    public void StartupPriorityFullManualAndNightlyUseSeparateDeadlines()
    {
        var start = new DateTimeOffset(2026, 12, 21, 21, 0, 0, TimeSpan.Zero);
        Snapshot snapshot = new(start, start, start, []);
        Work At(int minutes, bool manual = false) => Due(snapshot, start.AddMinutes(minutes), manual,
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30));
        Assert.AreEqual(Work.Check, Due(null, start, false, TimeSpan.Zero, TimeSpan.Zero));
        Assert.AreEqual(Work.None, At(4));
        Assert.AreEqual(Work.Priority, At(5));
        Assert.AreEqual(Work.Full, At(1, true));
        snapshot = snapshot with { Updated = start.AddMinutes(29) };
        Assert.AreEqual(Work.Full, At(30));
        snapshot = snapshot with { Full = start.AddMinutes(299), Updated = start.AddMinutes(299) };
        Assert.AreEqual(Work.None, At(299));
        Assert.AreEqual(Work.Check, At(300));
        snapshot = snapshot with { Checked = start.AddMinutes(300) };
        Assert.AreEqual(Work.None, At(301));
    }
}
