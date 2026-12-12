using System.Buffers.Binary;

namespace JeekPhoto.Core;

/// <summary>Reads pixel dimensions from JPEG, PNG and WebP headers without decoding.</summary>
public static class ImageProbe
{
    public static (int Width, int Height)? TryGetSize(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return (BinaryPrimitives.ReadInt32BigEndian(data[16..]), BinaryPrimitives.ReadInt32BigEndian(data[20..]));
        if (data.Length >= 30 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8))
            return WebpSize(data);
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
            return JpegSize(data);
        return null;
    }

    private static (int, int)? WebpSize(ReadOnlySpan<byte> data)
    {
        var chunk = data[12..16];
        if (chunk.SequenceEqual("VP8X"u8))
            return (1 + (data[24] | data[25] << 8 | data[26] << 16), 1 + (data[27] | data[28] << 8 | data[29] << 16));
        if (chunk.SequenceEqual("VP8 "u8))
            return (BinaryPrimitives.ReadUInt16LittleEndian(data[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(data[28..]) & 0x3FFF);
        if (chunk.SequenceEqual("VP8L"u8))
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[21..]);
            return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
        }

        return null;
    }

    private static (int, int)? JpegSize(ReadOnlySpan<byte> data)
    {
        var i = 2;
        while (i + 1 < data.Length)
        {
            if (data[i] != 0xFF)
                return null;
            i++;
            while (i < data.Length && data[i] == 0xFF)
                i++;
            if (i >= data.Length)
                return null;
            var marker = data[i++];
            if (marker is 0xDA or 0xD9)
                return null;
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
                continue;
            if (i + 2 > data.Length)
                return null;
            var length = data[i] << 8 | data[i + 1];
            if (length < 2 || i + length > data.Length)
                return null;
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                if (length < 7)
                    return null;
                return (data[i + 5] << 8 | data[i + 6], data[i + 3] << 8 | data[i + 4]);
            }
            i += length;
        }

        return null;
    }
}
