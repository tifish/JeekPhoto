using System.Diagnostics;
using ImageMagick;
using JeekPhoto.Core.Library;
using NetVips;
using Image = NetVips.Image;

namespace JeekPhoto.Core.Imaging;

/// <summary>
/// Decodes any indexed format into an upright sRGB image no larger than the preview size, then
/// encodes the preview and the grid thumbnail from it, so every original is decoded once.
/// </summary>
public sealed class ImageRenderer
{
    public const int PreviewSize = 1920;
    public const int ThumbShortSide = 360;
    public const int ThumbLongSide = 1080;

    private readonly FfmpegTools _ffmpeg;

    static ImageRenderer()
    {
        // The operation cache keeps source files open, which would block Syncthing from
        // replacing or deleting them; every image is decoded only once anyway.
        Cache.Max = 0;
        Cache.MaxFiles = 0;
        NetVips.NetVips.Concurrency = 2;
        ResourceLimits.Thread = 2;
    }

    public ImageRenderer(FfmpegTools ffmpeg) => _ffmpeg = ffmpeg;

    /// <summary>
    /// Writes the preview and thumbnail of one item. A ".jpg" preview path means an Ultra HDR
    /// photo: libvips scales the gain map together with the image, and the preview is saved as
    /// an Ultra HDR JPEG so HDR screens show it in HDR. The grid thumbnail is SDR WebP; HDR photos
    /// also get an Ultra HDR JPEG thumbnail at <paramref name="hdrThumbPath"/>.
    /// </summary>
    public void RenderPreviewAndThumb(MediaRecord media, string fullPath, string previewPath, string thumbPath, string? hdrThumbPath = null)
    {
        using var preview = LoadUpright(media, fullPath, PreviewSize);
        Directory.CreateDirectory(Path.GetDirectoryName(previewPath)!);
        // libvips turns the gain map with the image (since 8.18); should it ever not, the shapes
        // differ and the photo stays SDR rather than getting a misplaced gain map.
        bool keepGainMap;
        using (var gainmap = preview.Gainmap)
            keepGainMap = gainmap is not null && gainmap.Width > gainmap.Height == preview.Width > preview.Height;
        if (previewPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
        {
            WriteAtomic(previewPath, keepGainMap ? preview.UhdrsaveBuffer(q: 85) : preview.JpegsaveBuffer(q: 85));
        }
        else
        {
            WriteAtomic(previewPath, preview.WebpsaveBuffer(q: 80, effort: 2));
        }

        var shortSide = Math.Min(preview.Width, preview.Height);
        var scale = Math.Min(1.0, Math.Min((double)ThumbShortSide / shortSide, (double)ThumbLongSide / Math.Max(preview.Width, preview.Height)));
        using var thumb = scale < 1 ? preview.Resize(scale, kernel: Enums.Kernel.Linear) : preview.Copy();
        WriteAtomic(thumbPath, thumb.WebpsaveBuffer(q: 72, effort: 2));
        if (hdrThumbPath is not null)
        {
            using var thumbGainmap = keepGainMap ? thumb.Gainmap : null;
            WriteAtomic(hdrThumbPath, thumbGainmap is not null ? thumb.UhdrsaveBuffer(q: 80) : thumb.JpegsaveBuffer(q: 80));
        }
    }

    /// <summary>
    /// The full-size original of a RAW file (its embedded JPEG preview) or of a HEIC file (for
    /// PC clients, which cannot decode HEIC), turned upright.
    /// </summary>
    public void RenderOriginalJpeg(MediaRecord media, string fullPath, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        if (media.MediaFormat == MediaFormat.Heic)
        {
            using var full = ToDisplayable(LoadWithMagick(fullPath, int.MaxValue));
            WriteAtomic(outputPath, full.JpegsaveBuffer(q: 92));
            return;
        }

        if (media.MediaFormat != MediaFormat.Raw)
            throw new InvalidOperationException($"Only RAW and HEIC originals are converted, not {media.MediaFormat}.");
        var jpeg = RawPreview.Extract(fullPath) ?? throw new InvalidDataException("No embedded preview in RAW file.");
        if (media.Orientation is 1 or 0)
        {
            WriteAtomic(outputPath, jpeg);
            return;
        }

        using var image = Image.NewFromBuffer(jpeg);
        using var upright = Orient(image, media.Orientation);
        WriteAtomic(outputPath, upright.JpegsaveBuffer(q: 90));
    }

    private Image LoadUpright(MediaRecord media, string fullPath, int size)
    {
        var image = media.MediaFormat switch
        {
            MediaFormat.Raw => LoadRaw(media, fullPath, size),
            MediaFormat.Heic or MediaFormat.Bmp => LoadWithMagick(fullPath, size),
            _ when media.Kind == (int)MediaKind.Video => LoadVideoFrame(media, fullPath, size),
            _ => LoadWithVips(fullPath, size),
        };
        return ToDisplayable(image);
    }

    private static Image LoadWithVips(string fullPath, int size)
    {
        try
        {
            using var stream = Image.Thumbnail(fullPath, size, height: size, size: Enums.Size.Down);
            return CopyMemoryWithGainmap(stream);
        }
        catch (VipsException)
        {
            // Formats libvips does not read (and odd files) still have a chance with ImageMagick.
            return LoadWithMagick(fullPath, size);
        }
    }

    private static Image LoadRaw(MediaRecord media, string fullPath, int size)
    {
        var jpeg = RawPreview.Extract(fullPath) ?? throw new InvalidDataException("No embedded preview in RAW file.");
        // The embedded preview carries no orientation of its own; the RAW's tag applies.
        using var stream = Image.ThumbnailBuffer(jpeg, size, height: size, size: Enums.Size.Down, noRotate: true);
        using var memory = CopyMemoryWithGainmap(stream);
        return Orient(memory, media.Orientation);
    }

    /// <summary>
    /// Materializes both the primary image and any attached Ultra HDR gain map into memory before
    /// <paramref name="stream"/> is disposed. With libvips' operation cache disabled, disposing the
    /// thumbnail stream frees the upstream uhdrload gainmap-data buffer while a shallow-copied lazy
    /// gainmap pipeline still points at it, causing an access violation during uhdrsave.
    /// </summary>
    private static Image CopyMemoryWithGainmap(Image stream)
    {
        var memory = stream.CopyMemory();
        try
        {
            using var gainmap = stream.Gainmap;
            if (gainmap is null)
                return memory;

            using var gainmapMemory = gainmap.CopyMemory();
            var updated = memory.Mutate(m =>
            {
                if (m.Contains("gainmap-data"))
                    m.Remove("gainmap-data");
                m.Set(GValue.ImageType, "gainmap", gainmapMemory);
            });
            memory.Dispose();
            return updated;
        }
        catch
        {
            memory.Dispose();
            throw;
        }
    }

    private static Image LoadWithMagick(string fullPath, int size)
    {
        using var magick = new MagickImage(fullPath);
        magick.AutoOrient();
        if (magick.Width > size || magick.Height > size)
            magick.Thumbnail(new MagickGeometry((uint)size, (uint)size));
        magick.ColorSpace = ColorSpace.sRGB;
        magick.Alpha(AlphaAction.Remove);
        using var pixelCollection = magick.GetPixelsUnsafe();
        var pixels = pixelCollection.ToByteArray(PixelMapping.RGB)
                     ?? throw new InvalidDataException("ImageMagick returned no pixels.");
        return Image.NewFromMemoryCopy(pixels, (int)magick.Width, (int)magick.Height, 3, Enums.BandFormat.Uchar);
    }

    private Image LoadVideoFrame(MediaRecord media, string fullPath, int size)
    {
        if (_ffmpeg.FfmpegPath is not { } ffmpeg)
            throw new InvalidOperationException("ffmpeg not found.");

        var seek = media.DurationMs > 2000 ? 1.0 : 0;
        var start = new ProcessStartInfo(ffmpeg)
        {
            ArgumentList =
            {
                "-hide_banner", "-loglevel", "error", "-ss", seek.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-i", fullPath, "-frames:v", "1",
                "-vf", $"scale=w='min({size},iw)':h='min({size},ih)':force_original_aspect_ratio=decrease",
                "-f", "image2pipe", "-vcodec", "mjpeg", "-q:v", "3", "-",
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start)!;
        using var output = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(output);
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60000))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { copy.Wait(TimeSpan.FromSeconds(2)); } catch { }
            try { error.Wait(TimeSpan.FromSeconds(2)); } catch { }
            throw new TimeoutException("ffmpeg timed out extracting a frame.");
        }

        copy.Wait();
        var errorText = error.Result;
        if (output.Length == 0)
            throw new InvalidDataException($"ffmpeg produced no frame: {errorText.Trim()}");
        using var image = Image.NewFromBuffer(output.ToArray());
        return image.CopyMemory();
    }

    /// <summary>Applies an EXIF orientation (1-8) to pixels that are stored unrotated.</summary>
    internal static Image Orient(Image image, int orientation) => orientation switch
    {
        2 => image.FlipHor(),
        3 => image.Rot180(),
        4 => image.FlipVer(),
        5 => Apply(image.Rot90(), i => i.FlipHor()),
        6 => image.Rot90(),
        7 => Apply(image.Rot270(), i => i.FlipHor()),
        8 => image.Rot270(),
        _ => image.Copy(),
    };

    private static Image Apply(Image first, Func<Image, Image> next)
    {
        using (first)
            return next(first);
    }

    /// <summary>8-bit sRGB with at most an alpha band: what WebP and phones expect.</summary>
    private static Image ToDisplayable(Image image)
    {
        var result = image;
        if (result.Interpretation is not (Enums.Interpretation.Srgb or Enums.Interpretation.Bw or Enums.Interpretation.Multiband))
            result = Replace(result, result.Colourspace(Enums.Interpretation.Srgb));
        if (result.Format != Enums.BandFormat.Uchar)
            result = Replace(result, result.Cast(Enums.BandFormat.Uchar, shift: result.Format is Enums.BandFormat.Ushort or Enums.BandFormat.Short));
        if (result.Bands == 2 || result.Bands > 4)
            result = Replace(result, result.ExtractBand(0, result.Bands == 2 ? 1 : 3));
        return result;
    }

    private static Image Replace(Image old, Image replacement)
    {
        old.Dispose();
        return replacement;
    }

    internal static void WriteAtomic(string path, byte[] bytes)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }
    }
}
