namespace birdy.Core;

/// <summary>A day in the calendar, with the number of recordings to show.</summary>
public sealed record CalendarDay(DateOnly Date, bool IsInMonth, int Count)
{
    /// <summary>From 0 (no recordings) to 3 (many), for the color of the day.</summary>
    public int Level => Count switch
    {
        0 => 0,
        <= 5 => 1,
        <= 15 => 2,
        _ => 3,
    };

    /// <summary>The whole weeks, from Monday, that hold the month. Days of other months have no recordings here.</summary>
    public static IReadOnlyList<CalendarDay> GetMonth(DateOnly month, IReadOnlyDictionary<DateOnly, int> counts)
    {
        var first = new DateOnly(month.Year, month.Month, 1);
        var before = ((int)first.DayOfWeek + 6) % 7;
        var length = DateTime.DaysInMonth(month.Year, month.Month);
        var weeks = (before + length + 6) / 7;

        return Enumerable.Range(-before, weeks * 7).Select(offset =>
        {
            var date = first.AddDays(offset);
            var isInMonth = offset >= 0 && offset < length;

            return new CalendarDay(date, isInMonth, isInMonth ? counts.GetValueOrDefault(date) : 0);
        }).ToList();
    }
}
