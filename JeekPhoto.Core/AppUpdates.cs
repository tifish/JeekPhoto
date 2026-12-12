using System.Security.Cryptography;
using System.Text.Json;

namespace JeekPhoto.Core;

/// <summary>
/// Serves the Android app for self-update from the deployment's Android folder: the release APK
/// plus Gradle's output-metadata.json, which carries the application id and version. Build.cmd
/// puts both there.
/// </summary>
public sealed class AppUpdates(string directory)
{
    private readonly object _gate = new();
    private (DateTime Stamp, string? ApkPath, DateTime ApkStamp, long ApkLength, AppRelease? Release) _cached;

    public string Directory { get; } = directory;

    public string MetadataPath => Path.Combine(Directory, "output-metadata.json");

    /// <summary>The offered release, or null when no APK is deployed.</summary>
    public (AppRelease Release, string ApkPath)? Current()
    {
        if (!File.Exists(MetadataPath))
            return null;
        var stamp = File.GetLastWriteTimeUtc(MetadataPath);
        lock (_gate)
        {
            if (_cached.Stamp == stamp
                && _cached.Release is { } cachedRelease
                && _cached.ApkPath is { } cachedPath
                && File.Exists(cachedPath))
            {
                var fi = new FileInfo(cachedPath);
                if (fi.LastWriteTimeUtc == _cached.ApkStamp && fi.Length == _cached.ApkLength)
                    return (cachedRelease, cachedPath);
            }
        }

        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(MetadataPath));
            var root = json.RootElement;
            var element = root.GetProperty("elements")[0];
            var outputFile = element.GetProperty("outputFile").GetString();
            if (string.IsNullOrWhiteSpace(outputFile))
                return null;
            var apkPath = Path.Combine(Directory, outputFile);
            if (!File.Exists(apkPath))
                return null;
            var apkInfo = new FileInfo(apkPath);
            string sha256;
            using (var stream = File.OpenRead(apkPath))
                sha256 = Convert.ToHexString(SHA256.HashData(stream));
            var release = new AppRelease(
                root.GetProperty("applicationId").GetString() ?? "",
                element.GetProperty("versionCode").GetInt64(),
                element.GetProperty("versionName").GetString() ?? "",
                apkInfo.Length,
                sha256);
            lock (_gate)
                _cached = (stamp, apkPath, apkInfo.LastWriteTimeUtc, apkInfo.Length, release);
            return (release, apkPath);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
