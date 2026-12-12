using System.Buffers.Binary;

namespace JeekPhoto.Core.Imaging;

/// <summary>
/// Extracts the largest displayable JPEG embedded in a TIFF-based RAW file (PEF, ARW, CR2,
/// NEF, DNG). Walks the IFD chain and SubIFDs; skips lossless (SOF3) streams such as the raw
/// sensor data in CR2's IFD3.
/// </summary>
public static class RawPreview
{
    private const int MaxIfds = 64;

    public static byte[]? Extract(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 8)
            return null;
        var order = reader.ReadUInt16();
        var littleEndian = order == 0x4949;
        if (!littleEndian && order != 0x4D4D)
            return null;

        ushort U16() => littleEndian ? reader.ReadUInt16() : BinaryPrimitives.ReverseEndianness(reader.ReadUInt16());
        uint U32() => littleEndian ? reader.ReadUInt32() : BinaryPrimitives.ReverseEndianness(reader.ReadUInt32());

        U16();
        var queue = new Queue<uint>([U32()]);
        var seen = new HashSet<uint>();
        var candidates = new List<(uint Offset, uint Length)>();
        while (queue.Count > 0 && seen.Count < MaxIfds)
        {
            var ifd = queue.Dequeue();
            if (ifd < 8 || ifd + 2 > stream.Length || !seen.Add(ifd))
                continue;

            stream.Position = ifd;
            int count = U16();
            if (count > 1000 || ifd + 2 + count * 12L + 4 > stream.Length)
                continue;

            uint jpegOffset = 0, jpegLength = 0, stripOffset = 0, stripLength = 0, compression = 0, stripCount = 0;
            for (var i = 0; i < count; i++)
            {
                var tag = U16();
                var type = U16();
                var valueCount = U32();
                var valuePosition = stream.Position;
                var value = type == 3 && valueCount == 1 ? U16() : U32();
                stream.Position = valuePosition + 4;
                switch (tag)
                {
                    case 0x0201:
                        jpegOffset = value;
                        break;
                    case 0x0202:
                        jpegLength = value;
                        break;
                    case 0x0111:
                        stripOffset = value;
                        stripCount = valueCount;
                        break;
                    case 0x0117:
                        stripLength = value;
                        break;
                    case 0x0103:
                        compression = value;
                        break;
                    case 0x014A:
                        if (valueCount == 1)
                        {
                            queue.Enqueue(value);
                        }
                        else if (valueCount < 16 && value + valueCount * 4L <= stream.Length)
                        {
                            var back = stream.Position;
                            stream.Position = value;
                            for (var k = 0; k < valueCount; k++)
                                queue.Enqueue(U32());
                            stream.Position = back;
                        }

                        break;
                }
            }

            queue.Enqueue(U32());
            if (jpegLength > 0)
                candidates.Add((jpegOffset, jpegLength));
            if (compression is 6 or 7 && stripCount == 1 && stripLength > 0)
                candidates.Add((stripOffset, stripLength));
        }

        foreach (var (offset, length) in candidates.OrderByDescending(c => c.Length))
        {
            if (offset + (long)length > stream.Length || length < 4 || length > int.MaxValue)
                continue;
            stream.Position = offset;
            var buffer = reader.ReadBytes((int)length);
            if (IsDisplayableJpeg(buffer))
                return buffer;
        }

        return null;
    }

    /// <summary>Baseline, extended or progressive JPEG; lossless and other SOF types are rejected.</summary>
    internal static bool IsDisplayableJpeg(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            return false;
        var i = 2;
        while (i + 1 < data.Length && data[i] == 0xFF)
        {
            i++;
            while (i < data.Length && data[i] == 0xFF)
                i++;
            if (i >= data.Length)
                return false;
            var marker = data[i++];
            if (marker is 0xDA or 0xD9)
                return false;
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
                continue;
            if (marker is 0xC0 or 0xC1 or 0xC2)
                return true;
            if (marker is 0xC3 or (>= 0xC5 and <= 0xCF and not 0xC8 and not 0xCC))
                return false;
            if (i + 2 > data.Length)
                return false;
            var length = data[i] << 8 | data[i + 1];
            if (length < 2)
                return false;
            i += length;
        }

        return false;
    }
}
