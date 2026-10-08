using System.Buffers.Binary;
using System.Text;

namespace JeekPhoto.Core.Imaging;

/// <summary>
/// Recognises Ultra HDR JPEGs (an SDR image plus a gain map, as written by Android 14+ phones such
/// as the vivo X200 Ultra) by the gain-map namespace in the primary image's XMP. Walks the JPEG
/// segment headers and reads only XMP payloads, so it costs a few kilobytes per file.
/// </summary>
public static class UltraHdr
{
    private static readonly byte[] XmpSignature = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
    private static readonly byte[] GainMapNamespace = "http://ns.adobe.com/hdr-gain-map/1.0/"u8.ToArray();

    public static bool IsUltraHdrJpeg(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            Span<byte> header = stackalloc byte[4];
            if (stream.Read(header[..2]) != 2 || header[0] != 0xFF || header[1] != 0xD8)
                return false;

            while (stream.Read(header) == 4 && header[0] == 0xFF)
            {
                var marker = header[1];
                if (marker is 0xDA or 0xD9)
                    return false;
                var length = BinaryPrimitives.ReadUInt16BigEndian(header[2..]) - 2;
                if (length < 0)
                    return false;
                if (marker == 0xE1 && length > XmpSignature.Length)
                {
                    var payload = new byte[length];
                    if (stream.Read(payload) != length)
                        return false;
                    if (payload.AsSpan().StartsWith(XmpSignature) && payload.AsSpan().IndexOf(GainMapNamespace) >= 0)
                        return true;
                    continue;
                }

                stream.Seek(length, SeekOrigin.Current);
            }
        }
        catch (IOException)
        {
        }

        return false;
    }

    /// <summary>Text form, for tests.</summary>
    internal static string Namespace => Encoding.ASCII.GetString(GainMapNamespace);
}
