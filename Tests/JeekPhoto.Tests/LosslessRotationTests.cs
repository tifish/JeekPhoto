using System.Text;
using ImageMagick;
using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using Image = NetVips.Image;

namespace JeekPhoto.Tests;

public class LosslessRotationTests : IDisposable
{
    private static readonly DateTime Created = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
    private static readonly DateTime Modified = new(2002, 3, 4, 5, 6, 7, DateTimeKind.Utc);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"jeekphoto-rotate-{Guid.NewGuid():N}");

    public LosslessRotationTests() => System.IO.Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_directory, recursive: true); }
        catch { /* best-effort temp cleanup */ }
    }

    [Theory]
    [InlineData(1, 90, 6)]
    [InlineData(6, 90, 3)]
    [InlineData(3, 90, 8)]
    [InlineData(8, 90, 1)]
    [InlineData(1, -90, 8)]
    [InlineData(6, 180, 8)]
    [InlineData(1, 360, 1)]
    [InlineData(2, 90, 7)]
    [InlineData(7, 90, 4)]
    [InlineData(4, 90, 5)]
    [InlineData(5, 90, 2)]
    public void Composes_quarter_turns_with_the_orientation(int orientation, int degrees, int expected) =>
        Assert.Equal(expected, LosslessRotation.Rotate(orientation, degrees));

    [Fact]
    public void Turns_the_displayed_image_clockwise()
    {
        // White on the left, black on the right: turned clockwise, white ends up on top.
        using var left = Image.Black(20, 20) + 255;
        using var right = Image.Black(20, 20);
        using var image = left.Join(right, NetVips.Enums.Direction.Horizontal);
        var path = Write("halves.jpg", image.JpegsaveBuffer(q: 95, keep: NetVips.Enums.ForeignKeep.None));

        Assert.Equal(6, LosslessRotation.RotateFile(path, MediaFormat.Jpeg, 90));

        using var shown = Image.Thumbnail(path, 100, size: NetVips.Enums.Size.Down);
        Assert.Equal((20, 40), (shown.Width, shown.Height));
        Assert.True(shown.Getpoint(10, 5)[0] > 200);
        Assert.True(shown.Getpoint(10, 35)[0] < 50);
    }

    [Fact]
    public void Inserts_an_exif_segment_into_a_jpeg_without_one()
    {
        var original = Jpeg(keep: NetVips.Enums.ForeignKeep.None);
        var path = Write("plain.jpg", original);

        LosslessRotation.RotateFile(path, MediaFormat.Jpeg, -90);

        Assert.Equal(8, Orientation(path));
        AssertTimesKept(path);
        // The image data itself is untouched.
        var rotated = File.ReadAllBytes(path);
        Assert.True(rotated.AsSpan().EndsWith(original.AsSpan(original.Length / 2)));
    }

    [Fact]
    public void Changes_an_existing_tag_in_place()
    {
        var original = Jpeg(orientation: 6);
        var path = Write("tagged.jpg", original);

        LosslessRotation.RotateFile(path, MediaFormat.Jpeg, 90);

        Assert.Equal(3, Orientation(path));
        AssertTimesKept(path);
        var rotated = File.ReadAllBytes(path);
        Assert.Equal(original.Length, rotated.Length);
        Assert.InRange(rotated.Zip(original).Count(pair => pair.First != pair.Second), 1, 2);
    }

    [Fact]
    public void Four_quarter_turns_restore_the_file()
    {
        var original = Jpeg(orientation: 1);
        var path = Write("cycle.jpg", original);

        for (var i = 0; i < 4; i++)
            LosslessRotation.RotateFile(path, MediaFormat.Jpeg, 90);

        Assert.Equal(original, File.ReadAllBytes(path));
        AssertTimesKept(path);
    }

    [Fact]
    public void Adds_the_tag_to_an_exif_segment_without_one()
    {
        using var magick = new MagickImage(MagickColors.Gray, 40, 20);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Make, "TestMake");
        exif.SetValue(ExifTag.Model, "TestModel");
        exif.SetValue(ExifTag.DateTimeOriginal, "2020:01:02 03:04:05");
        magick.SetProfile(exif);
        magick.Format = MagickFormat.Jpeg;
        var path = Write("exif.jpg", magick.ToByteArray());
        Assert.Null(ReadIfd0(path)?.GetString(ExifDirectoryBase.TagOrientation));

        LosslessRotation.RotateFile(path, MediaFormat.Jpeg, 90);

        var ifd0 = ReadIfd0(path)!;
        Assert.Equal(6, ifd0.GetInt32(ExifDirectoryBase.TagOrientation));
        Assert.Equal("TestMake", ifd0.GetString(ExifDirectoryBase.TagMake));
        Assert.Equal("TestModel", ifd0.GetString(ExifDirectoryBase.TagModel));
        var sub = ImageMetadataReader.ReadMetadata(path).OfType<ExifSubIfdDirectory>().First();
        Assert.Equal("2020:01:02 03:04:05", sub.GetString(ExifDirectoryBase.TagDateTimeOriginal));
        AssertTimesKept(path);
        using var shown = Image.Thumbnail(path, 100, size: NetVips.Enums.Size.Down);
        Assert.Equal((20, 40), (shown.Width, shown.Height));
    }

    [Fact]
    public void Keeps_an_xmp_orientation_in_step()
    {
        var xmp = Segment(0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8.ToArray(),
            .. Encoding.ASCII.GetBytes("<rdf:Description tiff:Orientation=\"1\"/><tiff:Orientation>1</tiff:Orientation>")]);
        var jpeg = Jpeg(orientation: 1);
        // The XMP segment goes right after SOI.
        byte[] data = [.. jpeg.AsSpan(0, 2), .. xmp, .. jpeg.AsSpan(2)];
        var path = Write("xmp.jpg", data);

        LosslessRotation.RotateFile(path, MediaFormat.Jpeg, 90);

        var text = Encoding.ASCII.GetString(File.ReadAllBytes(path));
        Assert.Contains("tiff:Orientation=\"6\"", text);
        Assert.Contains("<tiff:Orientation>6</tiff:Orientation>", text);
        Assert.Equal(6, Orientation(path));
    }

    [Fact]
    public void Changes_the_tag_of_a_raw_file_in_place()
    {
        var path = Write("photo.pef", Tiff(withOrientation: true));

        Assert.Equal(8, LosslessRotation.RotateFile(path, MediaFormat.Raw, 270));

        Assert.Equal(8, Orientation(path));
        AssertTimesKept(path);
    }

    [Fact]
    public void Refuses_raw_files_without_the_tag()
    {
        var original = Tiff(withOrientation: false);
        var path = Write("photo.arw", original);

        Assert.Throws<NotSupportedException>(() => LosslessRotation.RotateFile(path, MediaFormat.Raw, 90));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void Refuses_other_formats_and_disguised_files()
    {
        var png = Image.Black(8, 8).PngsaveBuffer();
        Assert.Throws<NotSupportedException>(() => LosslessRotation.RotateFile(Write("a.png", png), MediaFormat.Png, 90));
        Assert.Throws<NotSupportedException>(() => LosslessRotation.RotateFile(Write("c.heic", png), MediaFormat.Heic, 90));
        // WeChat saves PNG as ".jpg".
        Assert.Throws<NotSupportedException>(() => LosslessRotation.RotateFile(Write("b.jpg", png), MediaFormat.Jpeg, 90));
    }

    [Fact]
    public void Turns_a_heif_for_libheif_and_for_phones()
    {
        // White on the left, black on the right; meta before mdat, so the image data moves.
        using var left = Image.Black(32, 32) + 255;
        using var right = Image.Black(32, 32);
        using var gray = left.Join(right, NetVips.Enums.Direction.Horizontal).Cast(NetVips.Enums.BandFormat.Uchar);
        using var rgb = gray.Bandjoin(gray, gray).Copy(interpretation: NetVips.Enums.Interpretation.Srgb);
        using var tagged = rgb.Mutate(m => m.Set(NetVips.GValue.GIntType, "orientation", 1));
        var path = Write("photo.heic", tagged.HeifsaveBuffer(compression: NetVips.Enums.ForeignHeifCompression.Av1, effort: 0, lossless: true));

        Assert.Equal(6, LosslessRotation.RotateFile(path, MediaFormat.Heic, 90));

        var rotated = File.ReadAllBytes(path);
        Assert.Equal(6, LosslessRotation.ReadOrientation(rotated, MediaFormat.Heic));
        Assert.Equal(6, LosslessRotation.ReadHeifExifOrientation(rotated));
        AssertTimesKept(path);
        // libheif (the server's renderer) applies irot: turned clockwise, white ends up on top.
        using (var shown = new MagickImage(path))
        {
            Assert.Equal((32u, 64u), (shown.Width, shown.Height));
            Assert.True(shown.GetPixels().GetPixel(16, 8).GetChannel(0) > 200);
            Assert.True(shown.GetPixels().GetPixel(16, 56).GetChannel(0) < 50);
        }

        // Now irot exists and is changed in place.
        for (var i = 0; i < 3; i++)
            LosslessRotation.RotateFile(path, MediaFormat.Heic, 90);
        var back = File.ReadAllBytes(path);
        Assert.Equal(rotated.Length, back.Length);
        Assert.Equal(1, LosslessRotation.ReadOrientation(back, MediaFormat.Heic));
        Assert.Equal(1, LosslessRotation.ReadHeifExifOrientation(back));
        using var upright = new MagickImage(path);
        Assert.Equal((64u, 32u), (upright.Width, upright.Height));
    }

    [Fact]
    public void Refuses_a_heif_without_an_exif_orientation()
    {
        using var black = Image.Black(16, 16);
        using var rgb = black.Bandjoin(black, black).Cast(NetVips.Enums.BandFormat.Uchar).Copy(interpretation: NetVips.Enums.Interpretation.Srgb);
        var original = rgb.HeifsaveBuffer(compression: NetVips.Enums.ForeignHeifCompression.Av1, effort: 0, keep: NetVips.Enums.ForeignKeep.None);
        var path = Write("bare.heic", original);

        Assert.Throws<NotSupportedException>(() => LosslessRotation.RotateFile(path, MediaFormat.Heic, 90));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    private static byte[] Jpeg(int orientation = 0, NetVips.Enums.ForeignKeep keep = NetVips.Enums.ForeignKeep.All)
    {
        using var black = Image.Black(40, 20);
        using var image = black + 128;
        using var tagged = orientation > 0 ? image.Mutate(m => m.Set(NetVips.GValue.GIntType, "orientation", orientation)) : image.Copy();
        return tagged.JpegsaveBuffer(q: 90, keep: keep);
    }

    /// <summary>A little-endian TIFF whose IFD0 has a width and, optionally, an orientation of 1.</summary>
    private static byte[] Tiff(bool withOrientation)
    {
        var entries = new List<byte[]> { Entry(0x0100, 4, 1, 40) };
        if (withOrientation)
            entries.Add(Entry(0x0112, 3, 1, 1));
        byte[] count = BitConverter.GetBytes((ushort)entries.Count);
        return [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, .. count, .. entries.SelectMany(e => e), 0, 0, 0, 0, .. new byte[64]];

        static byte[] Entry(ushort tag, ushort type, uint count, uint value) =>
            [.. BitConverter.GetBytes(tag), .. BitConverter.GetBytes(type), .. BitConverter.GetBytes(count), .. BitConverter.GetBytes(value)];
    }

    private static byte[] Segment(byte marker, byte[] payload) =>
        [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];

    private string Write(string name, byte[] data)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, data);
        File.SetCreationTimeUtc(path, Created);
        File.SetLastWriteTimeUtc(path, Modified);
        return path;
    }

    private static void AssertTimesKept(string path)
    {
        Assert.Equal(Created, File.GetCreationTimeUtc(path));
        Assert.Equal(Modified, File.GetLastWriteTimeUtc(path));
        Assert.Empty(System.IO.Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    private static ExifIfd0Directory? ReadIfd0(string path) =>
        ImageMetadataReader.ReadMetadata(path).OfType<ExifIfd0Directory>().FirstOrDefault();

    private static int Orientation(string path) =>
        LosslessRotation.ReadOrientation(File.ReadAllBytes(path), MediaTypes.TryGetFormat(path, out var format) ? format : MediaFormat.Jpeg);
}
