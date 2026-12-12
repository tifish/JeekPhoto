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
            Span<byte> two = stackalloc byte[2];
            if (!TryReadExact(stream, two) || two[0] != 0xFF || two[1] != 0xD8)
                return false;

            while (TryReadExact(stream, two[..1]) && two[0] == 0xFF)
            {
                int markerByte;
                do
                {
                    markerByte = stream.ReadByte();
                    if (markerByte < 0)
                        return false;
                } while (markerByte == 0xFF);

                var marker = (byte)markerByte;
                if (marker is 0xDA or 0xD9)
                    return false;
                if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
                    continue;
                if (!TryReadExact(stream, two))
                    return false;
                var length = BinaryPrimitives.ReadUInt16BigEndian(two) - 2;
                if (length < 0)
                    return false;
                if (marker == 0xE1 && length > XmpSignature.Length)
                {
                    var payload = new byte[length];
                    if (!TryReadExact(stream, payload))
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

    private static bool TryReadExact(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
                return false;
            total += read;
        }

        return true;
    }

    /// <summary>Text form, for tests.</summary>
    internal static string Namespace => Encoding.ASCII.GetString(GainMapNamespace);
}
