using System.Buffers.Binary;
using System.Text;

namespace JeekPhoto.Core.Imaging;

/// <summary>
/// Orientation of HEIC/HEIF files, which is kept in two places that different readers use:
/// libheif (ImageMagick, so the server's previews) and Windows apply the primary item's irot
/// property and ignore EXIF, while Android (the phone's originals) applies the EXIF orientation
/// and ignores irot. Rotating therefore changes both: the irot angle (in place when the image
/// and its thumbnail and gain map already have one, otherwise a new irot property is added and
/// associated with them) and the EXIF orientation tag (always in place). Adding grows the meta
/// box; item data stored after it moves, and iloc is updated to follow.
/// </summary>
internal static class HeifOrientation
{
    private const int MaxDepth = 8;

    /// <summary>EXIF orientation (1, 3, 6, 8) from the primary item's irot; 1 without one.</summary>
    /// <exception cref="NotSupportedException">Mirrored, or not a HEIF file this can read.</exception>
    public static int Read(byte[] data)
    {
        var file = new HeifFile(data);
        if (file.HasMirror())
            throw new NotSupportedException("Mirrored HEIF images cannot be rotated.");
        return file.Targets().Select(file.IrotOf).FirstOrDefault() is { } irot ? OrientationOf(data[irot.Payload] & 3) : 1;
    }

    /// <summary>The EXIF orientation tag of the Exif item, or null without one.</summary>
    public static int? ReadExif(byte[] data)
    {
        var file = new HeifFile(data);
        return file.ExifTiff() is { } tiff ? ExifOrientation(data, tiff.Start, tiff.Length) : null;
    }

    /// <summary>
    /// Sets <paramref name="orientation"/> (1, 3, 6 or 8). In-place changes are listed in
    /// <paramref name="patches"/>; when a property has to be added, the new content is returned.
    /// </summary>
    public static byte[]? Write(byte[] data, int orientation, List<(int Offset, int Length)> patches)
    {
        var angle = orientation switch
        {
            1 => 0,
            8 => 1,
            3 => 2,
            6 => 3,
            _ => throw new NotSupportedException("Mirrored HEIF orientations are not written."),
        };
        var file = new HeifFile(data);
        if (file.HasMirror())
            throw new NotSupportedException("Mirrored HEIF images cannot be rotated.");

        // The phone reads the EXIF tag, so it has to be there to change.
        if (file.ExifTiff() is not { } tiff || !LosslessRotation.EditTiff(data, tiff.Start, tiff.Length, orientation, patches))
            throw new NotSupportedException("The HEIF file has no EXIF orientation tag to change.");

        // The image, its thumbnails and auxiliary images (Apple's HDR gain map) turn together.
        var lacking = new List<int>();
        foreach (var item in file.Targets())
        {
            if (file.IrotOf(item) is { } irot)
            {
                data[irot.Payload] = (byte)((data[irot.Payload] & ~3) | angle);
                patches.Add((irot.Payload, 1));
            }
            else
            {
                lacking.Add(item);
            }
        }

        return lacking.Count == 0 ? null : file.AddIrot(lacking, angle);
    }

    private static int OrientationOf(int counterClockwiseQuarters) => counterClockwiseQuarters switch
    {
        1 => 8,
        2 => 3,
        3 => 6,
        _ => 1,
    };

    private static int? ExifOrientation(byte[] data, int start, int length)
    {
        var little = data[start] == 'I';
        ushort U16(int offset) => little
            ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(start + offset))
            : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(start + offset));
        var ifd = (int)(little
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(start + 4))
            : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(start + 4)));
        if (ifd < 8 || ifd + 2 > length)
            return null;
        int count = U16(ifd);
        for (var i = 0; i < count && ifd + 2 + i * 12 + 12 <= length; i++)
        {
            var entry = ifd + 2 + i * 12;
            if (U16(entry) == 0x0112)
                return U16(entry + 8);
        }

        return null;
    }

    private readonly record struct Box(string Type, int Start, int Payload, int End)
    {
        public int SizeFieldLength => Payload - Start == 8 ? 4 : 0;
    }

    /// <summary>The boxes of one HEIF file that orientation touches.</summary>
    private sealed class HeifFile
    {
        private readonly byte[] _data;
        private readonly Box _meta;
        private readonly Box _iprp;
        private readonly Box _ipco;
        private readonly Box _ipma;
        private readonly Box? _iloc;
        private readonly Box? _idat;
        private readonly List<Box> _properties;
        private readonly Dictionary<int, List<(int Index, int Position)>> _associations = [];
        private readonly Dictionary<int, int> _entryPositions = [];
        private readonly Dictionary<int, string> _itemTypes = [];
        private readonly int _primary;
        private readonly List<int> _related = [];
        private int _offsetSize;
        private int _baseOffsetSize;

        public HeifFile(byte[] data)
        {
            _data = data;
            if (data.Length < 12 || !data.AsSpan(4, 4).SequenceEqual("ftyp"u8))
                throw new NotSupportedException("The file is not HEIF.");
            var top = Children(0, data.Length);
            _meta = top.FirstOrDefault(b => b.Type == "meta");
            if (_meta.Type is null)
                throw new NotSupportedException("The HEIF file has no meta box.");
            var meta = Children(_meta.Payload + 4, _meta.End);
            _iprp = Required(meta, "iprp");
            var iprp = Children(_iprp.Payload, _iprp.End);
            _ipco = Required(iprp, "ipco");
            _ipma = Required(iprp, "ipma");
            _iloc = meta.FirstOrDefault(b => b.Type == "iloc") is { Type: not null } iloc ? iloc : null;
            _idat = meta.FirstOrDefault(b => b.Type == "idat") is { Type: not null } idat ? idat : null;
            _properties = Children(_ipco.Payload, _ipco.End);

            var pitm = Required(meta, "pitm");
            _primary = data[pitm.Payload] == 0 ? U16(pitm.Payload + 4) : (int)U32(pitm.Payload + 4);
            ReadItemTypes(Required(meta, "iinf"));
            ReadAssociations();
            if (meta.FirstOrDefault(b => b.Type == "iref") is { Type: not null } iref)
                ReadRelated(iref);
        }

        /// <summary>The primary item and the thumbnails and auxiliary images that belong to it.</summary>
        public IEnumerable<int> Targets() => [_primary, .. _related];

        public Box? IrotOf(int item) => PropertiesOf(item).FirstOrDefault(p => p.Type == "irot") is { Type: not null } irot ? irot : null;

        public bool HasMirror() => Targets().Any(item => PropertiesOf(item).Any(p => p.Type == "imir"));

        /// <summary>The TIFF structure inside the Exif item.</summary>
        public (int Start, int Length)? ExifTiff()
        {
            var exif = _itemTypes.FirstOrDefault(pair => pair.Value == "Exif").Key;
            if (exif == 0 || ItemExtent(exif) is not { } extent || extent.Length < 4)
                return null;
            var headerOffset = (int)U32(extent.Start);
            var start = extent.Start + 4 + headerOffset;
            var length = extent.Length - 4 - headerOffset;
            return length >= 8 && start + length <= _data.Length && _data[start] == _data[start + 1] && _data[start] is (byte)'I' or (byte)'M'
                ? (start, length)
                : null;
        }

        /// <summary>Adds an irot property for <paramref name="items"/> and returns the new file.</summary>
        public byte[] AddIrot(List<int> items, int angle)
        {
            var wide = (U32(_ipma.Payload) & 1) != 0;
            var index = _properties.Count + 1;
            if (index > (wide ? 0x7FFF : 0x7F))
                throw new NotSupportedException("The HEIF file has too many properties.");

            var insertions = new List<(int Position, byte[] Bytes)>
            {
                (_ipco.End, [0, 0, 0, 9, (byte)'i', (byte)'r', (byte)'o', (byte)'t', (byte)angle]),
            };
            // Transformations are essential: a reader that cannot apply them must not show the image.
            byte[] association = wide ? [(byte)(0x80 | index >> 8), (byte)index] : [(byte)(0x80 | index)];
            foreach (var item in items)
            {
                if (!_entryPositions.TryGetValue(item, out var countPosition))
                    throw new NotSupportedException("A HEIF image has no property associations.");
                if (_data[countPosition] == 0xFF)
                    throw new NotSupportedException("A HEIF image has too many properties.");
                var associations = _associations[item];
                var end = associations.Count == 0 ? countPosition + 1 : associations[^1].Position + association.Length;
                _data[countPosition]++;
                insertions.Add((end, association));
            }

            insertions.Sort((a, b) => a.Position.CompareTo(b.Position));
            int GrowthBefore(long position) => insertions.Where(i => i.Position <= position).Sum(i => i.Bytes.Length);
            int GrowthInside(Box box) => insertions.Where(i => i.Position > box.Start && i.Position <= box.End).Sum(i => i.Bytes.Length);

            // Box sizes, then item locations, are written into the old buffer before it is copied.
            foreach (var box in new[] { _meta, _iprp, _ipco, _ipma })
            {
                if (box.SizeFieldLength == 0)
                    throw new NotSupportedException("HEIF boxes with 64-bit sizes are not changed.");
                BinaryPrimitives.WriteUInt32BigEndian(_data.AsSpan(box.Start), (uint)(box.End - box.Start + GrowthInside(box)));
            }

            ShiftItemLocations(GrowthBefore);

            var result = new byte[_data.Length + insertions.Sum(i => i.Bytes.Length)];
            var from = 0;
            var to = 0;
            foreach (var (position, bytes) in insertions)
            {
                _data.AsSpan(from, position - from).CopyTo(result.AsSpan(to));
                to += position - from;
                bytes.CopyTo(result, to);
                to += bytes.Length;
                from = position;
            }

            _data.AsSpan(from).CopyTo(result.AsSpan(to));
            return result;
        }

        private IEnumerable<Box> PropertiesOf(int item) =>
            _associations.TryGetValue(item, out var list)
                ? list.Where(a => a.Index >= 1 && a.Index <= _properties.Count).Select(a => _properties[a.Index - 1])
                : [];

        private void ReadItemTypes(Box iinf)
        {
            var version = _data[iinf.Payload];
            var start = iinf.Payload + 4 + (version == 0 ? 2 : 4);
            foreach (var infe in Children(start, iinf.End).Where(b => b.Type == "infe"))
            {
                var infeVersion = _data[infe.Payload];
                if (infeVersion < 2)
                    continue;
                var idLength = infeVersion == 2 ? 2 : 4;
                var id = idLength == 2 ? U16(infe.Payload + 4) : (int)U32(infe.Payload + 4);
                var type = infe.Payload + 4 + idLength + 2;
                if (type + 4 <= infe.End)
                    _itemTypes[id] = Encoding.ASCII.GetString(_data, type, 4);
            }
        }

        private void ReadAssociations()
        {
            var version = _data[_ipma.Payload];
            var wide = (U32(_ipma.Payload) & 1) != 0;
            var position = _ipma.Payload + 4;
            var count = U32(position);
            position += 4;
            for (var i = 0; i < count; i++)
            {
                Check(position + (version < 1 ? 3 : 5), _ipma.End);
                var item = version < 1 ? U16(position) : (int)U32(position);
                position += version < 1 ? 2 : 4;
                _entryPositions[item] = position;
                int n = _data[position++];
                var list = new List<(int Index, int Position)>(n);
                for (var k = 0; k < n; k++)
                {
                    Check(position + (wide ? 2 : 1), _ipma.End);
                    list.Add(((wide ? U16(position) & 0x7FFF : _data[position] & 0x7F), position));
                    position += wide ? 2 : 1;
                }

                _associations[item] = list;
            }
        }

        private void ReadRelated(Box iref)
        {
            var wide = _data[iref.Payload] != 0;
            var size = wide ? 4 : 2;
            foreach (var reference in Children(iref.Payload + 4, iref.End))
            {
                if (reference.Type is not ("thmb" or "auxl"))
                    continue;
                var from = Id(reference.Payload);
                int count = U16(reference.Payload + size);
                for (var k = 0; k < count; k++)
                {
                    if (Id(reference.Payload + size + 2 + k * size) == _primary && from != _primary && !_related.Contains(from))
                        _related.Add(from);
                }
            }

            int Id(int position) => wide ? (int)U32(position) : U16(position);
        }

        /// <summary>Where an item's data lies (its first extent): in the file or in idat.</summary>
        private (int Start, int Length)? ItemExtent(int wanted)
        {
            foreach (var location in ItemLocations())
            {
                if (location.Item != wanted || location.Extents.Count == 0)
                    continue;
                var (offset, length) = (location.Base + location.Extents[0].Offset, location.Extents[0].Length);
                if (location.Method == 1)
                {
                    if (_idat is not { } idat)
                        return null;
                    offset += idat.Payload;
                }
                else if (location.Method != 0)
                {
                    return null;
                }

                return offset >= 0 && length > 0 && offset + length <= _data.Length ? ((int)offset, (int)length) : null;
            }

            return null;
        }

        private sealed record Extent(long Offset, long Length, int OffsetPosition);

        private sealed record ItemLocation(int Item, int Method, long Base, int BasePosition, List<Extent> Extents);

        private List<ItemLocation> ItemLocations()
        {
            var result = new List<ItemLocation>();
            if (_iloc is not { } iloc)
                return result;
            var version = _data[iloc.Payload];
            var position = iloc.Payload + 4;
            _offsetSize = _data[position] >> 4;
            var lengthSize = _data[position] & 15;
            _baseOffsetSize = _data[position + 1] >> 4;
            var indexSize = version is 1 or 2 ? _data[position + 1] & 15 : 0;
            position += 2;
            var count = version < 2 ? U16(position) : U32(position);
            position += version < 2 ? 2 : 4;
            for (var i = 0; i < count; i++)
            {
                var item = version < 2 ? U16(position) : (int)U32(position);
                position += version < 2 ? 2 : 4;
                var method = 0;
                if (version is 1 or 2)
                {
                    method = U16(position) & 15;
                    position += 2;
                }

                position += 2;
                var basePosition = position;
                var baseOffset = Read(position, _baseOffsetSize);
                position += _baseOffsetSize;
                int extentCount = U16(position);
                position += 2;
                var extents = new List<Extent>(extentCount);
                for (var k = 0; k < extentCount; k++)
                {
                    position += indexSize;
                    var offsetPosition = position;
                    var offset = Read(position, _offsetSize);
                    position += _offsetSize;
                    var length = Read(position, lengthSize);
                    position += lengthSize;
                    extents.Add(new Extent(offset, length, offsetPosition));
                }

                Check(position, iloc.End);
                result.Add(new ItemLocation(item, method, baseOffset, basePosition, extents));
            }

            return result;
        }

        /// <summary>Moves file offsets of item data that lies after an insertion.</summary>
        private void ShiftItemLocations(Func<long, int> growthBefore)
        {
            foreach (var location in ItemLocations().Where(l => l.Method == 0))
            {
                foreach (var extent in location.Extents)
                {
                    var growth = growthBefore(location.Base + extent.Offset);
                    if (growth == 0)
                        continue;
                    // Data inside one item never straddles meta, so the extents move together.
                    if (_offsetSize > 0)
                        Write(extent.OffsetPosition, _offsetSize, extent.Offset + growth);
                    else if (_baseOffsetSize > 0 && location.Extents.Count == 1)
                        Write(location.BasePosition, _baseOffsetSize, location.Base + growth);
                    else
                        throw new NotSupportedException("HEIF item locations cannot be moved.");
                }
            }
        }

        private List<Box> Children(int start, int end, int depth = 0)
        {
            if (depth > MaxDepth)
                throw new InvalidDataException("HEIF boxes nest too deeply.");
            var boxes = new List<Box>();
            var position = start;
            while (position + 8 <= end)
            {
                long size = U32(position);
                var header = 8;
                if (size == 1)
                {
                    Check(position + 16, end);
                    size = (long)BinaryPrimitives.ReadUInt64BigEndian(_data.AsSpan(position + 8));
                    header = 16;
                }
                else if (size == 0)
                {
                    size = end - position;
                }

                if (size < header || position + size > end)
                    throw new InvalidDataException("Broken HEIF box.");
                boxes.Add(new Box(Encoding.ASCII.GetString(_data, position + 4, 4), position, position + header, (int)(position + size)));
                position += (int)size;
            }

            return boxes;
        }

        private static Box Required(List<Box> boxes, string type) =>
            boxes.FirstOrDefault(b => b.Type == type) is { Type: not null } box ? box : throw new NotSupportedException($"The HEIF file has no {type} box.");

        private long Read(int position, int size) => size switch
        {
            0 => 0,
            4 => U32(position),
            8 => (long)BinaryPrimitives.ReadUInt64BigEndian(_data.AsSpan(position)),
            _ => throw new NotSupportedException($"HEIF field size {size} is not supported."),
        };

        private void Write(int position, int size, long value)
        {
            if (size == 4)
            {
                if (value > uint.MaxValue)
                    throw new NotSupportedException("The HEIF file is too large.");
                BinaryPrimitives.WriteUInt32BigEndian(_data.AsSpan(position), (uint)value);
            }
            else
            {
                BinaryPrimitives.WriteUInt64BigEndian(_data.AsSpan(position), (ulong)value);
            }
        }

        private ushort U16(int position) => BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(position));

        private uint U32(int position) => BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(position));

        private void Check(int position, int end)
        {
            if (position > end || position > _data.Length)
                throw new InvalidDataException("Broken HEIF structure.");
        }
    }
}
