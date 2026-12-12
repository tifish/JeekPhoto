using System.Buffers.Binary;
using System.Diagnostics;
using JeekPhoto.Core.Library;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;

namespace JeekPhoto.Core.Imaging;

/// <summary>
/// Turns photos without touching their pixels, by rewriting the orientation that viewers apply. JPEG: the tag in the Exif segment is changed in place; when IFD0 has none, a
/// copy of IFD0 with the tag is appended to the segment (nothing else moves inside it); without
/// an Exif segment a minimal one is inserted. An XMP tiff:Orientation is kept in step. TIFF-based
/// RAW (PEF, ARW, CR2, NEF, DNG): the IFD0 tag is changed in place. HEIC: the irot property and
/// the EXIF tag (see <see cref="HeifOrientation"/>). The file keeps its creation and modification times.
/// </summary>
public static class LosslessRotation
{
    private const ushort OrientationTag = 0x0112;
    private const int MaxSegmentLength = 0xFFFF;

    private static readonly byte[] ExifSignature = "Exif\0\0"u8.ToArray();
    private static readonly byte[] MpfSignature = "MPF\0"u8.ToArray();
    private static readonly byte[] XmpSignature = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
    private static readonly byte[] XmpOrientation = "tiff:Orientation"u8.ToArray();

    public static bool Supports(MediaFormat format) => format is MediaFormat.Jpeg or MediaFormat.Raw or MediaFormat.Heic;

    /// <summary>
    /// The EXIF orientation (1-8) after turning the displayed image a further
    /// <paramref name="clockwiseDegrees"/> (a multiple of 90).
    /// </summary>
    public static int Rotate(int orientation, int clockwiseDegrees)
    {
        // Each orientation as a horizontal flip of the stored pixels (or not) followed by k
        // quarter turns clockwise; turning the result further only adds quarter turns.
        var (turns, flip) = orientation switch
        {
            2 => (0, true),
            3 => (2, false),
            4 => (2, true),
            5 => (3, true),
            6 => (1, false),
            7 => (1, true),
            8 => (3, false),
            _ => (0, false),
        };
        turns = ((turns + clockwiseDegrees / 90) % 4 + 4) % 4;
        return flip ? new[] { 2, 7, 4, 5 }[turns] : new[] { 1, 6, 3, 8 }[turns];
    }

    /// <summary>
    /// Turns the photo at <paramref name="path"/> a further <paramref name="clockwiseDegrees"/>
    /// (a multiple of 90), keeping its times; returns its new orientation.
    /// </summary>
    /// <exception cref="NotSupportedException">The file has no place for the tag that can be written losslessly.</exception>
    public static int RotateFile(string path, MediaFormat format, int clockwiseDegrees)
    {
        if (clockwiseDegrees % 90 != 0)
            throw new ArgumentOutOfRangeException(nameof(clockwiseDegrees), "Rotation must be a multiple of 90 degrees.");
        if (!Supports(format))
            throw new NotSupportedException($"{format} files cannot be rotated losslessly.");
        var file = new FileInfo(path);
        var created = file.CreationTimeUtc;
        var modified = file.LastWriteTimeUtc;

        var data = File.ReadAllBytes(path);
        var orientation = Rotate(ReadOrientation(data, format), clockwiseDegrees);
        var patches = new List<(int Offset, int Length)>();
        var rewritten = format switch
        {
            MediaFormat.Jpeg => EditJpeg(data, orientation, patches),
            MediaFormat.Raw => EditTiff(data, 0, data.Length, orientation, patches)
                ? null
                : throw new NotSupportedException("The RAW file has no orientation tag to change."),
            MediaFormat.Heic => HeifOrientation.Write(data, orientation, patches),
            _ => throw new UnreachableException(),
        };

        var result = rewritten ?? data;
        if (ReadOrientation(result, format) != orientation || (format == MediaFormat.Heic && HeifOrientation.ReadExif(result) != orientation))
            throw new InvalidDataException("The edited file does not read back with the new orientation.");

        if (rewritten is not null)
        {
            // A hidden name, so neither the library watcher nor Syncthing picks the partial file up.
            var temp = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.rotate.tmp");
            try
            {
                File.WriteAllBytes(temp, rewritten);
                // ReplaceFile keeps the original's attributes, security and creation time.
                File.Replace(temp, path, null, ignoreMetadataErrors: true);
            }
            finally
            {
                File.Delete(temp);
            }
        }
        else
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            foreach (var (offset, length) in patches)
            {
                stream.Position = offset;
                stream.Write(data, offset, length);
            }

            stream.Flush(flushToDisk: true);
        }

        File.SetCreationTimeUtc(path, created);
        File.SetLastWriteTimeUtc(path, modified);
        return orientation;
    }

    /// <summary>
    /// The orientation of an image as the server renders it: IFD0 for JPEG and RAW, irot for HEIC;
    /// 1 when there is none.
    /// </summary>
    public static int ReadOrientation(byte[] data, MediaFormat format)
    {
        if (format == MediaFormat.Heic)
            return HeifOrientation.Read(data);
        using var stream = new MemoryStream(data, writable: false);
        var ifd0 = ImageMetadataReader.ReadMetadata(stream).OfType<ExifIfd0Directory>().FirstOrDefault();
        return ifd0 is not null && ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out var value) && value is >= 1 and <= 8 ? value : 1;
    }

    /// <summary>The EXIF orientation tag inside a HEIC file, which phones use; null without one.</summary>
    public static int? ReadHeifExifOrientation(byte[] data) => HeifOrientation.ReadExif(data);

    /// <summary>
    /// Sets the orientation of a JPEG held in <paramref name="data"/>. Changes made in place are
    /// listed in <paramref name="patches"/>; when the file has to grow, the new content is returned.
    /// </summary>
    internal static byte[]? EditJpeg(byte[] data, int orientation, List<(int Offset, int Length)> patches)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            throw new NotSupportedException("The file is not a JPEG.");

        var insertAt = 2;
        int exifSegment = -1;
        var position = 2;
        while (position + 4 <= data.Length)
        {
            if (data[position] != 0xFF)
                throw new InvalidDataException("Broken JPEG segment structure.");
            var marker = data[position + 1];
            if (marker == 0xFF)
            {
                position++;
                continue;
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                position += 2;
                continue;
            }

            if (marker is 0xDA or 0xD9)
                break;

            var length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position + 2));
            if (length < 2 || position + 2 + length > data.Length)
                throw new InvalidDataException("Broken JPEG segment length.");
            var payload = data.AsSpan(position + 4, length - 2);
            if (marker == 0xE1)
            {
                if (exifSegment < 0 && payload.StartsWith(ExifSignature))
                    exifSegment = position;
                else if (payload.StartsWith(XmpSignature))
                    EditXmp(data, position + 4, length - 2, orientation, patches);
            }

            // A new Exif segment goes after the JFIF header, which has to come first.
            if (marker == 0xE0 && insertAt == position)
                insertAt = position + 2 + length;
            position += 2 + length;
        }

        if (exifSegment < 0)
        {
            var segment = NewExifSegment(orientation);
            byte[] grown = [.. data.AsSpan(0, insertAt), .. segment, .. data.AsSpan(insertAt)];
            AdjustMpfAfterGrowth(grown, insertAt, segment.Length);
            return grown;
        }

        var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(exifSegment + 2));
        var tiffStart = exifSegment + 4 + ExifSignature.Length;
        var tiffLength = segmentLength - 2 - ExifSignature.Length;
        if (EditTiff(data, tiffStart, tiffLength, orientation, patches))
            return null;
        return AddOrientationToIfd0(data, exifSegment, tiffStart, tiffLength, orientation);
    }

    /// <summary>
    /// Changes the orientation entry of IFD0 in the TIFF structure at <paramref name="start"/>;
    /// false when IFD0 has none.
    /// </summary>
    internal static bool EditTiff(byte[] data, int start, int length, int orientation, List<(int Offset, int Length)> patches)
    {
        var tiff = new Tiff(data, start, length);
        foreach (var entry in tiff.Ifd0Entries())
        {
            if (tiff.U16(entry) != OrientationTag)
                continue;
            // Whatever type the tag had, SHORT is what the standard asks for.
            tiff.Write(entry, OrientationEntry(tiff.LittleEndian, orientation));
            patches.Add((start + entry, 12));
            return true;
        }

        return false;
    }

    /// <summary>
    /// Appends a copy of IFD0 with an orientation entry to the end of the Exif segment and points
    /// the TIFF header at it. Every other offset keeps pointing at the same bytes.
    /// </summary>
    private static byte[] AddOrientationToIfd0(byte[] data, int segment, int tiffStart, int tiffLength, int orientation)
    {
        var tiff = new Tiff(data, tiffStart, tiffLength);
        var entries = tiff.Ifd0Entries().ToList();
        var next = tiff.U32(tiff.Ifd0 + 2 + entries.Count * 12);

        // Entries stay sorted by tag, as readers may expect.
        var ifd = new List<byte>(2 + (entries.Count + 1) * 12 + 4);
        ifd.AddRange(Tiff.Bytes(tiff.LittleEndian, (ushort)(entries.Count + 1)));
        var orientationEntry = OrientationEntry(tiff.LittleEndian, orientation);
        foreach (var entry in entries)
        {
            if (orientationEntry is not null && tiff.U16(entry) > OrientationTag)
            {
                ifd.AddRange(orientationEntry);
                orientationEntry = null;
            }

            ifd.AddRange(data.AsSpan(tiffStart + entry, 12));
        }

        if (orientationEntry is not null)
            ifd.AddRange(orientationEntry);
        ifd.AddRange(Tiff.Bytes(tiff.LittleEndian, next));

        var padding = tiffLength % 2;
        var growth = padding + ifd.Count;
        var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(segment + 2)) + growth;
        if (segmentLength > MaxSegmentLength)
            throw new NotSupportedException("The Exif segment has no room for an orientation tag.");

        var segmentEnd = tiffStart + tiffLength;
        var result = new byte[data.Length + growth];
        data.AsSpan(0, segmentEnd).CopyTo(result);
        ifd.CopyTo(result, segmentEnd + padding);
        data.AsSpan(segmentEnd).CopyTo(result.AsSpan(segmentEnd + growth));
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(segment + 2), (ushort)segmentLength);
        new Tiff(result, tiffStart, tiffLength + growth).WriteU32(4, (uint)(tiffLength + padding));
        AdjustMpfAfterGrowth(result, segmentEnd, growth);
        return result;
    }

    /// <summary>
    /// Keeps an Ultra HDR / Multi-Picture Format (APP2 "MPF\0") index consistent when the primary
    /// JPEG grows by <paramref name="growth"/> bytes at <paramref name="growthAt"/>: Entry 0's
    /// primary-image size always grows, and secondary image offsets relative to the MPF TIFF header
    /// grow whenever MPF sits before the insertion point.
    /// </summary>
    private static void AdjustMpfAfterGrowth(byte[] jpeg, int growthAt, int growth)
    {
        if (growth <= 0 || jpeg.Length < 4)
            return;

        var position = 2;
        while (position + 4 <= jpeg.Length && jpeg[position] == 0xFF)
        {
            var marker = jpeg[position + 1];
            if (marker == 0xFF)
            {
                position++;
                continue;
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                position += 2;
                continue;
            }

            if (marker is 0xDA or 0xD9)
                break;

            var length = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(position + 2));
            if (length < 2 || position + 2 + length > jpeg.Length)
                break;

            var payloadStart = position + 4;
            var payloadLen = length - 2;
            if (marker == 0xE2 && payloadLen > MpfSignature.Length + 8
                && jpeg.AsSpan(payloadStart, MpfSignature.Length).SequenceEqual(MpfSignature))
            {
                PatchMpfSegment(jpeg, payloadStart + MpfSignature.Length, payloadLen - MpfSignature.Length, growthAt, growth);
            }

            position += 2 + length;
        }
    }

    private static void PatchMpfSegment(byte[] jpeg, int mpfTiffStart, int mpfTiffLength, int growthAt, int growth)
    {
        try
        {
            var tiff = new Tiff(jpeg, mpfTiffStart, mpfTiffLength);
            foreach (var entry in tiff.Ifd0Entries())
            {
                if (tiff.U16(entry) != 0xB002) // MP Entry
                    continue;
                var countBytes = (int)Math.Min(tiff.U32(entry + 4), int.MaxValue);
                var entriesOffset = (int)Math.Min(tiff.U32(entry + 8), int.MaxValue);
                var imageCount = countBytes / 16;
                if (imageCount <= 0 || entriesOffset < 0 || entriesOffset + imageCount * 16 > mpfTiffLength)
                    return;

                // Entry 0 is the primary image: update its byte size if populated.
                var primarySize = tiff.U32(entriesOffset + 4);
                if (primarySize > 0)
                    tiff.WriteU32(entriesOffset + 4, primarySize + (uint)growth);

                // Secondary image offsets are relative to the MPF TIFF header; if MPF sits before
                // the growth point, the secondary images moved further away from MPF by growth.
                if (mpfTiffStart < growthAt)
                {
                    for (var i = 1; i < imageCount; i++)
                    {
                        var offsetField = entriesOffset + i * 16 + 8;
                        var offset = tiff.U32(offsetField);
                        if (offset > 0)
                            tiff.WriteU32(offsetField, offset + (uint)growth);
                    }
                }

                return;
            }
        }
        catch (InvalidDataException)
        {
            // Malformed MPF should not block lossless rotation of the primary image.
        }
    }

    private static byte[] OrientationEntry(bool littleEndian, int orientation) =>
    [
        .. Tiff.Bytes(littleEndian, OrientationTag), .. Tiff.Bytes(littleEndian, (ushort)3),
        .. Tiff.Bytes(littleEndian, 1u), .. Tiff.Bytes(littleEndian, (ushort)orientation), 0, 0,
    ];

    /// <summary>APP1 with a big-endian TIFF header and an IFD0 holding just the orientation.</summary>
    private static byte[] NewExifSegment(int orientation)
    {
        byte[] tiff =
        [
            (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8,
            0, 1,
            0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0,
            0, 0, 0, 0,
        ];
        var length = 2 + ExifSignature.Length + tiff.Length;
        return [0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. ExifSignature, .. tiff];
    }

    /// <summary>Keeps tiff:Orientation="6" or &lt;tiff:Orientation&gt;6&lt;/...&gt; in an XMP packet in step.</summary>
    private static void EditXmp(byte[] data, int start, int length, int orientation, List<(int Offset, int Length)> patches)
    {
        var end = start + length;
        var position = start;
        while (position < end)
        {
            var found = data.AsSpan(position, end - position).IndexOf(XmpOrientation);
            if (found < 0)
                return;
            var value = position + found + XmpOrientation.Length;
            if (value + 2 < end && data[value] == '=' && data[value + 1] is (byte)'"' or (byte)'\'')
                value += 2;
            else if (value + 1 < end && data[value] == '>')
                value += 1;
            else
                value = -1;
            // Only a single digit, so the packet keeps its size.
            if (value > 0 && data[value] is >= (byte)'1' and <= (byte)'8' && value + 1 < end && data[value + 1] is < (byte)'0' or > (byte)'9')
            {
                data[value] = (byte)('0' + orientation);
                patches.Add((value, 1));
            }

            position += found + XmpOrientation.Length;
        }
    }

    /// <summary>Reads and writes a TIFF structure inside a buffer; offsets are relative to its header.</summary>
    private readonly struct Tiff
    {
        private readonly byte[] _data;
        private readonly int _start;
        private readonly int _length;

        public Tiff(byte[] data, int start, int length)
        {
            _data = data;
            _start = start;
            _length = length;
            if (length < 8 || start < 0 || start + length > data.Length)
                throw new InvalidDataException("TIFF header missing.");
            LittleEndian = data[start] == 'I' && data[start + 1] == 'I';
            if (!LittleEndian && !(data[start] == 'M' && data[start + 1] == 'M'))
                throw new InvalidDataException("Unknown TIFF byte order.");
            Ifd0 = (int)Math.Min(U32(4), int.MaxValue);
        }

        public static byte[] Bytes(bool littleEndian, ushort value)
        {
            var bytes = new byte[2];
            if (littleEndian)
                BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
            else
                BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
            return bytes;
        }

        public static byte[] Bytes(bool littleEndian, uint value)
        {
            var bytes = new byte[4];
            if (littleEndian)
                BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            else
                BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            return bytes;
        }

        public bool LittleEndian { get; }

        public int Ifd0 { get; }

        /// <summary>Offsets of IFD0's 12-byte entries.</summary>
        public IEnumerable<int> Ifd0Entries()
        {
            if (Ifd0 < 8 || Ifd0 + 2 > _length)
                throw new InvalidDataException("IFD0 lies outside the TIFF structure.");
            int count = U16(Ifd0);
            if (count > 1000 || Ifd0 + 2 + count * 12 + 4 > _length)
                throw new InvalidDataException("IFD0 is damaged.");
            for (var i = 0; i < count; i++)
                yield return Ifd0 + 2 + i * 12;
        }

        public ushort U16(int offset)
        {
            var span = _data.AsSpan(_start + offset, 2);
            return LittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(span) : BinaryPrimitives.ReadUInt16BigEndian(span);
        }

        public uint U32(int offset)
        {
            var span = _data.AsSpan(_start + offset, 4);
            return LittleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(span) : BinaryPrimitives.ReadUInt32BigEndian(span);
        }

        public void Write(int offset, byte[] bytes) => bytes.CopyTo(_data, _start + offset);

        public void WriteU32(int offset, uint value) => Write(offset, Bytes(LittleEndian, value));
    }
}
