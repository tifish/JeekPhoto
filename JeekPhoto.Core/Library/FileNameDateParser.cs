using System.Globalization;
using System.Text.RegularExpressions;

namespace JeekPhoto.Core.Library;

/// <summary>
/// Shooting time from camera and phone file names, used when EXIF has none:
/// "IMG_20230125_201750", "IMG_2012-12-16_15.26.58", "20180221-115649", "微信图片_20260615163555",
/// "mmexport1588888888888" (Unix milliseconds).
/// </summary>
public static partial class FileNameDateParser
{
    [GeneratedRegex(@"(?<!\d)(?<y>(?:19|20)\d{2})[-_.]?(?<mo>\d{2})[-_.]?(?<d>\d{2})[-_. T]?(?<h>\d{2})[-_.:]?(?<mi>\d{2})[-_.:]?(?<s>\d{2})(?!\d)")]
    private static partial Regex DateTimePattern();

    [GeneratedRegex(@"(?<!\d)(?<y>(?:19|20)\d{2})[-_.]?(?<mo>\d{2})[-_.]?(?<d>\d{2})(?!\d)")]
    private static partial Regex DatePattern();

    [GeneratedRegex(@"(?<!\d)(?<ms>1\d{12})(?!\d)")]
    private static partial Regex UnixMillisPattern();

    public static DateTime? Parse(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);

        var match = DateTimePattern().Match(name);
        if (match.Success && TryCreate(match, withTime: true, out var dateTime))
            return dateTime;

        match = UnixMillisPattern().Match(name);
        if (match.Success)
        {
            var millis = long.Parse(match.Groups["ms"].Value, CultureInfo.InvariantCulture);
            var local = DateTimeOffset.FromUnixTimeMilliseconds(millis).LocalDateTime;
            if (local.Year >= 2001 && local <= DateTime.Now.AddDays(1))
                return local;
        }

        match = DatePattern().Match(name);
        if (match.Success && TryCreate(match, withTime: false, out dateTime))
            return dateTime;

        return null;
    }

    private static bool TryCreate(Match match, bool withTime, out DateTime value)
    {
        value = default;
        int Get(string group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);
        var (year, month, day) = (Get("y"), Get("mo"), Get("d"));
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
            return false;
        var (hour, minute, second) = withTime ? (Get("h"), Get("mi"), Get("s")) : (0, 0, 0);
        if (hour > 23 || minute > 59 || second > 59)
            return false;
        value = new DateTime(year, month, day, hour, minute, second);
        return value <= DateTime.Now.AddDays(1);
    }
}
