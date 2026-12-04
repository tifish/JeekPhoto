namespace JeekPhoto.Core.Library;

public enum MediaFormat
{
    Jpeg,
    Png,
    Gif,
    Bmp,
    Webp,
    Heic,
    Raw,
    Mp4,
    Mov,
    Avi,
    Mts,
    Mpg,
    Mkv,
    Webm,
    ThreeGp,
}

/// <summary>The extension whitelist: only these files are indexed.</summary>
public static class MediaTypes
{
    private static readonly Dictionary<string, MediaFormat> Formats = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = MediaFormat.Jpeg,
        [".jpeg"] = MediaFormat.Jpeg,
        [".png"] = MediaFormat.Png,
        [".gif"] = MediaFormat.Gif,
        [".bmp"] = MediaFormat.Bmp,
        [".webp"] = MediaFormat.Webp,
        [".heic"] = MediaFormat.Heic,
        [".heif"] = MediaFormat.Heic,
        [".pef"] = MediaFormat.Raw,
        [".arw"] = MediaFormat.Raw,
        [".cr2"] = MediaFormat.Raw,
        [".dng"] = MediaFormat.Raw,
        [".nef"] = MediaFormat.Raw,
        [".mp4"] = MediaFormat.Mp4,
        [".m4v"] = MediaFormat.Mp4,
        [".mov"] = MediaFormat.Mov,
        [".avi"] = MediaFormat.Avi,
        [".m2ts"] = MediaFormat.Mts,
        [".mts"] = MediaFormat.Mts,
        [".mpg"] = MediaFormat.Mpg,
        [".mpeg"] = MediaFormat.Mpg,
        [".mkv"] = MediaFormat.Mkv,
        [".webm"] = MediaFormat.Webm,
        [".3gp"] = MediaFormat.ThreeGp,
    };

    public static bool TryGetFormat(string path, out MediaFormat format) =>
        Formats.TryGetValue(Path.GetExtension(path), out format);

    public static MediaKind KindOf(MediaFormat format) => format switch
    {
        MediaFormat.Mp4 or MediaFormat.Mov or MediaFormat.Avi or MediaFormat.Mts
            or MediaFormat.Mpg or MediaFormat.Mkv or MediaFormat.Webm or MediaFormat.ThreeGp => MediaKind.Video,
        _ => MediaKind.Photo,
    };

    /// <summary>Phones play these directly; the others are transcoded to H.264 MP4 first.</summary>
    public static bool IsDirectlyPlayable(MediaFormat format) => format is MediaFormat.Mp4 or MediaFormat.Mov;

    /// <summary>
    /// Formats whose original is converted to JPEG before it is sent to the phone: only RAW, sent
    /// as its embedded preview. Phones decode everything else themselves (HEIC from Android 9).
    /// </summary>
    public static bool NeedsConvertedOriginal(MediaFormat format) => format == MediaFormat.Raw;

    /// <summary>Directories never scanned: sync metadata, recycle bins, NAS thumbnails.</summary>
    public static bool IsIgnoredDirectory(string name) =>
        name.StartsWith('.')
        || name.StartsWith('$')
        || name.StartsWith('@')
        || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase);

    /// <summary>Syncthing writes partial files under these names before renaming them into place.</summary>
    public static bool IsIgnoredFile(string name) =>
        name.StartsWith('.')
        || name.StartsWith("~syncthing~", StringComparison.OrdinalIgnoreCase);

    public static string ContentTypeOf(string path) => TryGetFormat(path, out var format) ? format switch
    {
        MediaFormat.Jpeg => "image/jpeg",
        MediaFormat.Png => "image/png",
        MediaFormat.Gif => "image/gif",
        MediaFormat.Bmp => "image/bmp",
        MediaFormat.Webp => "image/webp",
        MediaFormat.Heic => "image/heic",
        MediaFormat.Mp4 => "video/mp4",
        MediaFormat.Mov => "video/quicktime",
        MediaFormat.Avi => "video/x-msvideo",
        MediaFormat.Mts => "video/mp2t",
        MediaFormat.Mpg => "video/mpeg",
        MediaFormat.Mkv => "video/x-matroska",
        MediaFormat.Webm => "video/webm",
        MediaFormat.ThreeGp => "video/3gpp",
        _ => "application/octet-stream",
    } : "application/octet-stream";
}
