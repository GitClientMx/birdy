using birdy.Core;

namespace birdy.Tests;

public class CalendarDayTests
{
    [Theory]
    [InlineData(2026, 12, 35, 1)] // Starts on Tuesday.
    [InlineData(2027, 2, 28, 0)] // Exactly four weeks from Monday.
    [InlineData(2026, 11, 42, 6)] // Starts on Sunday, so it needs six weeks.
    public void ShowsWholeWeeksFromMonday(int year, int month, int days, int before)
    {
        var result = CalendarDay.GetMonth(new DateOnly(year, month, 15), new Dictionary<DateOnly, int>());

        Assert.Equal(days, result.Count);
        Assert.Equal(DayOfWeek.Monday, result[0].Date.DayOfWeek);
        Assert.Equal(before, result.TakeWhile(day => !day.IsInMonth).Count());
        Assert.Equal(DateTime.DaysInMonth(year, month), result.Count(day => day.IsInMonth));
    }

    [Fact]
    public void CountsOnlyDaysOfTheMonth()
    {
        var counts = new Dictionary<DateOnly, int> { [new(2026, 11, 30)] = 4, [new(2026, 12, 1)] = 6 };

        var result = CalendarDay.GetMonth(new DateOnly(2026, 12, 1), counts);

        Assert.Equal(new CalendarDay(new(2026, 11, 30), IsInMonth: false, Count: 0), result[0]);
        Assert.Equal(new CalendarDay(new(2026, 12, 1), IsInMonth: true, Count: 6), result[1]);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(5, 1)]
    [InlineData(6, 2)]
    [InlineData(15, 2)]
    [InlineData(16, 3)]
    public void HasALevelForTheColor(int count, int level) =>
        Assert.Equal(level, new CalendarDay(new(2026, 12, 1), IsInMonth: true, count).Level);
}
