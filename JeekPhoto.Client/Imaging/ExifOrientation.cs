using System.Buffers.Binary;

namespace JeekPhoto.Client.Imaging;

/// <summary>
/// Reads the EXIF orientation tag of a JPEG. Originals are sent as they are, so a photo stored
/// sideways with a tag saying so is turned upright when drawn; previews and converted originals
/// are already upright.
/// </summary>
public static class ExifOrientation
{
    /// <summary>The orientation (1-8), or 1 when the file is not a JPEG or has no tag.</summary>
    public static int Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            return 1;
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
