using JeekPhoto.Client.Imaging;

namespace JeekPhoto.Tests;

public class ExifOrientationTests
{
    /// <summary>SOI, an APP1 Exif segment whose IFD0 holds only the orientation tag, then SOS.</summary>
    private static byte[] Jpeg(int orientation, bool littleEndian)
    {
        var tiff = littleEndian
            ? new byte[] { (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0, 0, 0, 0, 0 }
            : new byte[] { (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0, 0, 0, 0, 0 };
        var payload = "Exif\0\0"u8.ToArray().Concat(tiff).ToArray();
        var length = payload.Length + 2;
        return new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, (byte)(length >> 8), (byte)length }
            .Concat(payload).Concat(new byte[] { 0xFF, 0xDA, 0, 2 }).ToArray();
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(8, false)]
    [InlineData(3, true)]
    public void ReadsTheTag(int orientation, bool littleEndian) =>
        Assert.Equal(orientation, ExifOrientation.Read(Jpeg(orientation, littleEndian)));

    [Fact]
    public void NoExifIsUpright() =>
        Assert.Equal(1, ExifOrientation.Read(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 0, 0, 0xFF, 0xDA, 0, 2 }));

    [Fact]
    public void NotAJpegIsUpright() => Assert.Equal(1, ExifOrientation.Read("\x89PNG\r\n"u8));

    [Theory]
    [InlineData(6, true)]
    [InlineData(8, false)]
    public void ReadsPngExifChunk(int orientation, bool littleEndian)
    {
        var tiff = TiffWithOrientation(orientation, littleEndian);
        var png = new List<byte> { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A };
        // eXIf chunk: length (BE) + "eXIf" + payload + dummy 4-byte CRC
        png.AddRange(new byte[] { (byte)(tiff.Length >> 24), (byte)(tiff.Length >> 16), (byte)(tiff.Length >> 8), (byte)tiff.Length });
        png.AddRange("eXIf"u8.ToArray());
        png.AddRange(tiff);
        png.AddRange(new byte[] { 0, 0, 0, 0 });
        Assert.Equal(orientation, ExifOrientation.Read(png.ToArray()));
    }

    [Theory]
    [InlineData(3, true, false)]
    [InlineData(6, false, true)]
    public void ReadsWebPExifChunk(int orientation, bool littleEndian, bool withExifHeader)
    {
        var tiff = TiffWithOrientation(orientation, littleEndian);
        var payload = withExifHeader ? "Exif\0\0"u8.ToArray().Concat(tiff).ToArray() : tiff;
        var riff = new List<byte>();
        riff.AddRange("RIFF"u8.ToArray());
        riff.AddRange(new byte[] { 0, 0, 0, 0 }); // size placeholder
        riff.AddRange("WEBP"u8.ToArray());
        riff.AddRange("EXIF"u8.ToArray());
        riff.AddRange(BitConverter.GetBytes((uint)payload.Length));
        riff.AddRange(payload);
        if ((payload.Length & 1) != 0)
            riff.Add(0);
        Assert.Equal(orientation, ExifOrientation.Read(riff.ToArray()));
    }

    [Theory]
    [InlineData(1, 0, 1)]
    [InlineData(1, 90, 6)]
    [InlineData(1, 180, 3)]
    [InlineData(1, 270, 8)]
    [InlineData(1, -90, 8)]
    [InlineData(6, 90, 3)]
    [InlineData(6, 270, 1)]
    [InlineData(2, 90, 7)]
    [InlineData(7, 90, 4)]
    [InlineData(4, 90, 5)]
    [InlineData(5, 90, 2)]
    public void CombineWithClockwiseTurn_ComposesDihedralGroup(int orientation, int turnDegrees, int expected) =>
        Assert.Equal(expected, ExifOrientation.CombineWithClockwiseTurn(orientation, turnDegrees));

    private static byte[] TiffWithOrientation(int orientation, bool littleEndian) =>
        littleEndian
            ? [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0, 0, 0, 0, 0]
            : [(byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0, 0, 0, 0, 0];
}
