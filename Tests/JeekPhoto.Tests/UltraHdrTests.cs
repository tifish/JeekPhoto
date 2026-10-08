using System.Text;
using JeekPhoto.Core.Imaging;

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
