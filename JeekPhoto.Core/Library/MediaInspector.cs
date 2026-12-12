using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ImageMagick;
using JeekTools;
using MetadataExtractor;
using MetadataExtractor.Formats.Bmp;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Gif;
using MetadataExtractor.Formats.Jpeg;
using MetadataExtractor.Formats.Png;
using MetadataExtractor.Formats.WebP;
using Microsoft.Extensions.Logging;
using ZLogger;
using Directory = MetadataExtractor.Directory;

namespace JeekPhoto.Core.Library;

/// <summary>
/// Reads dimensions, shooting time and camera data. MetadataExtractor covers JPEG, PNG and
/// RAW; it cannot read the EXIF of these phones' HEIC files, so HEIC goes through ImageMagick;
/// videos go through ffprobe.
/// </summary>
public sealed class MediaInspector(FfmpegTools ffmpeg)
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(MediaInspector));

    public MediaInfo Inspect(string path, MediaFormat format)
    {
        try
        {
            return format switch
            {
                MediaFormat.Heic => InspectWithMagick(path),
                _ when MediaTypes.KindOf(format) == MediaKind.Video => InspectVideo(path),
                _ => InspectWithMetadataExtractor(path, format),
            };
        }
        catch (Exception ex)
        {
            Log.ZLogWarning($"Could not read metadata of {path}: {ex.Message}");
            return new MediaInfo { Error = ex.Message };
        }
    }

    private static MediaInfo InspectWithMetadataExtractor(string path, MediaFormat format)
    {
        var directories = ImageMetadataReader.ReadMetadata(path);
        var info = new MediaInfo();
        var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
        var subIfds = directories.OfType<ExifSubIfdDirectory>().ToList();

        // Detect by content: some ".jpg" files are really PNG (WeChat exports).
        (info.Width, info.Height) = format == MediaFormat.Raw ? LargestExifSize(directories) : HeaderSize(directories);
        if (info.Width == 0)
            (info.Width, info.Height) = LargestExifSize(directories);

        if (ifd0 is not null)
        {
            if (ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out var orientation) && orientation is >= 1 and <= 8)
                info.Orientation = orientation;
            info.ExifModified = ExifDate(ifd0, ExifDirectoryBase.TagDateTime);
            info.Make = Text(ifd0, ExifDirectoryBase.TagMake);
            info.Model = Text(ifd0, ExifDirectoryBase.TagModel);
        }

        // RAW files carry several SubIFDs (ARW keeps the shooting time in the second one).
        foreach (var sub in subIfds)
        {
            info.ExifTaken ??= ExifDate(sub, ExifDirectoryBase.TagDateTimeOriginal) ?? ExifDate(sub, ExifDirectoryBase.TagDateTimeDigitized);
            info.Lens ??= Text(sub, ExifDirectoryBase.TagLensModel);
            if (info.FNumber is null && sub.TryGetDouble(ExifDirectoryBase.TagFNumber, out var fNumber) && double.IsFinite(fNumber) && fNumber > 0)
                info.FNumber = Math.Round(fNumber, 1);
            info.ExposureTime ??= ExposureText(sub);
            if (info.Iso is null && sub.TryGetInt32(ExifDirectoryBase.TagIsoEquivalent, out var iso) && iso > 0)
                info.Iso = iso;
            if (info.FocalLength is null && sub.TryGetDouble(ExifDirectoryBase.TagFocalLength, out var focal) && double.IsFinite(focal) && focal > 0)
                info.FocalLength = Math.Round(focal, 1);
        }

        if (directories.OfType<GpsDirectory>().FirstOrDefault()?.GetGeoLocation() is { IsZero: false } location
            && double.IsFinite(location.Latitude) && double.IsFinite(location.Longitude))
        {
            info.Latitude = location.Latitude;
            info.Longitude = location.Longitude;
        }

        if (format == MediaFormat.Jpeg)
            info.Hdr = Imaging.UltraHdr.IsUltraHdrJpeg(path);
        ApplyOrientation(info);
        return info;
    }

    private static MediaInfo InspectWithMagick(string path)
    {
        using var image = new MagickImage();
        image.Ping(path);
        var info = new MediaInfo { Width = (int)image.Width, Height = (int)image.Height };
        if (image.GetExifProfile() is { } exif)
        {
            if (exif.GetValue(ExifTag.Orientation)?.Value is { } orientation && (int)orientation is >= 1 and <= 8)
                info.Orientation = (int)orientation;
            info.ExifTaken = ParseExifDate(exif.GetValue(ExifTag.DateTimeOriginal)?.Value)
                             ?? ParseExifDate(exif.GetValue(ExifTag.DateTimeDigitized)?.Value);
            info.ExifModified = ParseExifDate(exif.GetValue(ExifTag.DateTime)?.Value);
            info.Make = Clean(exif.GetValue(ExifTag.Make)?.Value);
            info.Model = Clean(exif.GetValue(ExifTag.Model)?.Value);
            info.Lens = Clean(exif.GetValue(ExifTag.LensModel)?.Value);
            if (exif.GetValue(ExifTag.FNumber)?.Value is { } fNumber && fNumber.ToDouble() is var fVal && double.IsFinite(fVal) && fVal > 0)
                info.FNumber = Math.Round(fVal, 1);
            if (exif.GetValue(ExifTag.ExposureTime)?.Value is { } exposure && exposure.ToDouble() is var expVal && double.IsFinite(expVal) && expVal > 0)
                info.ExposureTime = FormatExposure(expVal);
            if (exif.GetValue(ExifTag.ISOSpeedRatings)?.Value is { Length: > 0 } iso)
                info.Iso = iso[0];
            if (exif.GetValue(ExifTag.FocalLength)?.Value is { } focal && focal.ToDouble() is var focalVal && double.IsFinite(focalVal) && focalVal > 0)
                info.FocalLength = Math.Round(focalVal, 1);
            if (GpsCoordinate(exif.GetValue(ExifTag.GPSLatitude)?.Value, exif.GetValue(ExifTag.GPSLatitudeRef)?.Value) is { } latitude
                && GpsCoordinate(exif.GetValue(ExifTag.GPSLongitude)?.Value, exif.GetValue(ExifTag.GPSLongitudeRef)?.Value) is { } longitude
                && double.IsFinite(latitude) && double.IsFinite(longitude)
                && (latitude != 0 || longitude != 0))
            {
                info.Latitude = latitude;
                info.Longitude = longitude;
            }
        }

        // libheif turns the image by its irot property (and ignores the EXIF tag), so Magick already
        // reports the displayed size; the orientation that counts is the one irot gives.
        try
        {
            info.Orientation = Imaging.HeifOrientation.Read(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
        }

        return info;
    }

    private MediaInfo InspectVideo(string path)
    {
        if (ffmpeg.FfprobePath is not { } ffprobe)
            return new MediaInfo { Error = "ffprobe not found" };

        var start = new ProcessStartInfo(ffprobe)
        {
            ArgumentList = { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", path },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { output.Wait(TimeSpan.FromSeconds(2)); } catch { }
            try { error.Wait(TimeSpan.FromSeconds(2)); } catch { }
            return new MediaInfo { Error = "ffprobe timed out" };
        }

        var stdout = output.Result;
        var stderr = error.Result;
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            return new MediaInfo { Error = string.IsNullOrWhiteSpace(stderr) ? $"ffprobe exited with code {process.ExitCode}" : stderr.Trim() };

        using var json = JsonDocument.Parse(stdout);
        var info = new MediaInfo();
        var root = json.RootElement;
        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var stream in streams.EnumerateArray())
            {
                var codecType = stream.TryGetProperty("codec_type", out var ct) ? ct.GetString() : null;
                if (codecType == "audio")
                {
                    info.AudioCodec ??= stream.TryGetProperty("codec_name", out var audioCodec) ? audioCodec.GetString() : null;
                    continue;
                }

                if (codecType != "video" || IsAttachedPicture(stream) || info.VideoCodec is not null)
                    continue;
                info.VideoCodec = stream.TryGetProperty("codec_name", out var videoCodec) ? videoCodec.GetString() : null;
                info.Width = stream.TryGetProperty("width", out var w) ? w.GetInt32() : 0;
                info.Height = stream.TryGetProperty("height", out var h) ? h.GetInt32() : 0;
                var rotation = VideoRotation(stream);
                if (Math.Abs(rotation) % 180 == 90)
                    (info.Width, info.Height) = (info.Height, info.Width);
                info.VideoCreated ??= CreationTime(stream);
            }
        }

        if (root.TryGetProperty("format", out var format))
        {
            if (format.TryGetProperty("duration", out var duration)
                && double.TryParse(duration.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            {
                info.DurationMs = (long)(seconds * 1000);
            }

            if (format.TryGetProperty("tags", out var tags))
            {
                // iPhone writes the local shooting time with its offset here; prefer it.
                if (Tag(tags, "com.apple.quicktime.creationdate") is { } appleDate
                    && DateTimeOffset.TryParse(appleDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var appleTime))
                {
                    info.VideoCreated = appleTime.DateTime;
                }
                else
                {
                    info.VideoCreated = CreationTime(format) ?? info.VideoCreated;
                }

                info.Make = Tag(tags, "com.apple.quicktime.make") ?? Tag(tags, "com.android.manufacturer");
                info.Model = Tag(tags, "com.apple.quicktime.model") ?? Tag(tags, "com.android.model");
            }
        }

        if (info.VideoCreated is { Year: < 1995 })
            info.VideoCreated = null;
        return info;
    }

    private static bool IsAttachedPicture(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var disposition)
        && disposition.TryGetProperty("attached_pic", out var attached)
        && attached.GetInt32() == 1;

    private static int VideoRotation(JsonElement stream)
    {
        if (stream.TryGetProperty("side_data_list", out var sideData))
        {
            foreach (var entry in sideData.EnumerateArray())
            {
                if (entry.TryGetProperty("rotation", out var rotation))
                {
                    if (rotation.ValueKind == JsonValueKind.Number && rotation.TryGetDouble(out var numeric))
                        return (int)numeric;
                    if (rotation.ValueKind == JsonValueKind.String && double.TryParse(rotation.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                        return (int)parsed;
                }
            }
        }

        return stream.TryGetProperty("tags", out var tags)
               && Tag(tags, "rotate") is { } rotate
               && int.TryParse(rotate, out var degrees)
            ? degrees
            : 0;
    }

    private static DateTime? CreationTime(JsonElement element) =>
        element.TryGetProperty("tags", out var tags)
        && Tag(tags, "creation_time") is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.LocalDateTime
            : null;

    private static string? Tag(JsonElement tags, string name)
    {
        foreach (var property in tags.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return Clean(property.Value.GetString());
        }

        return null;
    }

    private static (int, int) HeaderSize(IReadOnlyList<Directory> directories)
    {
        foreach (var size in new[]
                 {
                     Size(directories.OfType<JpegDirectory>().FirstOrDefault(), JpegDirectory.TagImageWidth, JpegDirectory.TagImageHeight),
                     Size(directories.OfType<PngDirectory>().FirstOrDefault(), PngDirectory.TagImageWidth, PngDirectory.TagImageHeight),
                     Size(directories.OfType<GifHeaderDirectory>().FirstOrDefault(), GifHeaderDirectory.TagImageWidth, GifHeaderDirectory.TagImageHeight),
                     Size(directories.OfType<BmpHeaderDirectory>().FirstOrDefault(), BmpHeaderDirectory.TagImageWidth, BmpHeaderDirectory.TagImageHeight),
                     Size(directories.OfType<WebPDirectory>().FirstOrDefault(), WebPDirectory.TagImageWidth, WebPDirectory.TagImageHeight),
                 })
        {
            if (size.Item1 > 0 && size.Item2 > 0)
                return size;
        }

        return (0, 0);
    }

    private static (int, int) Size(Directory? directory, int widthTag, int heightTag) =>
        directory is not null && directory.TryGetInt32(widthTag, out var width) && directory.TryGetInt32(heightTag, out var height)
            ? (width, height)
            : (0, 0);

    /// <summary>RAW files declare several image sizes (thumbnail, preview, sensor); take the largest.</summary>
    private static (int, int) LargestExifSize(IReadOnlyList<Directory> directories)
    {
        var best = (0, 0);
        foreach (var directory in directories.OfType<ExifDirectoryBase>())
        {
            foreach (var (widthTag, heightTag) in new[]
                     {
                         (ExifDirectoryBase.TagExifImageWidth, ExifDirectoryBase.TagExifImageHeight),
                         (ExifDirectoryBase.TagImageWidth, ExifDirectoryBase.TagImageHeight),
                     })
            {
                var size = Size(directory, widthTag, heightTag);
                if ((long)size.Item1 * size.Item2 > (long)best.Item1 * best.Item2)
                    best = size;
            }
        }

        return best;
    }

    private static void ApplyOrientation(MediaInfo info)
    {
        if (info.Orientation is >= 5 and <= 8)
            (info.Width, info.Height) = (info.Height, info.Width);
    }

    private static DateTime? ExifDate(Directory directory, int tag) =>
        ParseExifDate(directory.GetString(tag));

    internal static DateTime? ParseExifDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        text = text.Trim().TrimEnd('\0');
        foreach (var pattern in new[] { "yyyy:MM:dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss", "yyyy:MM:dd HH:mm", "yyyy:MM:dd" })
        {
            if (DateTime.TryParseExact(text.Length > pattern.Length ? text[..pattern.Length] : text, pattern,
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
            {
                return value.Year is >= 1980 && value <= DateTime.Now.AddDays(1) ? value : null;
            }
        }

        return null;
    }

    private static string? Text(Directory directory, int tag) => Clean(directory.GetString(tag));

    private static string? Clean(string? text)
    {
        text = text?.Trim().TrimEnd('\0').Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static string? ExposureText(Directory directory)
    {
        if (!directory.TryGetRational(ExifDirectoryBase.TagExposureTime, out var rational) || rational.Numerator == 0 || rational.Denominator == 0)
            return null;
        return FormatExposure(rational.ToDouble());
    }

    private static string? FormatExposure(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0)
            return null;
        if (seconds >= 1)
            return $"{seconds:0.#}s";
        var denom = Math.Round(1 / seconds);
        return denom <= 1 ? $"{seconds:0.##}s" : $"1/{denom:0}s";
    }

    private static double? GpsCoordinate(ImageMagick.Rational[]? parts, string? reference)
    {
        if (parts is not { Length: 3 })
            return null;
        var value = parts[0].ToDouble() + parts[1].ToDouble() / 60 + parts[2].ToDouble() / 3600;
        if (!double.IsFinite(value))
            return null;
        return reference is "S" or "W" ? -value : value;
    }
}
