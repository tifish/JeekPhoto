using System.Globalization;

namespace JeekPhoto.Client.Models;

/// <summary>Dates, durations and sizes localized for the active language.</summary>
public static class Format
{
    /// <summary>"2026-08-08T10:11:12" → "2026年8月8日 10:11" (zh) or "Aug 8, 2026 10:11" (en).</summary>
    public static string Taken(string takenAt)
    {
        if (takenAt.Length < 10)
            return takenAt;
        var time = takenAt.Length >= 16 ? " " + takenAt[11..16] : "";
        if (AppLocalization.IsChinese)
            return $"{takenAt[..4]}年{takenAt[5..7].TrimStart('0')}月{takenAt[8..10].TrimStart('0')}日{time}";
        if (DateTime.TryParseExact(takenAt[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return dt.ToString("MMM d, yyyy", CultureInfo.InvariantCulture) + time;
        return takenAt[..10] + time;
    }

    /// <summary>"2026-08-12" → "8月12日 周三" (zh) or "Wed, Aug 12" (en), with year when not this year.</summary>
    public static string Day(string day)
    {
        if (!DateTime.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return day;
        if (AppLocalization.IsChinese)
        {
            var weekday = "日一二三四五六"[(int)date.DayOfWeek];
            var year = date.Year == DateTime.Today.Year ? "" : $"{date.Year}年";
            return $"{year}{date.Month}月{date.Day}日 周{weekday}";
        }

        return date.Year == DateTime.Today.Year
            ? date.ToString("ddd, MMM d", CultureInfo.InvariantCulture)
            : date.ToString("ddd, MMM d, yyyy", CultureInfo.InvariantCulture);
    }

    /// <summary>"2026-08" → "2026年8月" (zh) or "Aug 2026" (en).</summary>
    public static string Month(string month)
    {
        if (month.Length < 7)
            return month;
        if (AppLocalization.IsChinese)
            return $"{month[..4]}年{month[5..7].TrimStart('0')}月";
        if (DateTime.TryParseExact(month[..7], "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return dt.ToString("MMM yyyy", CultureInfo.InvariantCulture);
        return month;
    }

    /// <summary>Folder date "2005", "2005-10" or "2005-10-02".</summary>
    public static string FolderDate(string date) => date.Length switch
    {
        4 => AppLocalization.IsChinese ? date + "年" : date,
        7 => Month(date),
        10 => Taken(date),
        _ => "",
    };

    public static string Duration(long milliseconds)
    {
        var seconds = milliseconds / 1000;
        return seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:D2}:{seconds % 60:D2}" : $"{seconds / 60}:{seconds % 60:D2}";
    }

    public static string Bytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F1} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F1} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):F0} KB",
        _ => $"{bytes} B",
    };
}
