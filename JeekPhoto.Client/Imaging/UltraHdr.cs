using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace JeekPhoto.Client.Imaging;

/// <summary>
/// How the gain map turns the SDR picture into HDR (Adobe/Google "hdrgm" XMP, values as log2):
/// per channel, log boost = mix(min, max, gain^(1/gamma)); HDR = (SDR + offsetSdr) · 2^(boost · w) − offsetHdr,
/// where w grows from 0 to 1 as the display's headroom goes from capacity min to max.
/// </summary>
public sealed record GainMapParams(
    float[] Min,
    float[] Max,
    float[] Gamma,
    float[] OffsetSdr,
    float[] OffsetHdr,
    float CapacityMin,
    float CapacityMax);

/// <summary>The gain map of an Ultra HDR JPEG: the second picture, its parameters, and whether the base is Display P3.</summary>
public sealed record UltraHdrInfo(byte[] GainMapJpeg, GainMapParams Params, bool DisplayP3);

/// <summary>
/// Reads Ultra HDR JPEGs (the phones' HDR photos and the server's HDR previews): the multi-picture
/// (MPF) index finds the gain map JPEG after the main one, its XMP carries the parameters.
/// </summary>
public static partial class UltraHdr
{
    public static UltraHdrInfo? Parse(byte[] jpeg)
    {
        try
        {
            if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
                return null;
            var segments = Segments(jpeg, 0);
            var mpf = segments.FirstOrDefault(s => s.Marker == 0xE2 && StartsWith(jpeg, s.Offset, "MPF\0"u8));
            var range = mpf.Length > 0 ? GainMapRange(jpeg, mpf.Offset + 4) : ContainerGainMapRange(jpeg, segments);
            if (range is not var (start, length) || start < 0 || start + length > jpeg.Length)
                return null;
            var gainMap = jpeg.AsSpan(start, length).ToArray();
            if (ParamsOf(gainMap) is not { } parameters)
                return null;
            return new UltraHdrInfo(gainMap, parameters, IsDisplayP3(jpeg, segments));
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or FormatException)
        {
            return null;
        }
    }

    private readonly record struct Segment(byte Marker, int Offset, int Length);

    /// <summary>Marker segments up to the image data; offsets point after the length field.</summary>
    private static List<Segment> Segments(byte[] data, int start)
    {
        var list = new List<Segment>();
        var position = start + 2;
        while (position + 4 <= data.Length && data[position] == 0xFF)
        {
            var marker = data[position + 1];
            if (marker is 0xDA or 0xD9)
                break;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position + 2));
            list.Add(new Segment(marker, position + 4, length - 2));
            position += 2 + length;
        }

        return list;
    }

    private static bool StartsWith(byte[] data, int offset, ReadOnlySpan<byte> prefix) =>
        offset + prefix.Length <= data.Length && data.AsSpan(offset, prefix.Length).SequenceEqual(prefix);

    /// <summary>
    /// The second MP entry (the gain map): offsets are relative to the MPF's TIFF header.
    /// MP entries are 16 bytes: attributes, size, offset, two dependent image entries.
    /// </summary>
    private static (int Start, int Length)? GainMapRange(byte[] data, int tiff)
    {
        var little = data[tiff] == 'I';
        uint U32(int at) => little ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at)) : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
        ushort U16(int at) => little ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at)) : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));
        var ifd = tiff + (int)U32(tiff + 4);
        var count = U16(ifd);
        for (var i = 0; i < count; i++)
        {
            var entry = ifd + 2 + i * 12;
            if (U16(entry) != 0xB002)
                continue;
            var entries = tiff + (int)U32(entry + 8);
            var images = (int)U32(entry + 4) / 16;
            if (images < 2)
                return null;
            var second = entries + 16;
            return (tiff + (int)U32(second + 8), (int)U32(second + 4));
        }

        return null;
    }

    /// <summary>
    /// Files without an MPF index (some edited on the phone) list the gain map only in the main
    /// picture's XMP container directory: it is the last Item:Length bytes of the file.
    /// </summary>
    private static (int Start, int Length)? ContainerGainMapRange(byte[] jpeg, List<Segment> segments)
    {
        foreach (var segment in segments)
        {
            if (segment.Marker != 0xE1 || !StartsWith(jpeg, segment.Offset, "http://ns.adobe.com/xap/1.0/\0"u8))
                continue;
            var xmp = Encoding.UTF8.GetString(jpeg, segment.Offset, segment.Length);
            var item = Regex.Match(xmp, @"Item:Semantic=""GainMap""[^>]*?Item:Length=""(\d+)""", RegexOptions.Singleline);
            if (item.Success && int.TryParse(item.Groups[1].Value, out var length))
                return (jpeg.Length - length, length);
        }

        return null;
    }

    /// <summary>The hdrgm parameters in the gain map's XMP, as attributes or rdf:Seq lists (one value per channel).</summary>
    private static GainMapParams? ParamsOf(byte[] gainMap)
    {
        foreach (var segment in Segments(gainMap, 0))
        {
            if (segment.Marker != 0xE1 || !StartsWith(gainMap, segment.Offset, "http://ns.adobe.com/xap/1.0/\0"u8))
                continue;
            var xmp = Encoding.UTF8.GetString(gainMap, segment.Offset, segment.Length);
            if (!xmp.Contains("hdrgm:", StringComparison.Ordinal))
                continue;
            if (Values(xmp, "BaseRenditionIsHDR") is [var isHdr] && isHdr != 0)
                return null; // An HDR base needs the inverse; phones do not write these.
            return new GainMapParams(
                Rgb(Values(xmp, "GainMapMin"), 0),
                Rgb(Values(xmp, "GainMapMax"), 1),
                Rgb(Values(xmp, "Gamma"), 1),
                Rgb(Values(xmp, "OffsetSDR"), 1f / 64),
                Rgb(Values(xmp, "OffsetHDR"), 1f / 64),
                Values(xmp, "HDRCapacityMin") is [var capMin, ..] ? capMin : 0,
                Values(xmp, "HDRCapacityMax") is [var capMax, ..] ? capMax : Rgb(Values(xmp, "GainMapMax"), 1).Max());
        }

        return null;
    }

    private static float[] Rgb(float[] values, float fallback) => values.Length switch
    {
        0 => [fallback, fallback, fallback],
        1 or 2 => [values[0], values[0], values[0]],
        _ => [values[0], values[1], values[2]],
    };

    private static float[] Values(string xmp, string name)
    {
        // hdrgm:Name="0.5", or the element form <hdrgm:Name><rdf:Seq><rdf:li>0.5</rdf:li>...</hdrgm:Name>
        if (Regex.Match(xmp, "hdrgm:" + name + @"\s*=\s*""([^""]*)""") is { Success: true } attribute)
            return [Number(attribute.Groups[1].Value)];
        if (Regex.Match(xmp, $@"<hdrgm:{name}>(.*?)</hdrgm:{name}>", RegexOptions.Singleline) is { Success: true } element)
        {
            var items = ListItem().Matches(element.Groups[1].Value).Select(m => Number(m.Groups[1].Value)).ToArray();
            return items.Length > 0 ? items : [Number(element.Groups[1].Value)];
        }

        return [];
    }

    private static float Number(string text) =>
        text.Trim() switch
        {
            "True" or "true" => 1,
            "False" or "false" => 0,
            var value => float.Parse(value, CultureInfo.InvariantCulture),
        };

    [GeneratedRegex(@"<rdf:li>\s*([^<]*?)\s*</rdf:li>")]
    private static partial Regex ListItem();

    /// <summary>Whether the embedded ICC profile is Display P3 (phones' default for HDR photos), by its description.</summary>
    private static bool IsDisplayP3(byte[] jpeg, List<Segment> segments)
    {
        var icc = segments.FirstOrDefault(s => s.Marker == 0xE2 && StartsWith(jpeg, s.Offset, "ICC_PROFILE\0"u8));
        if (icc.Length < 14 + 132)
            return false;
        var profile = jpeg.AsSpan(icc.Offset + 14, icc.Length - 14);
        var count = BinaryPrimitives.ReadInt32BigEndian(profile[128..]);
        for (var i = 0; i < count && 132 + i * 12 + 12 <= profile.Length; i++)
        {
            var tag = profile.Slice(132 + i * 12, 12);
            if (!tag[..4].SequenceEqual("desc"u8))
                continue;
            var offset = BinaryPrimitives.ReadInt32BigEndian(tag[4..]);
            var size = BinaryPrimitives.ReadInt32BigEndian(tag[8..]);
            if (offset < 0 || offset + size > profile.Length)
                return false;
            var data = profile.Slice(offset, size);
            // "desc" (ICC v2) holds ASCII, "mluc" (v4) UTF-16BE: either way the letters are there.
            var ascii = Encoding.ASCII.GetString(data);
            var utf16 = Encoding.BigEndianUnicode.GetString(data[(data.Length % 2)..]);
            return ascii.Contains("P3", StringComparison.Ordinal) || utf16.Contains("P3", StringComparison.Ordinal);
        }

        return false;
    }
}
