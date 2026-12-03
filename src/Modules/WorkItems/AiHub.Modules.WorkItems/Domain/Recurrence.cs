using System.Globalization;

namespace AiHub.Modules.WorkItems.Domain;

/// <summary>
/// The subset of RFC 5545 RRULE the calendar needs: FREQ (DAILY, WEEKLY, MONTHLY, YEARLY), INTERVAL, BYDAY, BYMONTHDAY, COUNT, UNTIL.
/// Occurrences are computed in UTC from the schedule's start.
/// </summary>
internal sealed class Recurrence
{
    private const int MaxSteps = 20000;

    private Recurrence(string freq, int interval, IReadOnlyList<DayOfWeek> days, IReadOnlyList<int> monthDays, int? count, DateTimeOffset? until)
    {
        Freq = freq;
        Interval = interval;
        Days = days;
        MonthDays = monthDays;
        Count = count;
        Until = until;
    }

    public string Freq { get; }
    public int Interval { get; }
    public IReadOnlyList<DayOfWeek> Days { get; }
    public IReadOnlyList<int> MonthDays { get; }
    public int? Count { get; }
    public DateTimeOffset? Until { get; }

    public static bool TryParse(string? rule, out Recurrence recurrence)
    {
        recurrence = null!;
        if (string.IsNullOrWhiteSpace(rule))
        {
            return false;
        }

        var text = rule.Trim();
        if (text.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
        {
            text = text[6..];
        }

        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2 || !parts.TryAdd(pair[0].Trim(), pair[1].Trim()))
            {
                return false;
            }
        }

        if (!parts.TryGetValue("FREQ", out var freq) || freq.ToUpperInvariant() is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY"))
        {
            return false;
        }

        var interval = 1;
        if (parts.TryGetValue("INTERVAL", out var intervalText) && (!int.TryParse(intervalText, CultureInfo.InvariantCulture, out interval) || interval < 1))
        {
            return false;
        }

        int? count = null;
        if (parts.TryGetValue("COUNT", out var countText))
        {
            if (!int.TryParse(countText, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
            {
                return false;
            }

            count = parsed;
        }

        DateTimeOffset? until = null;
        if (parts.TryGetValue("UNTIL", out var untilText))
        {
            if (!TryParseUntil(untilText, out var parsedUntil))
            {
                return false;
            }

            until = parsedUntil;
        }

        var days = new List<DayOfWeek>();
        if (parts.TryGetValue("BYDAY", out var dayText))
        {
            foreach (var token in dayText.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var code = token.Trim().ToUpperInvariant();
                code = code.Length > 2 ? code[^2..] : code;
                DayOfWeek? day = code switch
                {
                    "MO" => DayOfWeek.Monday, "TU" => DayOfWeek.Tuesday, "WE" => DayOfWeek.Wednesday, "TH" => DayOfWeek.Thursday,
                    "FR" => DayOfWeek.Friday, "SA" => DayOfWeek.Saturday, "SU" => DayOfWeek.Sunday, _ => null,
                };
                if (day is null)
                {
                    return false;
                }

                days.Add(day.Value);
            }
        }

        var monthDays = new List<int>();
        if (parts.TryGetValue("BYMONTHDAY", out var monthDayText))
        {
            foreach (var token in monthDayText.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(token, CultureInfo.InvariantCulture, out var monthDay) || monthDay is < 1 or > 31)
                {
                    return false;
                }

                monthDays.Add(monthDay);
            }
        }

        recurrence = new Recurrence(freq.ToUpperInvariant(), interval, days, monthDays.Order().ToList(), count, until);
        return true;
    }

    /// <summary>The first occurrence strictly after <paramref name="after"/>, or null when the rule has ended.</summary>
    public DateTimeOffset? NextAfter(DateTimeOffset start, DateTimeOffset after) =>
        Occurrences(start).Where(x => x > after).Cast<DateTimeOffset?>().FirstOrDefault();

    public IEnumerable<DateTimeOffset> Occurrences(DateTimeOffset start)
    {
        var emitted = 0;
        foreach (var occurrence in Candidates(start.ToUniversalTime()))
        {
            if (Until is { } until && occurrence > until)
            {
                yield break;
            }

            yield return occurrence;
            if (Count is { } count && ++emitted >= count)
            {
                yield break;
            }
        }
    }

    private IEnumerable<DateTimeOffset> Candidates(DateTimeOffset start)
    {
        var time = start.TimeOfDay;
        for (var step = 0; step < MaxSteps; step++)
        {
            switch (Freq)
            {
                case "DAILY":
                    yield return start.AddDays((long)step * Interval);
                    break;
                case "WEEKLY":
                    var weekStart = start.Date.AddDays(-(((int)start.DayOfWeek + 6) % 7)).AddDays(7L * step * Interval);
                    var days = Days.Count > 0 ? Days : [start.DayOfWeek];
                    foreach (var day in days.OrderBy(d => ((int)d + 6) % 7))
                    {
                        var candidate = new DateTimeOffset(weekStart.AddDays(((int)day + 6) % 7), TimeSpan.Zero).Add(time);
                        if (candidate >= start)
                        {
                            yield return candidate;
                        }
                    }

                    break;
                case "MONTHLY":
                    var month = new DateTime(start.Year, start.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(step * Interval);
                    foreach (var monthDay in MonthDays.Count > 0 ? MonthDays : [start.Day])
                    {
                        if (monthDay <= DateTime.DaysInMonth(month.Year, month.Month))
                        {
                            var candidate = new DateTimeOffset(month.Year, month.Month, monthDay, 0, 0, 0, TimeSpan.Zero).Add(time);
                            if (candidate >= start)
                            {
                                yield return candidate;
                            }
                        }
                    }

                    break;
                default:
                    var year = start.Year + (step * Interval);
                    if (start.Day <= DateTime.DaysInMonth(year, start.Month))
                    {
                        yield return new DateTimeOffset(year, start.Month, start.Day, 0, 0, 0, TimeSpan.Zero).Add(time);
                    }

                    break;
            }
        }
    }

    private static bool TryParseUntil(string text, out DateTimeOffset value)
    {
        string[] formats = ["yyyyMMdd'T'HHmmss'Z'", "yyyyMMdd'T'HHmmss", "yyyyMMdd"];
        if (DateTimeOffset.TryParseExact(text, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value))
        {
            // A date-only UNTIL includes that whole day.
            if (text.Length == 8)
            {
                value = value.AddDays(1).AddTicks(-1);
            }

            return true;
        }

        return false;
    }
}

internal sealed record ScheduleData(DateTimeOffset StartsAt, int? DurationMinutes, string? Recurrence, bool AutoStart);

internal static class ScheduleMath
{
    /// <summary>A start this close in the past still counts as "now" (a card scheduled for the current minute).</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    /// <summary>The next time the schedule fires at or after <paramref name="now"/>, or null when nothing is left.</summary>
    public static DateTimeOffset? NextRun(ScheduleData schedule, DateTimeOffset now)
    {
        if (!Recurrence.TryParse(schedule.Recurrence, out var rule))
        {
            return schedule.StartsAt >= now - Grace ? schedule.StartsAt : null;
        }

        return rule.Occurrences(schedule.StartsAt).Where(x => x >= now - Grace).Cast<DateTimeOffset?>().FirstOrDefault();
    }

    /// <summary>The occurrence after <paramref name="firedAt"/> (a recurring schedule moves on to its next occurrence).</summary>
    public static DateTimeOffset? NextAfter(ScheduleData schedule, DateTimeOffset firedAt) =>
        Recurrence.TryParse(schedule.Recurrence, out var rule) ? rule.NextAfter(schedule.StartsAt, firedAt) : null;

    /// <summary>Only a schedule with <c>auto_start</c> on an agent-assigned item starts anything by itself.</summary>
    public static bool ShouldAutoStart(string? assigneeType, ScheduleData? schedule) =>
        schedule is { AutoStart: true } && Assignees.IsAgent(assigneeType);
}
