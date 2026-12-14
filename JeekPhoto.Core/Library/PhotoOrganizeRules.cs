using System.Globalization;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Core.Library;

/// <summary>Describes one synced phone photo migrated into the main library so AI data moves in place without re-scanning.</summary>
public sealed record AiMediaMigration(
    long OldMediaId,
    long NewMediaId,
    string OldFacePath,
    string NewRelPath,
    long NewThumbStamp,
    int NewImageRev);

/// <summary>
/// Rules for the default organize directory setting and resolving target library folders when
/// organizing synced phone photos from desktop, matching the mobile Year/MMDD archive convention.
/// </summary>
public static class PhotoOrganizeRules
{
    /// <summary>Stored value indicating the user explicitly selected the photo library root as the default organize base.</summary>
    public const string LibraryRootToken = ".";

    /// <summary>
    /// Validates and normalizes the default organize directory setting.
    /// Empty/whitespace clears the setting (not configured); "." or "/" represents the photo library root;
    /// any other value must be a valid relative path inside the photo library.
    /// </summary>
    public static string NormalizeDefaultDirectory(string? raw)
    {
        var trimmed = raw?.Trim() ?? "";
        if (trimmed.Length == 0)
            return "";
        if (trimmed is "." or "/" or "\\")
            return LibraryRootToken;

        var normalized = LibraryManager.NormalizeRelativeFolderPath(trimmed).Replace('\\', '/');
        return normalized.Length == 0 ? LibraryRootToken : normalized;
    }

    public static bool IsConfigured(string? raw) => NormalizeDefaultDirectory(raw).Length > 0;

    public static string DescribeDefaultDirectory(string? raw)
    {
        var normalized = NormalizeDefaultDirectory(raw);
        return normalized switch
        {
            "" => "未指定",
            LibraryRootToken => "照片库根目录（按 年份/日期 归档）",
            _ => normalized,
        };
    }

    public static PhoneOrganizeConfigResponse BuildConfigResponse(string? raw)
    {
        var normalized = NormalizeDefaultDirectory(raw);
        return new PhoneOrganizeConfigResponse(
            Configured: normalized.Length > 0,
            DefaultDirectory: normalized,
            DisplayPath: DescribeDefaultDirectory(normalized));
    }

    /// <summary>
    /// Picks the existing subfolder to reuse for a single day prefix (MMDD), matching mobile's
    /// auto-selection rule (prefers non-range folders over MMDD~... range folders).
    /// </summary>
    public static string? SelectAutoExistingFolder(string mmddPrefix, IReadOnlyList<string> existingFolders)
    {
        if (mmddPrefix.Length != 4 || existingFolders.Count == 0)
            return null;
        var rangeStart = mmddPrefix + "~";
        return existingFolders.FirstOrDefault(f => !f.StartsWith(rangeStart, StringComparison.OrdinalIgnoreCase))
            ?? existingFolders[0];
    }

    /// <summary>
    /// Resolves the destination relative folder path (slash-separated, inside <paramref name="photoLibraryRoot"/>)
    /// for a photo taken at <paramref name="takenAt"/> under <paramref name="defaultDirectory"/>.
    /// </summary>
    public static string ResolveTargetRelativePath(string photoLibraryRoot, string defaultDirectory, string? takenAt, DateOnly? fallbackToday = null)
    {
        var normalized = NormalizeDefaultDirectory(defaultDirectory);
        if (normalized.Length == 0)
            throw new InvalidOperationException("尚未指定默认整理目录，请先设置默认整理目录。");

        var date = ParseTakenDate(takenAt) ?? fallbackToday ?? DateOnly.FromDateTime(DateTime.Now);
        var year = date.Year.ToString("D4", CultureInfo.InvariantCulture);
        var mmdd = $"{date.Month:D2}{date.Day:D2}";

        // 1. Library root: identical to mobile Year/MMDD (reusing an existing same-day folder when present).
        if (normalized == LibraryRootToken)
        {
            var matched = FindExistingDayFolder(photoLibraryRoot, year, mmdd);
            return $"{year}/{matched ?? mmdd}";
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var lastSegment = segments[^1];
        int? parentYear = segments.Length >= 2 ? FolderNameParser.YearOf(segments[^2]) : null;

        // 2. User picked a specific year directory (e.g. "2026" or "Family/2026"): place MMDD directly inside it.
        if (FolderNameParser.YearOf(lastSegment) is { } configuredYear)
        {
            var baseDir = Path.Combine(photoLibraryRoot, normalized.Replace('/', Path.DirectorySeparatorChar));
            var matched = FindExistingDayFolderInYearDir(baseDir, configuredYear, mmdd);
            return $"{normalized}/{matched ?? mmdd}";
        }

        // 3. User picked a specific dated album directory (e.g. "2026/0808.川西" or "2026/2026.08.生活"): place directly inside it.
        var (parsedDate, _) = FolderNameParser.Parse(lastSegment, parentYear);
        if (parsedDate.Precision >= DatePrecision.Month)
            return normalized;

        // 4. General folder inside the library (e.g. "手机整理"): archive into <dir>/<YYYY>/<existing-or-MMDD>.
        var folderBase = Path.Combine(photoLibraryRoot, normalized.Replace('/', Path.DirectorySeparatorChar));
        var subMatched = FindExistingDayFolder(folderBase, year, mmdd);
        return $"{normalized}/{year}/{subMatched ?? mmdd}";
    }

    private static DateOnly? ParseTakenDate(string? takenAt)
    {
        if (string.IsNullOrWhiteSpace(takenAt) || takenAt.Length < 10)
            return null;
        return DateOnly.TryParseExact(takenAt.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
    }

    private static string? FindExistingDayFolder(string baseRoot, string year, string mmdd)
    {
        try
        {
            if (!Directory.Exists(baseRoot))
                return null;
            var response = PhotoImporter.ListExistingFolders(baseRoot, year, mmdd);
            return SelectAutoExistingFolder(mmdd, response.ExistingFolders);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? FindExistingDayFolderInYearDir(string yearDir, int year, string mmdd)
    {
        try
        {
            if (!Directory.Exists(yearDir))
                return null;
            var month = int.Parse(mmdd.AsSpan(0, 2), CultureInfo.InvariantCulture);
            var day = int.Parse(mmdd.AsSpan(2, 2), CultureInfo.InvariantCulture);
            var names = new DirectoryInfo(yearDir)
                .EnumerateDirectories()
                .Where(d => !MediaTypes.IsIgnoredDirectory(d.Name) && !d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Select(d => d.Name)
                .Where(name =>
                {
                    if (name.StartsWith(mmdd, StringComparison.OrdinalIgnoreCase) && (name.Length == 4 || !char.IsDigit(name[4])))
                        return true;
                    var (parsed, _) = FolderNameParser.Parse(name, year);
                    return parsed.Precision == DatePrecision.Day && parsed.Year == year && parsed.Month == month && parsed.Day == day;
                })
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return SelectAutoExistingFolder(mmdd, names);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
