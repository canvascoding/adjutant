using System.Globalization;
using Adjutant.Core.Services;

namespace Adjutant.Core.Providers.Dav;

internal sealed record SeriesEnd(string Subject, string FirstRemovedUtc, string Updated)
{
    // Change only the VEVENT rule. Re-serializing the whole resource can alter embedded
    // VTIMEZONE rules, participant parameters, alarms and vendor-specific fields.
    internal static SeriesEnd Prepare(string body, string key, DateTime now)
    {
        if (!IcalMapper.TryParseRecurrenceKey(key, out var first, out var dateOnly) ||
            dateOnly || first <= now || first > now.AddYears(2))
            throw new ProviderOperationException("Choose the next future timed occurrence.");
        var calendar = IcalMapper.LoadCalendar(body);
        var evt = calendar?.Events.SingleOrDefault();
        if (evt?.DtStart is null || evt.IsAllDay || evt.DtStart.AsUtc >= now ||
            evt.RecurrenceId != null || evt.RecurrenceRules.Count != 1 || evt.RecurrenceDates.Count != 0 ||
            string.IsNullOrWhiteSpace(evt.Summary) || string.IsNullOrEmpty(evt.Uid))
            throw new ProviderOperationException("Expected one ongoing timed series without overrides.");

        var lines = body.Split('\n');
        var start = Array.FindIndex(lines, l => l.TrimEnd() == "BEGIN:VEVENT");
        var end = Array.FindIndex(lines, l => l.TrimEnd() == "END:VEVENT");
        if (start < 0 || end <= start || lines.Any(l => l.StartsWith("METHOD", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderOperationException("Unsupported calendar object.");
        var index = Enumerable.Range(start + 1, end - start - 1)
            .Single(i => lines[i].StartsWith("RRULE:", StringComparison.Ordinal));
        var dt = lines[start..end].Single(l => l.StartsWith("DTSTART", StringComparison.Ordinal));
        if ((!dt.Contains(";TZID=") && !dt.TrimEnd().EndsWith('Z')) ||
            lines[index + 1].StartsWith(' ') || lines[index + 1].StartsWith('\t') ||
            lines[start..end].Any(l => l.StartsWith("RDATE", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderOperationException("Unsupported start time or recurrence format.");

        var rule = lines[index].TrimEnd('\r')[6..].Split(';')
            .Where(s => !s.StartsWith("COUNT=", StringComparison.OrdinalIgnoreCase) &&
                        !s.StartsWith("UNTIL=", StringComparison.OrdinalIgnoreCase));
        var until = first.AddSeconds(-1).ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        lines[index] = "RRULE:" + string.Join(';', rule) + ";UNTIL=" + until +
            (lines[index].EndsWith('\r') ? "\r" : "");
        var updated = string.Join('\n', lines);

        // A stale selection, an unsupported recurrence or any change to history must fail closed.
        DateTime[] Starts(string ics) => IcalMapper.Expand(IcalMapper.LoadCalendar(ics)!,
                evt.DtStart.AsUtc.AddDays(-1), first.AddDays(2))
            .Select(x => x.Occurrence!.Period.StartTime.AsUtc).Order().ToArray();
        var before = Starts(body);
        var retained = before.Where(t => t <= now).ToArray();
        if (retained.Length == 0 || before.FirstOrDefault(t => t > now) != first ||
            !retained.SequenceEqual(Starts(updated)))
            throw new ProviderOperationException("Select the first future occurrence and verify the series.");
        return new(evt.Summary, key, updated);
    }
}
