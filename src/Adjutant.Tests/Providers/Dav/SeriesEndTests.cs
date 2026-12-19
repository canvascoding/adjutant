using Adjutant.Core.Providers.Dav;
using Adjutant.Core.Services;

namespace Adjutant.Tests.Providers.Dav;

[TestClass]
public class SeriesEndTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 3, 0, 0, DateTimeKind.Utc);
    private const string Next = "20261222T130000Z";
    private const string Body = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:weekly\r\n" +
        "DTSTART;TZID=Europe/Berlin:20230131T140000\r\nDTEND;TZID=Europe/Berlin:20230131T150000\r\n" +
        "SUMMARY:Weekly\r\nRRULE:FREQ=WEEKLY;BYDAY=TU\r\nATTENDEE:mailto:example@local.test\r\n" +
        "BEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:Reminder\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\n" +
        "END:VEVENT\r\nEND:VCALENDAR\r\n";

    [TestMethod]
    public void PreservesHistoryAndOnlyChangesEventRule()
    {
        var plan = SeriesEnd.Prepare(Body, Next, Now);
        Assert.AreEqual(Body.Replace("BYDAY=TU", "BYDAY=TU;UNTIL=20261222T125959Z"), plan.Updated);
        var saved = IcalMapper.LoadCalendar(plan.Updated)!;
        Assert.IsNotNull(IcalMapper.FindOccurrence(saved, "20261215T130000Z"));
        Assert.IsNull(IcalMapper.FindOccurrence(saved, Next));
        Assert.IsNull(IcalMapper.FindOccurrence(saved, "20270706T120000Z"));
    }

    [TestMethod]
    [DataRow("20261215T130000Z")]
    [DataRow("20261229T130000Z")]
    [DataRow("20261222T120000Z")]
    [DataRow("20261222")]
    public void RejectsWrongCutoff(string key) =>
        Assert.ThrowsException<ProviderOperationException>(() => SeriesEnd.Prepare(Body, key, Now));

    [TestMethod]
    public void RejectsDetachedOverridesAndExplicitAdditionalDates()
    {
        var extra = Body.Replace("SUMMARY:", "RDATE:20261230T130000Z\r\nSUMMARY:");
        Assert.ThrowsException<ProviderOperationException>(() => SeriesEnd.Prepare(extra, Next, Now));
        var detached = Body.Replace("SUMMARY:", "RECURRENCE-ID:20230131T130000Z\r\nSUMMARY:");
        Assert.ThrowsException<ProviderOperationException>(() => SeriesEnd.Prepare(detached, Next, Now));
    }
}
