using System.Text.Json;
using JeekTools;
using JeekTools.Update;

namespace JeekPhoto.Client;

/// <summary>Metadata persisted alongside an extracted update in the staging directory.</summary>
public sealed class StagedUpdateRecord
{
    public int Version { get; set; }
    public string DisplayVersion { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public string FileName { get; set; } = "";
    public string StagedExePath { get; set; } = "";
    public string SourceName { get; set; } = "";
    public DateTimeOffset StagedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public bool Matches(ReleaseManifest manifest) =>
        Version == manifest.Version
        && Size == manifest.Size
        && string.Equals(Sha256, manifest.Sha256 ?? "", StringComparison.OrdinalIgnoreCase)
        && string.Equals(FileName, manifest.FileName ?? "", StringComparison.Ordinal);

    public bool MatchesRelease(int version, long size, string? sha256) =>
        Version == version
        && Size == size
        && string.Equals(Sha256, sha256 ?? "", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Manages disk-backed validation, reuse, and cleanup of downloaded/staged update packages so
/// background downloads are never duplicated and failed/cancelled downloads leave no orphan temp files.
/// </summary>
public sealed class StagedUpdateStore
{
    public const string MetadataFileName = "staged.json";

    private readonly string _stagingRoot;
    private readonly string _appExeName;

    public StagedUpdateStore(string stagingRoot, string appExeName)
    {
        _stagingRoot = Path.GetFullPath(stagingRoot);
        _appExeName = appExeName;
    }

    public string StagingRoot => _stagingRoot;

    public string MetadataPath => Path.Combine(_stagingRoot, MetadataFileName);

    public bool TryLoadValid(int currentVersion, out StagedUpdateRecord? record)
    {
        record = null;
        if (!File.Exists(MetadataPath))
            return false;

        try
        {
            var json = File.ReadAllText(MetadataPath);
            var parsed = JsonSerializer.Deserialize(json, ClientJsonContext.Default.StagedUpdateRecord);
            if (parsed is null || parsed.Version <= currentVersion || !IsValidExePath(parsed.StagedExePath))
                return false;

            record = parsed;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public bool TryMatchManifest(ReleaseManifest manifest, int currentVersion, out StagedUpdateRecord? record)
    {
        record = null;
        if (!TryLoadValid(currentVersion, out var loaded) || loaded is null)
            return false;
        if (!loaded.Matches(manifest))
            return false;
        record = loaded;
        return true;
    }

    public bool TryMatchRelease(int version, long size, string? sha256, int currentVersion, out StagedUpdateRecord? record)
    {
        record = null;
        if (!TryLoadValid(currentVersion, out var loaded) || loaded is null)
            return false;
        if (!loaded.MatchesRelease(version, size, sha256))
            return false;
        record = loaded;
        return true;
    }

    public StagedUpdateRecord Save(ReleaseManifest manifest, string stagedExePath, string sourceName)
    {
        var record = new StagedUpdateRecord
        {
            Version = manifest.Version,
            DisplayVersion = manifest.DisplayVersion,
            Size = manifest.Size,
            Sha256 = manifest.Sha256 ?? "",
            FileName = manifest.FileName ?? "",
            StagedExePath = Path.GetFullPath(stagedExePath),
            SourceName = sourceName,
            StagedAtUtc = DateTimeOffset.UtcNow,
        };
        Save(record);
        return record;
    }

    public void Save(StagedUpdateRecord record)
    {
        Directory.CreateDirectory(_stagingRoot);
        var json = JsonSerializer.Serialize(record, ClientJsonContext.Default.StagedUpdateRecord);
        SharedDataFile.WriteAllTextAtomic(MetadataPath, json);
        CleanUpTempArchives();
    }

    /// <summary>
    /// Cleans up post-upgrade or invalid staging artifacts on startup. Preserves a valid staged
    /// update newer than <paramref name="currentVersion"/> on non-dev builds so it can be reused.
    /// </summary>
    public void CleanUpOnStartup(int currentVersion, bool isDev, string currentAppDir, Action<string>? cleanUpStaging = null)
    {
        if (!isDev && TryLoadValid(currentVersion, out _))
        {
            CleanUpTempArchives();
            return;
        }

        if (cleanUpStaging is not null)
            cleanUpStaging(currentAppDir);
        else
            SelfUpdateApplier.CleanUpStaging(_stagingRoot, currentAppDir);
    }

    /// <summary>Removes partial downloads, stale archives, and invalid staging metadata after failure/cancel.</summary>
    public void CleanUpIncomplete()
    {
        try
        {
            if (Directory.Exists(_stagingRoot))
                Directory.Delete(_stagingRoot, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CleanUpTempArchives();
            TryDeleteFile(MetadataPath);
        }
    }

    private void CleanUpTempArchives()
    {
        try
        {
            if (!Directory.Exists(_stagingRoot))
                return;
            foreach (var file in Directory.EnumerateFiles(_stagingRoot, "*", SearchOption.TopDirectoryOnly))
            {
                if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private bool IsValidExePath(string? stagedExePath)
    {
        if (string.IsNullOrWhiteSpace(stagedExePath))
            return false;
        try
        {
            var fullExe = Path.GetFullPath(stagedExePath);
            var rootPrefix = _stagingRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullExe.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(fullExe), _appExeName, StringComparison.OrdinalIgnoreCase)
                && File.Exists(fullExe);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
