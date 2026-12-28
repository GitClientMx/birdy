using System.Globalization;
using System.Windows.Data;
using birdy.Core;

namespace birdy;

/// <summary>The text of a day in the calendar, for the tooltip and for a screen reader.</summary>
public sealed class CalendarDayName : IValueConverter
{
    public static CalendarDayName Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is CalendarDay day
            ? $"{day.Date.ToString("dddd d MMMM", CultureInfo.GetCultureInfo("nl-NL"))}: "
                + (day.Count == 0 ? "geen opnames" : day.Count == 1 ? "1 opname" : $"{day.Count} opnames")
            : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
