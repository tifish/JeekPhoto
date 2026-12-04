using System.Security.Cryptography;
using JeekPhoto.Core.Api;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Library;

/// <summary>
/// Imports photos uploaded from a paired phone into the library's Year/DateFolder structure.
/// Every file is streamed to a hidden temporary file, SHA-256 verified, deduplicated against
/// identical existing files (so interrupted moves can safely retry), and moved into place
/// without ever overwriting different content.
/// </summary>
public static class PhotoImporter
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(PhotoImporter));

    /// <summary>Maximum accepted size of a single uploaded photo or video (4 GiB).</summary>
    public const long MaxUploadBytes = 4L * 1024 * 1024 * 1024;

    private const int MaxFolderNameLength = 120;
    private const int MaxFileNameLength = 200;

    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly SemaphoreSlim CommitGate = new(1, 1);

    public static string ValidateYear(string? year)
    {
        var trimmed = year?.Trim() ?? "";
        if (FolderNameParser.YearOf(trimmed) is null)
            throw new ArgumentException("年份必须是 1900 到 2100 之间的四位数字。", nameof(year));
        return trimmed;
    }

    public static string ValidateFolderName(string? folderName)
    {
        var trimmed = folderName?.Trim() ?? "";
        ValidateSegment(trimmed, MaxFolderNameLength, "目录名", nameof(folderName));
        if (MediaTypes.IsIgnoredDirectory(trimmed))
            throw new ArgumentException("目录名不能以 .、$、@ 开头，也不能是系统保留目录。", nameof(folderName));
        return trimmed;
    }

    public static string ValidateFileName(string? fileName)
    {
        var trimmed = fileName?.Trim() ?? "";
        ValidateSegment(trimmed, MaxFileNameLength, "文件名", nameof(fileName));
        if (MediaTypes.IsIgnoredFile(trimmed))
            throw new ArgumentException("文件名不能以 . 或 ~syncthing~ 开头。", nameof(fileName));
        if (!MediaTypes.TryGetFormat(trimmed, out _))
            throw new NotSupportedException($"不支持的文件格式：{Path.GetExtension(trimmed)}");
        return trimmed;
    }

    public static string? NormalizeExpectedSha256(string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
            return null;
        var trimmed = sha256.Trim();
        if (trimmed.Length != 64 || !trimmed.All(Uri.IsHexDigit))
            throw new ArgumentException("SHA-256 校验值格式无效。", nameof(sha256));
        return trimmed.ToUpperInvariant();
    }

    /// <summary>Lists immediate subfolder names under root/year, optionally filtered by date prefix.</summary>
    public static ImportFoldersResponse ListExistingFolders(string root, string year, string? prefix)
    {
        var validYear = ValidateYear(year);
        var yearNumber = FolderNameParser.YearOf(validYear)!.Value;
        var yearPath = ResolvePathInsideRoot(root, validYear);
        if (!Directory.Exists(yearPath))
            return new ImportFoldersResponse(validYear, []);

        var filter = prefix?.Trim();
        var names = new DirectoryInfo(yearPath)
            .EnumerateDirectories()
            .Where(d => !MediaTypes.IsIgnoredDirectory(d.Name) && !d.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .Select(d => d.Name)
            .Where(n => MatchesFolderFilter(n, yearNumber, filter))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new ImportFoldersResponse(validYear, names);
    }

    private static bool MatchesFolderFilter(string folderName, int year, string? filter)
    {
        if (string.IsNullOrEmpty(filter))
            return true;

        if (filter.Length == 4
            && int.TryParse(filter.AsSpan(0, 2), out var month)
            && int.TryParse(filter.AsSpan(2, 2), out var day)
            && month is >= 1 and <= 12
            && day >= 1 && day <= DateTime.DaysInMonth(year, month))
        {
            if (folderName.StartsWith(filter, StringComparison.OrdinalIgnoreCase)
                && (folderName.Length == 4 || !char.IsDigit(folderName[4])))
                return true;

            var (parsedDate, _) = FolderNameParser.Parse(folderName, year);
            return parsedDate.Precision == DatePrecision.Day
                && parsedDate.Year == year
                && parsedDate.Month == month
                && parsedDate.Day == day;
        }

        return folderName.StartsWith(filter, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Tolerance for matching file modification timestamps across Windows NTFS and Android MediaStore/FAT.</summary>
    public const long SyncTimestampToleranceMs = 2_000L;

    public static bool MatchesFileMeta(long sizeA, long mtimeMsA, long sizeB, long mtimeMsB) =>
        sizeA == sizeB && Math.Abs(mtimeMsA - mtimeMsB) <= SyncTimestampToleranceMs;

    /// <summary>
    /// Imports a photo directly from this device's PC sync directory when the exact file
    /// (matching name, size and modification time) is already present on PC, avoiding re-uploading it.
    /// </summary>
    public static async Task<ImportFromSyncResponse> ImportFromSyncAsync(
        string? syncDirectory,
        string importRoot,
        string year,
        string folderName,
        string fileName,
        long expectedSize,
        long expectedLastModifiedMs,
        long? photoLastModifiedMs,
        CancellationToken cancellationToken)
    {
        var validYear = ValidateYear(year);
        var validFolder = ValidateFolderName(folderName);
        var validFile = ValidateFileName(fileName);
        if (expectedSize <= 0 || string.IsNullOrWhiteSpace(syncDirectory) || !Directory.Exists(syncDirectory))
            return new ImportFromSyncResponse(Matched: false);

        var sourcePath = ResolvePathInsideRoot(syncDirectory, validFile);
        if (!File.Exists(sourcePath))
            return new ImportFromSyncResponse(Matched: false);

        var info = new FileInfo(sourcePath);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return new ImportFromSyncResponse(Matched: false);

        var sourceMtimeMs = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        if (!MatchesFileMeta(info.Length, sourceMtimeMs, expectedSize, expectedLastModifiedMs))
            return new ImportFromSyncResponse(Matched: false);

        await using var sourceStream = new FileStream(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        var result = await SavePhotoAsync(
            importRoot,
            validYear,
            validFolder,
            validFile,
            sourceStream,
            expectedSha256: null,
            lastModifiedMs: photoLastModifiedMs ?? sourceMtimeMs,
            cancellationToken);
        Log.ZLogInformation($"Imported phone photo locally from PC sync directory without transfer: {result.RelativePath} ({result.Status}, {result.Size} bytes)");
        return new ImportFromSyncResponse(Matched: true, ImportResult: result);
    }

    public static async Task<ImportPhotoResponse> SavePhotoAsync(
        string root,
        string year,
        string folderName,
        string fileName,
        Stream content,
        string? expectedSha256,
        long? lastModifiedMs,
        CancellationToken cancellationToken)
    {
        var validYear = ValidateYear(year);
        var validFolder = ValidateFolderName(folderName);
        var validFile = ValidateFileName(fileName);
        var expectedHash = NormalizeExpectedSha256(expectedSha256);

        var targetDir = ResolvePathInsideRoot(root, validYear, validFolder);
        Directory.CreateDirectory(targetDir);

        // Hidden dot-prefixed temp file is ignored by both LibraryWatcher and Syncthing.
        var tempPath = Path.Combine(targetDir, $".jeekphoto-upload-{Guid.NewGuid():N}.tmp");
        try
        {
            long size = 0;
            string actualHash;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                File.SetAttributes(tempPath, FileAttributes.Hidden);
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    var read = await content.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                        break;
                    size += read;
                    if (size > MaxUploadBytes)
                        throw new PayloadTooLargeException($"文件大小超过上限（{MaxUploadBytes / (1024 * 1024)} MB）。");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                await output.FlushAsync(cancellationToken);
                actualHash = Convert.ToHexString(hash.GetHashAndReset());
            }

            if (size == 0)
                throw new ArgumentException("上传的文件为空。");
            if (expectedHash is not null && !string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("上传的文件校验不一致，请重试。");

            if (lastModifiedMs is { } ms)
            {
                var minMs = DateTimeOffset.UnixEpoch.ToUnixTimeMilliseconds();
                var maxMs = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds();
                if (ms > minMs && ms <= maxMs)
                    File.SetLastWriteTimeUtc(tempPath, DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime);
            }

            await CommitGate.WaitAsync(cancellationToken);
            try
            {
                var (finalName, status) = await CommitFileAsync(targetDir, tempPath, validFile, size, actualHash, cancellationToken);
                var relPath = $"{validYear}/{validFolder}/{finalName}";
                Log.ZLogInformation($"Imported phone photo to {relPath} ({status}, {size} bytes)");
                return new ImportPhotoResponse(relPath, validYear, validFolder, finalName, status, size, actualHash);
            }
            finally
            {
                CommitGate.Release();
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch { /* best effort cleanup */ }
            }
        }
    }

    private static async Task<(string FileName, ImportPhotoStatus Status)> CommitFileAsync(
        string targetDir,
        string tempPath,
        string desiredName,
        long size,
        string actualHash,
        CancellationToken cancellationToken)
    {
        var stem = Path.GetFileNameWithoutExtension(desiredName);
        var ext = Path.GetExtension(desiredName);

        for (var attempt = 1; attempt <= 9999; attempt++)
        {
            var candidateName = attempt == 1 ? desiredName : $"{stem}_{attempt}{ext}";
            var candidatePath = Path.Combine(targetDir, candidateName);
            if (!File.Exists(candidatePath))
            {
                File.SetAttributes(tempPath, FileAttributes.Normal);
                File.Move(tempPath, candidatePath, overwrite: false);
                return (candidateName, attempt == 1 ? ImportPhotoStatus.Saved : ImportPhotoStatus.Renamed);
            }

            // Same size and identical content means this file is already safely stored (e.g., retry).
            if (new FileInfo(candidatePath).Length == size)
            {
                var existingHash = await ComputeSha256Async(candidatePath, cancellationToken);
                if (string.Equals(existingHash, actualHash, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(tempPath);
                    return (candidateName, ImportPhotoStatus.Duplicate);
                }
            }
        }

        throw new IOException("目标目录中存在过多同名文件，无法保存。");
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    public static string ResolvePathInsideRoot(string root, params string[] segments)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new DirectoryNotFoundException("未配置照片库目录。");
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var combined = fullRoot;
        foreach (var segment in segments)
            combined = Path.Combine(combined, segment);
        var fullTarget = Path.GetFullPath(combined);
        var prefix = fullRoot + Path.DirectorySeparatorChar;
        if (!fullTarget.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("目标路径超出照片库范围。");
        return fullTarget;
    }

    private static void ValidateSegment(string value, int maxLength, string label, string paramName)
    {
        if (value.Length == 0)
            throw new ArgumentException($"{label}不能为空。", paramName);
        if (value.Length > maxLength)
            throw new ArgumentException($"{label}不能超过 {maxLength} 个字符。", paramName);
        if (value is "." or "..")
            throw new ArgumentException($"{label}无效。", paramName);
        if (value.EndsWith('.') || value.EndsWith(' '))
            throw new ArgumentException($"{label}不能以点或空格结尾。", paramName);
        if (value.IndexOfAny(InvalidNameChars) >= 0 || value.Contains('/') || value.Contains('\\') || value.Any(char.IsControl))
            throw new ArgumentException($"{label}包含非法字符。", paramName);

        var baseName = value.Split('.')[0];
        if (ReservedWindowsNames.Contains(baseName))
            throw new ArgumentException($"{label}不能使用系统保留名称。", paramName);
    }

    public sealed class PayloadTooLargeException(string message) : IOException(message);
}
