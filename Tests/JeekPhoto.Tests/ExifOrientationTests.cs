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
}
