using System.Text;
using JeekPhoto.Core;
using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using NetVips;
using Image = NetVips.Image;

namespace JeekPhoto.Tests;

public class UltraHdrTests
{
    [Fact]
    public void Detects_the_gain_map_namespace_in_xmp() =>
        Assert.True(Detect(Xmp($"<x:xmpmeta xmlns:hdrgm=\"{UltraHdr.Namespace}\" hdrgm:Version=\"1.0\"/>")));

    [Fact]
    public void Ignores_jpegs_without_a_gain_map() =>
        Assert.False(Detect(Xmp("<x:xmpmeta xmlns:dc=\"http://purl.org/dc/elements/1.1/\"/>")));

    [Fact]
    public void Ignores_the_namespace_outside_xmp() =>
        Assert.False(Detect(Segment(0xE4, Encoding.ASCII.GetBytes(UltraHdr.Namespace))));

    [Fact]
    public void Renders_large_ultrahdr_preview_and_hdr_thumb_without_use_after_free()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"jeekphoto-uhdr-render-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var sourcePath = Path.Combine(dir, "large.jpg");
            // 4608x8192x3 = 108 MB > libvips' 100 MiB disc threshold, with a multi-MB full-res
            // noisy gain map so freeing the upstream gainmap-data blob unmaps memory immediately.
            WriteUltraHdrJpeg(sourcePath, 4608, 8192);

            var previewPath = Path.Combine(dir, "out", "1.p.jpg");
            var thumbPath = Path.Combine(dir, "out", "1.t.webp");
            var hdrThumbPath = Path.Combine(dir, "out", "1.t.jpg");
            var renderer = new ImageRenderer(new FfmpegTools(dir));
            var media = new MediaRecord
            {
                Id = 1,
                Format = (int)MediaFormat.Jpeg,
                Kind = (int)MediaKind.Photo,
                Width = 4608,
                Height = 8192,
                Orientation = 1,
                Hdr = true,
            };

            renderer.RenderPreviewAndThumb(media, sourcePath, previewPath, thumbPath, hdrThumbPath);

            Assert.True(File.Exists(previewPath));
            Assert.True(File.Exists(thumbPath));
            Assert.True(File.Exists(hdrThumbPath));

            using var preview = Image.NewFromFile(previewPath);
            using var previewGainmap = preview.Gainmap;
            Assert.Equal(1080, preview.Width);
            Assert.Equal(1920, preview.Height);
            Assert.NotNull(previewGainmap);
            Assert.Equal(1080, previewGainmap.Width);
            Assert.Equal(1920, previewGainmap.Height);

            using var hdrThumb = Image.NewFromFile(hdrThumbPath);
            using var hdrThumbGainmap = hdrThumb.Gainmap;
            Assert.Equal(360, hdrThumb.Width);
            Assert.Equal(640, hdrThumb.Height);
            Assert.NotNull(hdrThumbGainmap);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Renders_rotated_ultrahdr_preserving_gainmap_alignment()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"jeekphoto-uhdr-rot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var sourcePath = Path.Combine(dir, "rot6.jpg");
            WriteUltraHdrJpeg(sourcePath, 4000, 2000, orientation: 6);

            var previewPath = Path.Combine(dir, "out", "2.p.jpg");
            var thumbPath = Path.Combine(dir, "out", "2.t.webp");
            var hdrThumbPath = Path.Combine(dir, "out", "2.t.jpg");
            var renderer = new ImageRenderer(new FfmpegTools(dir));
            var media = new MediaRecord
            {
                Id = 2,
                Format = (int)MediaFormat.Jpeg,
                Kind = (int)MediaKind.Photo,
                Width = 2000,
                Height = 4000,
                Orientation = 6,
                Hdr = true,
            };

            renderer.RenderPreviewAndThumb(media, sourcePath, previewPath, thumbPath, hdrThumbPath);

            using var preview = Image.NewFromFile(previewPath);
            using var previewGainmap = preview.Gainmap;
            Assert.Equal(960, preview.Width);
            Assert.Equal(1920, preview.Height);
            Assert.NotNull(previewGainmap);
            Assert.Equal(960, previewGainmap.Width);
            Assert.Equal(1920, previewGainmap.Height);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void WriteUltraHdrJpeg(string path, int width, int height, int orientation = 1)
    {
        using var sdr = Image.Gaussnoise(width, height, mean: 128, sigma: 40).Cast(Enums.BandFormat.Uchar);
        using var sdrRgb = sdr.Bandjoin(sdr, sdr).Copy(interpretation: Enums.Interpretation.Srgb);
        using var gainmap = Image.Gaussnoise(width, height, mean: 128, sigma: 50)
            .Cast(Enums.BandFormat.Uchar)
            .Copy(interpretation: Enums.Interpretation.Bw);
        using var withGainmap = sdrRgb.Mutate(m =>
        {
            m.Set(GValue.ImageType, "gainmap", gainmap);
            m.Set(GValue.ArrayDoubleType, "gainmap-max-content-boost", new[] { 2.0, 2.0, 2.0 });
            m.Set(GValue.ArrayDoubleType, "gainmap-min-content-boost", new[] { 1.0, 1.0, 1.0 });
            m.Set(GValue.ArrayDoubleType, "gainmap-gamma", new[] { 1.0, 1.0, 1.0 });
            m.Set(GValue.ArrayDoubleType, "gainmap-offset-sdr", new[] { 0.015625, 0.015625, 0.015625 });
            m.Set(GValue.ArrayDoubleType, "gainmap-offset-hdr", new[] { 0.015625, 0.015625, 0.015625 });
            m.Set(GValue.GDoubleType, "gainmap-hdr-capacity-min", 1.0);
            m.Set(GValue.GDoubleType, "gainmap-hdr-capacity-max", 2.0);
            m.Set(GValue.GIntType, "gainmap-use-base-cg", 1);
            if (orientation != 1)
                m.Set(GValue.GIntType, "orientation", orientation);
        });
        File.WriteAllBytes(path, withGainmap.UhdrsaveBuffer(q: 85));
    }

    private static byte[] Xmp(string body) =>
        Segment(0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8.ToArray(), .. Encoding.UTF8.GetBytes(body)]);

    private static byte[] Segment(byte marker, byte[] payload) =>
        [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];

    private static bool Detect(byte[] segment)
    {
        var path = Path.Combine(Path.GetTempPath(), $"jeekphoto-uhdr-{Guid.NewGuid():N}.jpg");
        try
        {
            byte[] exif = Segment(0xE1, "Exif\0\0"u8.ToArray());
            File.WriteAllBytes(path, [0xFF, 0xD8, .. exif, .. segment, 0xFF, 0xDA, 0x00, 0x02, 0xFF, 0xD9]);
            return UltraHdr.IsUltraHdrJpeg(path);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
