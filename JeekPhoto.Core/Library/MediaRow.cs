using System.Globalization;
using Source = JeekPhoto.Core.Library.TakenSource;

namespace JeekPhoto.Core.Library;

/// <summary>One row of the media table as written by the scanner.</summary>
internal sealed class MediaRow
{
    public const string TakenFormat = "yyyy-MM-dd'T'HH:mm:ss";

    public const string UpsertSql = """
        INSERT INTO media(folder_id, rel_path, file_name, format, kind, size, mtime, width, height, orientation,
                          taken_at, taken_source, duration_ms, make, model, lens, f_number, exposure_time, iso,
                          focal_length, latitude, longitude, companion, video_codec, audio_codec, hdr)
        VALUES (@FolderId, @RelPath, @FileName, @Format, @Kind, @Size, @Mtime, @Width, @Height, @Orientation,
                @TakenAt, @TakenSource, @DurationMs, @Make, @Model, @Lens, @FNumber, @ExposureTime, @Iso,
                @FocalLength, @Latitude, @Longitude, @Companion, @VideoCodec, @AudioCodec, @Hdr)
        ON CONFLICT(rel_path) DO UPDATE SET
            folder_id = excluded.folder_id, file_name = excluded.file_name, format = excluded.format,
            kind = excluded.kind, size = excluded.size, mtime = excluded.mtime, width = excluded.width,
            height = excluded.height, orientation = excluded.orientation, taken_at = excluded.taken_at,
            taken_source = excluded.taken_source, duration_ms = excluded.duration_ms, make = excluded.make,
            model = excluded.model, lens = excluded.lens, f_number = excluded.f_number,
            exposure_time = excluded.exposure_time, iso = excluded.iso, focal_length = excluded.focal_length,
            latitude = excluded.latitude, longitude = excluded.longitude, companion = excluded.companion,
            video_codec = excluded.video_codec, audio_codec = excluded.audio_codec,
            thumb_stamp = CASE WHEN media.hdr = excluded.hdr THEN media.thumb_stamp ELSE 0 END,
            hdr = excluded.hdr,
            thumb_error = NULL
        """;

    public long FolderId { get; init; }
    public string RelPath { get; init; } = "";
    public string FileName { get; init; } = "";
    public int Format { get; init; }
    public int Kind { get; init; }
    public long Size { get; init; }
    public long Mtime { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Orientation { get; init; }
    public string TakenAt { get; init; } = "";
    public int TakenSource { get; init; }
    public long DurationMs { get; init; }
    public string? Make { get; init; }
    public string? Model { get; init; }
    public string? Lens { get; init; }
    public double? FNumber { get; init; }
    public string? ExposureTime { get; init; }
    public int? Iso { get; init; }
    public double? FocalLength { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public string? Companion { get; init; }
    public string? VideoCodec { get; init; }
    public string? AudioCodec { get; init; }
    public bool Hdr { get; init; }

    public static MediaRow Create(PhotoLibrary.PendingFile file, MediaInfo info, PartialDate folderDate)
    {
        var fileTime = new DateTime(file.Mtime, DateTimeKind.Utc).ToLocalTime();
        var (taken, source) = ResolveTaken(info, Path.GetFileName(file.RelPath), folderDate, fileTime);
        return new MediaRow
        {
            FolderId = file.FolderId,
            RelPath = file.RelPath,
            FileName = Path.GetFileName(file.RelPath),
            Format = (int)file.Format,
            Kind = (int)MediaTypes.KindOf(file.Format),
            Size = file.Size,
            Mtime = file.Mtime,
            Width = info.Width,
            Height = info.Height,
            Orientation = info.Orientation,
            TakenAt = taken.ToString(TakenFormat, CultureInfo.InvariantCulture),
            TakenSource = (int)source,
            DurationMs = info.DurationMs,
            Make = info.Make,
            Model = info.Model,
            Lens = info.Lens,
            FNumber = info.FNumber,
            ExposureTime = info.ExposureTime,
            Iso = info.Iso,
            FocalLength = info.FocalLength,
            Latitude = info.Latitude,
            Longitude = info.Longitude,
            Companion = file.Companion,
            VideoCodec = info.VideoCodec,
            AudioCodec = info.AudioCodec,
            Hdr = info.Hdr,
        };
    }

    /// <summary>
    /// EXIF shooting time, then EXIF modify time, video creation time, the file name, the folder
    /// name, and finally the file time. A folder date only fixes the day: when the file time
    /// falls inside the folder's period it is the more precise of the two.
    /// </summary>
    internal static (DateTime Taken, Source Source) ResolveTaken(
        MediaInfo info, string fileName, PartialDate folderDate, DateTime fileTime)
    {
        if (info.ExifTaken is { } exifTaken)
            return (exifTaken, Source.ExifOriginal);
        if (info.ExifModified is { } exifModified)
            return (exifModified, Source.ExifModified);
        if (info.VideoCreated is { } videoCreated)
            return (videoCreated, Source.VideoMetadata);
        if (FileNameDateParser.Parse(fileName) is { } fromName)
            return (fromName, Source.FileName);
        if (folderDate.HasValue)
        {
            var inPeriod = folderDate.Precision switch
            {
                DatePrecision.Day => fileTime.Date == folderDate.ToDateTime(),
                DatePrecision.Month => fileTime.Year == folderDate.Year && fileTime.Month == folderDate.Month,
                _ => fileTime.Year == folderDate.Year,
            };
            return inPeriod ? (fileTime, Source.FileTime) : (folderDate.ToDateTime(), Source.Folder);
        }

        return (fileTime, Source.FileTime);
    }
}
