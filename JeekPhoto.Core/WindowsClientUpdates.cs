using System.Security.Cryptography;
using System.Text.Json;

namespace JeekPhoto.Core;

/// <summary>
/// Serves the standalone PC client (JeekPhotoViewer) to other computers, for download and
/// self-update, from the deployment's Windows folder: the zipped self-contained app plus
/// JeekPhotoViewer.json with its version code. Build.cmd puts both there.
/// </summary>
public sealed class WindowsClientUpdates(string directory)
{
    public const string ZipName = "JeekPhotoViewer.zip";

    private readonly Lock _gate = new();
    private (DateTime MetaStamp, DateTime ZipStamp, long ZipLength, AppRelease? Release) _cached;

    public string Directory { get; } = directory;

    public string ZipPath => Path.Combine(Directory, ZipName);

    public string MetadataPath => Path.Combine(Directory, "JeekPhotoViewer.json");

    /// <summary>The offered release, or null when none is deployed.</summary>
    public (AppRelease Release, string ZipPath)? Current()
    {
        if (!File.Exists(MetadataPath) || !File.Exists(ZipPath))
            return null;
        var metaStamp = File.GetLastWriteTimeUtc(MetadataPath);
        var zipInfo = new FileInfo(ZipPath);
        var zipStamp = zipInfo.LastWriteTimeUtc;
        var zipLength = zipInfo.Length;
        lock (_gate)
        {
            if (_cached.MetaStamp == metaStamp && _cached.ZipStamp == zipStamp && _cached.ZipLength == zipLength
                && _cached.Release is { } cached)
                return (cached, ZipPath);
        }

        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(MetadataPath));
            var versionCode = json.RootElement.GetProperty("versionCode").GetInt64();
            string sha256;
            using (var stream = File.OpenRead(ZipPath))
                sha256 = Convert.ToHexString(SHA256.HashData(stream));
            var release = new AppRelease("JeekPhotoViewer", versionCode, versionCode.ToString(), zipLength, sha256);
            lock (_gate)
                _cached = (metaStamp, zipStamp, zipLength, release);
            return (release, ZipPath);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
