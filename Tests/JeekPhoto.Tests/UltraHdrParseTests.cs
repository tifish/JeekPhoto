using System.Buffers.Binary;
using System.Text;
using JeekPhoto.Client.Imaging;

namespace JeekPhoto.Tests;

/// <summary>The PC client's gain map reader, on synthetic files: only markers and metadata matter to it.</summary>
public class UltraHdrParseTests
{
    private static byte[] Segment(byte marker, byte[] body)
    {
        var length = body.Length + 2;
        return [0xFF, marker, (byte)(length >> 8), (byte)length, .. body];
    }

    private static byte[] Xmp(string inner) =>
        Segment(0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. Encoding.UTF8.GetBytes($"<x:xmpmeta><rdf:RDF><rdf:Description {inner}</rdf:RDF></x:xmpmeta>")]);

    private static byte[] Icc(string description)
    {
        var desc = Encoding.ASCII.GetBytes(description);
        var profile = new byte[132 + 12 + desc.Length];
        BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(128), 1);
        "desc"u8.CopyTo(profile.AsSpan(132));
        BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(136), 144);
        BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(140), desc.Length);
        desc.CopyTo(profile.AsSpan(144));
        return Segment(0xE2, [.. "ICC_PROFILE\0"u8, 1, 1, .. profile]);
    }

    private static byte[] GainMap(string parameters) =>
        [0xFF, 0xD8, .. Xmp($"xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" {parameters}/>"), 0xFF, 0xDA, 0, 2, 0xFF, 0xD9];

    /// <summary>A main picture with an MPF index whose second entry points at the gain map appended after it.</summary>
    private static byte[] WithMpf(byte[] gainMap, string icc = "sRGB")
    {
        // MPF: "MPF\0", big-endian TIFF header, IFD with the MP entry tag pointing at two 16-byte entries.
        var mpf = new byte[4 + 8 + 2 + 12 + 4 + 32];
        "MPF\0"u8.CopyTo(mpf);
        var tiff = 4;
        "MM"u8.CopyTo(mpf.AsSpan(tiff));
        BinaryPrimitives.WriteUInt16BigEndian(mpf.AsSpan(tiff + 2), 42);
        BinaryPrimitives.WriteUInt32BigEndian(mpf.AsSpan(tiff + 4), 8);
        BinaryPrimitives.WriteUInt16BigEndian(mpf.AsSpan(tiff + 8), 1);
        BinaryPrimitives.WriteUInt16BigEndian(mpf.AsSpan(tiff + 10), 0xB002);
        BinaryPrimitives.WriteUInt16BigEndian(mpf.AsSpan(tiff + 12), 7);
        BinaryPrimitives.WriteUInt32BigEndian(mpf.AsSpan(tiff + 14), 32);
        BinaryPrimitives.WriteUInt32BigEndian(mpf.AsSpan(tiff + 18), 8 + 2 + 12 + 4);
        var entries = tiff + 8 + 2 + 12 + 4;
        byte[] head = [0xFF, 0xD8, .. Icc(icc), .. Segment(0xE2, mpf), 0xFF, 0xDA, 0, 2, 0xFF, 0xD9];
        // The second entry: size, then offset relative to the TIFF header (which sits 4 + 4 bytes into its segment).
        var mpfStart = 2 + Icc(icc).Length + 4;
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(mpfStart + entries + 16 + 4), (uint)gainMap.Length);
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(mpfStart + entries + 16 + 8), (uint)(head.Length - (mpfStart + tiff)));
        return [.. head, .. gainMap];
    }

    [Fact]
    public void ReadsParametersThroughMpf()
    {
        var gain = GainMap("hdrgm:Version=\"1.0\" hdrgm:GainMapMin=\"0\" hdrgm:GainMapMax=\"2.21\" hdrgm:Gamma=\"1\" " +
                           "hdrgm:OffsetSDR=\"0\" hdrgm:OffsetHDR=\"0\" hdrgm:HDRCapacityMin=\"0\" hdrgm:HDRCapacityMax=\"2.21\" hdrgm:BaseRenditionIsHDR=\"False\"");
        var info = UltraHdr.Parse(WithMpf(gain, "Display P3"));

        Assert.NotNull(info);
        Assert.Equal(gain, info.GainMapJpeg);
        Assert.Equal([2.21f, 2.21f, 2.21f], info.Params.Max);
        Assert.Equal([0f, 0f, 0f], info.Params.OffsetSdr);
        Assert.Equal(2.21f, info.Params.CapacityMax);
        Assert.True(info.DisplayP3);
    }

    [Fact]
    public void ReadsPerChannelValues()
    {
        var gain = GainMap("hdrgm:Version=\"1.0\" hdrgm:HDRCapacityMax=\"3\">" +
                           "<hdrgm:GainMapMax><rdf:Seq><rdf:li>1</rdf:li><rdf:li>2</rdf:li><rdf:li>3</rdf:li></rdf:Seq></hdrgm:GainMapMax></rdf:Description");
        var info = UltraHdr.Parse(WithMpf(gain));

        Assert.NotNull(info);
        Assert.Equal([1f, 2f, 3f], info.Params.Max);
        // Unspecified offsets take the spec's default of 1/64.
        Assert.Equal(1f / 64, info.Params.OffsetHdr[0]);
        Assert.False(info.DisplayP3);
    }

    [Fact]
    public void FindsTheGainMapThroughTheContainerDirectory()
    {
        var gain = GainMap("hdrgm:Version=\"1.0\" hdrgm:GainMapMax=\"0.6\" hdrgm:HDRCapacityMax=\"0.6\"");
        byte[] main =
        [
            0xFF, 0xD8,
            .. Xmp($"xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\"><Container:Directory><rdf:Seq>" +
                   $"<rdf:li><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>" +
                   $"<rdf:li><Container:Item Item:Semantic=\"GainMap\" Item:Mime=\"image/jpeg\" Item:Length=\"{gain.Length}\"/></rdf:li>" +
                   $"</rdf:Seq></Container:Directory></rdf:Description>"),
            0xFF, 0xDA, 0, 2, 0xFF, 0xD9,
        ];
        var info = UltraHdr.Parse([.. main, .. gain]);

        Assert.NotNull(info);
        Assert.Equal(gain, info.GainMapJpeg);
        Assert.Equal(0.6f, info.Params.Max[1], 4);
    }

    [Fact]
    public void PlainJpegHasNoGainMap() =>
        Assert.Null(UltraHdr.Parse([0xFF, 0xD8, .. Xmp("x=\"1\"/>"), 0xFF, 0xDA, 0, 2, 0xFF, 0xD9]));
}
