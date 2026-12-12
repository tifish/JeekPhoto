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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Preserves_ultra_hdr_mpf_gain_map_when_growing_jpeg_exif(bool mpfBeforeExif)
    {
        // Build a real JPEG with an Exif segment that lacks an Orientation tag, plus an MPF segment + appended gain map.
        using var magick = new MagickImage(MagickColors.Gray, 40, 20);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Make, "TestMake");
        magick.SetProfile(exif);
        magick.Format = MagickFormat.Jpeg;
        var baseJpeg = magick.ToByteArray();

        // Split baseJpeg into SOI, its first APP1 Exif segment, and the rest.
        Assert.Equal(0xFF, baseJpeg[0]);
        Assert.Equal(0xD8, baseJpeg[1]);
        var pos = 2;
        int exifStart = -1, exifEnd = -1;
        while (pos + 4 <= baseJpeg.Length && baseJpeg[pos] == 0xFF)
        {
            var marker = baseJpeg[pos + 1];
            if (marker is 0xDA or 0xD9)
                break;
            var segLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(baseJpeg.AsSpan(pos + 2));
            if (marker == 0xE1 && baseJpeg.AsSpan(pos + 4, 6).SequenceEqual("Exif\0\0"u8))
            {
                exifStart = pos;
                exifEnd = pos + 2 + segLen;
                break;
            }

            pos += 2 + segLen;
        }

        Assert.True(exifStart >= 2);
        var gainMapXmp = Segment(0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8,
            .. Encoding.UTF8.GetBytes("<x:xmpmeta><rdf:RDF><rdf:Description xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" hdrgm:Version=\"1.0\" hdrgm:GainMapMax=\"2.0\" hdrgm:HDRCapacityMax=\"2.0\"/></rdf:RDF></x:xmpmeta>")]);
        byte[] gainMap = [0xFF, 0xD8, .. gainMapXmp, 0xFF, 0xDA, 0, 2, 0xFF, 0xD9];

        // MPF APP2 payload with 2 entries: entry 0 (primary size), entry 1 (gain map size + offset relative to MPF TIFF).
        var mpfBody = new byte[4 + 8 + 2 + 12 + 4 + 32];
        "MPF\0"u8.CopyTo(mpfBody);
        const int tiff = 4;
        "MM"u8.CopyTo(mpfBody.AsSpan(tiff));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(mpfBody.AsSpan(tiff + 2), 42);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(mpfBody.AsSpan(tiff + 4), 8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(mpfBody.AsSpan(tiff + 8), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(mpfBody.AsSpan(tiff + 10), 0xB002);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(mpfBody.AsSpan(tiff + 12), 7);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(mpfBody.AsSpan(tiff + 14), 32);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(mpfBody.AsSpan(tiff + 18), 8 + 2 + 12 + 4);
        var entriesOffset = tiff + 8 + 2 + 12 + 4;
        var mpfSeg = Segment(0xE2, mpfBody);

        var insertMpfAt = mpfBeforeExif ? exifStart : exifEnd;
        byte[] primary = [.. baseJpeg.AsSpan(0, insertMpfAt), .. mpfSeg, .. baseJpeg.AsSpan(insertMpfAt)];
        var mpfTiffPos = insertMpfAt + 4 + tiff;
        var entriesPos = insertMpfAt + 4 + entriesOffset;
        // Entry 0 size = primary.Length; Entry 1 size = gainMap.Length, offset = primary.Length - mpfTiffPos.
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(primary.AsSpan(entriesPos + 4), (uint)primary.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(primary.AsSpan(entriesPos + 16 + 4), (uint)gainMap.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(primary.AsSpan(entriesPos + 16 + 8), (uint)(primary.Length - mpfTiffPos));

        var ultraHdr = (byte[])[.. primary, .. gainMap];
        Assert.NotNull(JeekPhoto.Client.Imaging.UltraHdr.Parse(ultraHdr));

        var path = Write(mpfBeforeExif ? "uhdr_mpf_first.jpg" : "uhdr_exif_first.jpg", ultraHdr);
        Assert.Equal(6, LosslessRotation.RotateFile(path, MediaFormat.Jpeg, 90));

        var rotated = File.ReadAllBytes(path);
        Assert.Equal(6, Orientation(path));
        var parsed = JeekPhoto.Client.Imaging.UltraHdr.Parse(rotated);
        Assert.NotNull(parsed);
        Assert.Equal(gainMap, parsed.GainMapJpeg);
        Assert.Equal([2.0f, 2.0f, 2.0f], parsed.Params.Max);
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
