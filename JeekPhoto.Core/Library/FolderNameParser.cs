using System.Globalization;
using System.Text.RegularExpressions;

namespace JeekPhoto.Core.Library;

public enum DatePrecision
{
    None = 0,
    Year = 1,
    Month = 2,
    Day = 3,
}

/// <summary>A date parsed from a name; Month and Day are 1 when the precision does not cover them.</summary>
public readonly record struct PartialDate(int Year, int Month, int Day, DatePrecision Precision)
{
    public static readonly PartialDate None = new(0, 0, 0, DatePrecision.None);

    public bool HasValue => Precision != DatePrecision.None;

    /// <summary>"2005", "2005-10" or "2005-10-02"; empty without a date.</summary>
    public override string ToString() => Precision switch
    {
        DatePrecision.Year => $"{Year:D4}",
        DatePrecision.Month => $"{Year:D4}-{Month:D2}",
        DatePrecision.Day => $"{Year:D4}-{Month:D2}-{Day:D2}",
        _ => "",
    };

    public DateTime ToDateTime() => new(Year, Math.Max(1, Month), Math.Max(1, Day));
}

/// <summary>
/// Splits album folder names such as "2005.10.02.庙湾", "2011.01.26 伙宫殿年饭", "2004.08.生活",
/// "0808.川西.贡嘎" (year from the parent folder) or "20110126伙宫殿年饭" into a date and a title.
/// </summary>
public static partial class FolderNameParser
{
    private const string Separator = @"[.\-_ ]";

    [GeneratedRegex(@"^(?<y>\d{4})" + Separator + @"(?<m>\d{1,2})" + Separator + @"(?<d>\d{1,2})(?!\d)" + Separator + @"*(?<t>.*)$")]
    private static partial Regex YearMonthDay();

    [GeneratedRegex(@"^(?<y>\d{4})(?<m>\d{2})(?<d>\d{2})(?!\d)" + Separator + @"*(?<t>.*)$")]
    private static partial Regex CompactYearMonthDay();

    [GeneratedRegex(@"^(?<y>\d{4})" + Separator + @"(?<m>\d{1,2})(?!\d)" + Separator + @"*(?<t>.*)$")]
    private static partial Regex YearMonth();

    [GeneratedRegex(@"^(?<y>\d{4})(?<m>\d{2})(?!\d)" + Separator + @"*(?<t>.*)$")]
    private static partial Regex CompactYearMonth();

    [GeneratedRegex(@"^(?<m>\d{2})(?<d>\d{2})(?!\d)" + Separator + @"*(?<t>.*)$")]
    private static partial Regex MonthDay();

    [GeneratedRegex(@"^(?<y>\d{4})(?!\d)" + Separator + @"*(?<t>.*)$")]
    private static partial Regex YearOnly();

    public static (PartialDate Date, string Title) Parse(string name, int? parentYear = null)
    {
        Match match;
        if ((match = YearMonthDay().Match(name)).Success || (match = CompactYearMonthDay().Match(name)).Success)
        {
            var date = Make(Int(match, "y"), Int(match, "m"), Int(match, "d"), DatePrecision.Day);
            if (date.HasValue)
                return (date, TitleOrName(match, name));
        }

        if ((match = YearMonth().Match(name)).Success || (match = CompactYearMonth().Match(name)).Success)
        {
            var date = Make(Int(match, "y"), Int(match, "m"), 1, DatePrecision.Month);
            if (date.HasValue)
                return (date, TitleOrName(match, name));
        }

        if (parentYear is { } year && (match = MonthDay().Match(name)).Success)
        {
            var date = Make(year, Int(match, "m"), Int(match, "d"), DatePrecision.Day);
            if (date.HasValue)
                return (date, TitleOrName(match, name));
        }

        if ((match = YearOnly().Match(name)).Success)
        {
            var date = Make(Int(match, "y"), 1, 1, DatePrecision.Year);
            if (date.HasValue)
                return (date, TitleOrName(match, name));
        }

        return (PartialDate.None, name);
    }

    /// <summary>The year a folder like "2007" stands for, so its "0519.珠海" children can use it.</summary>
    public static int? YearOf(string name) =>
        name.Length == 4 && int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var year) && IsPlausibleYear(year)
            ? year
            : null;

    private static PartialDate Make(int year, int month, int day, DatePrecision precision)
    {
        if (!IsPlausibleYear(year) || month is < 1 or > 12)
            return PartialDate.None;
        if (precision == DatePrecision.Day && (day < 1 || day > DateTime.DaysInMonth(year, month)))
            return PartialDate.None;
        return new PartialDate(year, month, day, precision);
    }

    private static bool IsPlausibleYear(int year) => year is >= 1900 and <= 2100;

    private static int Int(Match match, string group) =>
        int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^~\d{1,8}")]
    private static partial Regex RangeEnd();

    private static string TitleOrName(Match match, string name)
    {
        // "0620~0624寨子": the end of a date range is not part of the title.
        var title = RangeEnd().Replace(match.Groups["t"].Value, "").Trim(' ', '.', '-', '_', '~');
        return title.Length > 0 ? title : name;
    }
}
