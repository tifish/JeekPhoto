using System.Buffers.Binary;

namespace JeekPhoto.Client.Imaging;

/// <summary>
/// Reads the EXIF orientation tag of JPEG, PNG (eXIf) and WebP (EXIF) images. Originals are sent
/// as they are, so a photo stored sideways with a tag saying so is turned upright when drawn or
/// copied; previews and converted originals are already upright.
/// </summary>
public static class ExifOrientation
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>True when the orientation swaps width and height (5-8).</summary>
    public static bool SwapsDimensions(int orientation) => orientation is >= 5 and <= 8;

    /// <summary>Composes an EXIF orientation (1-8) with an additional clockwise rotation (0/90/180/270).</summary>
    public static int CombineWithClockwiseTurn(int orientation, int clockwiseDegrees)
    {
        var current = orientation is >= 1 and <= 8 ? orientation : 1;
        var steps = ((clockwiseDegrees % 360) + 360) % 360 / 90;
        for (var i = 0; i < steps; i++)
        {
            current = current switch
            {
                1 => 6,
                2 => 7,
                3 => 8,
                4 => 5,
                5 => 2,
                6 => 3,
                7 => 4,
                8 => 1,
                _ => 1,
            };
        }

        return current;
    }

    /// <summary>The orientation (1-8), or 1 when the file has no EXIF orientation tag.</summary>
    public static int Read(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
            return ReadJpeg(data);
        if (data.Length >= 8 && data[..8].SequenceEqual(PngSignature))
            return ReadPng(data);
        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
            return ReadWebP(data);
        return 1;
    }

    private static int ReadJpeg(ReadOnlySpan<byte> data)
    {
        var position = 2;
        while (position + 4 <= data.Length)
        {
            if (data[position] != 0xFF)
                return 1;
            var marker = data[position + 1];
            // Image data begins: no Exif segment before it.
            if (marker is 0xDA or 0xD9)
                return 1;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(position + 2)..]);
            if (length < 2)
                return 1;
            var segment = position + 4;
            if (marker == 0xE1 && length >= 8 && segment + 6 <= data.Length && data.Slice(segment, 6).SequenceEqual("Exif\0\0"u8))
                return FromTiff(data.Slice(segment + 6, Math.Min(length - 8, data.Length - segment - 6)));
            position += 2 + length;
        }

        return 1;
    }

    private static int ReadPng(ReadOnlySpan<byte> data)
    {
        var position = 8;
        while (position + 12 <= data.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
            var type = data.Slice(position + 4, 4);
            var payloadOffset = position + 8;
            if (length > (uint)(data.Length - payloadOffset))
                return 1;
            if (type.SequenceEqual("eXIf"u8))
                return FromTiff(data.Slice(payloadOffset, (int)length));
            if (type.SequenceEqual("IEND"u8))
                return 1;
            var next = payloadOffset + (long)length + 4;
            if (next > data.Length)
                return 1;
            position = (int)next;
        }

        return 1;
    }

    private static int ReadWebP(ReadOnlySpan<byte> data)
    {
        var position = 12;
        while (position + 8 <= data.Length)
        {
            var fourCc = data.Slice(position, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(data[(position + 4)..]);
            var payloadOffset = position + 8;
            if (length > (uint)(data.Length - payloadOffset))
                return 1;
            if (fourCc.SequenceEqual("EXIF"u8))
            {
                var payload = data.Slice(payloadOffset, (int)length);
                if (payload.Length >= 6 && payload[..6].SequenceEqual("Exif\0\0"u8))
                    payload = payload[6..];
                return FromTiff(payload);
            }
            var padded = (long)length + (length & 1);
            var next = payloadOffset + padded;
            if (next > data.Length)
                return 1;
            position = (int)next;
        }

        return 1;
    }

    private static int FromTiff(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8)
            return 1;
        var little = tiff[0] == 'I' && tiff[1] == 'I';
        if (!little && !(tiff[0] == 'M' && tiff[1] == 'M'))
            return 1;
        var ifd = (int)U32(tiff, 4, little);
        if (ifd <= 0 || ifd + 2 > tiff.Length)
            return 1;
        var count = U16(tiff, ifd, little);
        for (var i = 0; i < count; i++)
        {
            var entry = ifd + 2 + i * 12;
            if (entry + 12 > tiff.Length)
                return 1;
            if (U16(tiff, entry, little) == 0x0112)
                return U16(tiff, entry + 8, little) is var value and >= 1 and <= 8 ? value : 1;
        }

        return 1;
    }

    private static int U16(ReadOnlySpan<byte> data, int offset, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]) : BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);

    private static uint U32(ReadOnlySpan<byte> data, int offset, bool little) =>
        little ? BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]) : BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
}
