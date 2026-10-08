namespace JeekPhoto.Core.Library;

public enum TakenSource
{
    Unknown = 0,
    ExifOriginal = 1,
    ExifModified = 2,
    VideoMetadata = 3,
    FileName = 4,
    Folder = 5,
    FileTime = 6,
}

/// <summary>Everything read from one file at index time.</summary>
public sealed class MediaInfo
{
    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>EXIF orientation 1-8; Width and Height are already swapped for 5-8.</summary>
    public int Orientation { get; set; } = 1;

    public DateTime? ExifTaken { get; set; }

    public DateTime? ExifModified { get; set; }

    public DateTime? VideoCreated { get; set; }

    public long DurationMs { get; set; }

    /// <summary>ffprobe codec names, e.g. "h264" and "aac"; null for photos or a missing stream.</summary>
    public string? VideoCodec { get; set; }

    public string? AudioCodec { get; set; }

    /// <summary>An Ultra HDR JPEG: an SDR image with a gain map for HDR screens.</summary>
    public bool Hdr { get; set; }

    public string? Make { get; set; }

    public string? Model { get; set; }

    public string? Lens { get; set; }

    public double? FNumber { get; set; }

    public string? ExposureTime { get; set; }

    public int? Iso { get; set; }

    public double? FocalLength { get; set; }

    public double? Latitude { get; set; }

    public double? Longitude { get; set; }

    public string? Error { get; set; }
}
