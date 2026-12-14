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
/// Resolves destination library folders inside the configured photo directory (PhotoRoot) when
/// organizing synced phone photos from desktop, matching the mobile Year/MMDD[.Location][.Note] convention.
/// </summary>
public static class PhotoOrganizeRules
{
    public const string PhotoRootNotConfiguredMessage = "尚未指定照片目录，请先设置照片目录。";

    /// <summary>
    /// Validates an explicit Year + FolderName target (from the mobile-consistent organize dialog)
    /// and returns its normalized relative path ("YYYY/FolderName") inside the photo directory.
    /// </summary>
    public static string ResolveExplicitTargetRelativePath(string? year, string? folderName)
    {
        var validYear = PhotoImporter.ValidateYear(year);
        var validFolder = PhotoImporter.ValidateFolderName(folderName);
        return $"{validYear}/{validFolder}";
    }

    /// <summary>
    /// Resolves the automatic destination relative folder path ("YYYY/existing-or-MMDD") inside
    /// <paramref name="photoLibraryRoot"/> for one photo taken at <paramref name="takenAt"/>.
    /// Reuses an existing non-range same-day folder when present, matching mobile's auto-selection rule.
    /// </summary>
    public static string ResolveAutoTargetRelativePath(string photoLibraryRoot, string? takenAt, DateOnly? fallbackToday = null)
    {
        if (string.IsNullOrWhiteSpace(photoLibraryRoot) || !Directory.Exists(photoLibraryRoot))
            throw new InvalidOperationException(PhotoRootNotConfiguredMessage);

        var date = PhoneOrganizeNaming.TryParseDatePrefix(takenAt, out var parsed)
            ? parsed
            : fallbackToday ?? DateOnly.FromDateTime(DateTime.Now);
        var year = date.Year.ToString("D4", CultureInfo.InvariantCulture);
        var mmdd = $"{date.Month:D2}{date.Day:D2}";
        var matched = FindExistingDayFolder(photoLibraryRoot, year, mmdd);
        return $"{year}/{matched ?? mmdd}";
    }

    private static string? FindExistingDayFolder(string baseRoot, string year, string mmdd)
    {
        try
        {
            if (!Directory.Exists(baseRoot))
                return null;
            var response = PhotoImporter.ListExistingFolders(baseRoot, year, mmdd);
            return PhoneOrganizeNaming.SelectAutoExistingFolder(mmdd, response.ExistingFolders);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
