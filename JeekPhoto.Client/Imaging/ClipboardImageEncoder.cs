using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace JeekPhoto.Client.Imaging;

/// <summary>Encoded clipboard payloads for one upright image: PNG (with alpha) and 24-bit bottom-up CF_DIB.</summary>
public sealed record ClipboardImageData(byte[] PngBytes, byte[] DibBytes, int Width, int Height);

/// <summary>
/// Decodes an image stream into clipboard-ready PNG and CF_DIB payloads, applying EXIF orientation
/// and any unsaved viewer rotation so pasting into WeChat, Paint, browsers, and Office yields an
/// upright image with broad format compatibility.
/// </summary>
public static class ClipboardImageEncoder
{
    /// <summary>Images larger than this on the long side are scaled down so clipboard allocation stays bounded.</summary>
    public const int MaxSide = 12000;

    private const int BitmapInfoHeaderSize = 40;
    private const int PixelsPerMeter96Dpi = 3780;

    /// <summary>Decodes encoded image bytes (JPEG, PNG, WebP, GIF, BMP, ...) into upright PNG + CF_DIB payloads.</summary>
    public static ClipboardImageData DecodeAndEncode(byte[] encodedBytes, int clockwiseTurnDegrees = 0)
    {
        ArgumentNullException.ThrowIfNull(encodedBytes);
        var orientation = ExifOrientation.Read(encodedBytes);
        var effectiveOrientation = ExifOrientation.CombineWithClockwiseTurn(orientation, clockwiseTurnDegrees);

        using var input = new MemoryStream(encodedBytes, writable: false);
        var bitmap = new Bitmap(input);
        try
        {
            if (Math.Max(bitmap.PixelSize.Width, bitmap.PixelSize.Height) > MaxSide)
            {
                var scale = (double)MaxSide / Math.Max(bitmap.PixelSize.Width, bitmap.PixelSize.Height);
                var scaled = bitmap.CreateScaledBitmap(new PixelSize(
                    Math.Max(1, (int)Math.Round(bitmap.PixelSize.Width * scale)),
                    Math.Max(1, (int)Math.Round(bitmap.PixelSize.Height * scale))));
                bitmap.Dispose();
                bitmap = scaled;
            }

            return EncodeBitmap(bitmap, effectiveOrientation);
        }
        finally
        {
            bitmap.Dispose();
        }
    }

    /// <summary>Converts an already-decoded Avalonia bitmap into upright PNG + CF_DIB payloads.</summary>
    public static ClipboardImageData EncodeBitmap(Bitmap bitmap, int orientation = 1, int clockwiseTurnDegrees = 0)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var effectiveOrientation = ExifOrientation.CombineWithClockwiseTurn(orientation, clockwiseTurnDegrees);
        int width = bitmap.PixelSize.Width, height = bitmap.PixelSize.Height;
        if (width <= 0 || height <= 0)
            throw new InvalidDataException("Image has invalid dimensions.");

        var srcPixels = new byte[checked(width * height * 4)];
        using var extracted = new WriteableBitmap(bitmap.PixelSize, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using (var locked = extracted.Lock())
        {
            bitmap.CopyPixels(locked);
            var rowBytes = width * 4;
            for (var y = 0; y < height; y++)
                Marshal.Copy(locked.Address + y * locked.RowBytes, srcPixels, y * rowBytes, rowBytes);
        }

        if (effectiveOrientation == 1)
        {
            using var pngStream = new MemoryStream();
            extracted.Save(pngStream, PngBitmapEncoderOptions.Default);
            var dib = EncodeDib24(srcPixels, width, height);
            return new ClipboardImageData(pngStream.ToArray(), dib, width, height);
        }

        var (uprightPixels, outWidth, outHeight) = ApplyOrientation(srcPixels, width, height, effectiveOrientation);
        using var uprightBitmap = new WriteableBitmap(new PixelSize(outWidth, outHeight), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using (var locked = uprightBitmap.Lock())
        {
            var rowBytes = outWidth * 4;
            for (var y = 0; y < outHeight; y++)
                Marshal.Copy(uprightPixels, y * rowBytes, locked.Address + y * locked.RowBytes, rowBytes);
        }

        using var outPngStream = new MemoryStream();
        uprightBitmap.Save(outPngStream, PngBitmapEncoderOptions.Default);
        var outDib = EncodeDib24(uprightPixels, outWidth, outHeight);
        return new ClipboardImageData(outPngStream.ToArray(), outDib, outWidth, outHeight);
    }

    /// <summary>Transforms tightly packed BGRA8888 pixels by an EXIF orientation (1-8) and optional clockwise turn.</summary>
    public static (byte[] Bgra, int Width, int Height) ApplyOrientation(
        ReadOnlySpan<byte> srcBgra,
        int width,
        int height,
        int orientation,
        int clockwiseTurnDegrees = 0)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");
        var requiredBytes = checked(width * height * 4);
        if (srcBgra.Length < requiredBytes)
            throw new ArgumentException("Source buffer is smaller than width * height * 4.", nameof(srcBgra));

        var effective = ExifOrientation.CombineWithClockwiseTurn(orientation, clockwiseTurnDegrees);
        if (effective == 1)
            return (srcBgra[..requiredBytes].ToArray(), width, height);

        var swaps = ExifOrientation.SwapsDimensions(effective);
        var outWidth = swaps ? height : width;
        var outHeight = swaps ? width : height;
        var dstBytes = new byte[requiredBytes];

        var src = MemoryMarshal.Cast<byte, uint>(srcBgra[..requiredBytes]);
        var dst = MemoryMarshal.Cast<byte, uint>(dstBytes.AsSpan());

        for (var y = 0; y < height; y++)
        {
            var srcRow = y * width;
            for (var x = 0; x < width; x++)
            {
                var (dx, dy) = effective switch
                {
                    2 => (width - 1 - x, y),
                    3 => (width - 1 - x, height - 1 - y),
                    4 => (x, height - 1 - y),
                    5 => (y, x),
                    6 => (height - 1 - y, x),
                    7 => (height - 1 - y, width - 1 - x),
                    8 => (y, width - 1 - x),
                    _ => (x, y),
                };
                dst[dy * outWidth + dx] = src[srcRow + x];
            }
        }

        return (dstBytes, outWidth, outHeight);
    }

    /// <summary>
    /// Encodes tightly packed straight BGRA8888 pixels as a 24-bit bottom-up BI_RGB CF_DIB
    /// (BITMAPINFOHEADER + pixel rows). Transparent pixels are composited onto white so legacy
    /// Win32 apps such as WeChat and Paint never show black fringes.
    /// </summary>
    public static byte[] EncodeDib24(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");
        var requiredBytes = checked(width * height * 4);
        if (bgra.Length < requiredBytes)
            throw new ArgumentException("Source buffer is smaller than width * height * 4.", nameof(bgra));

        var stride = checked(((width * 3) + 3) & ~3);
        var imageSize = checked(stride * height);
        var dib = new byte[checked(BitmapInfoHeaderSize + imageSize)];
        var header = dib.AsSpan(0, BitmapInfoHeaderSize);

        BinaryPrimitives.WriteInt32LittleEndian(header[0..4], BitmapInfoHeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], width);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..12], height); // positive = bottom-up
        BinaryPrimitives.WriteInt16LittleEndian(header[12..14], 1);     // biPlanes
        BinaryPrimitives.WriteInt16LittleEndian(header[14..16], 24);    // biBitCount
        BinaryPrimitives.WriteInt32LittleEndian(header[16..20], 0);     // BI_RGB
        BinaryPrimitives.WriteInt32LittleEndian(header[20..24], imageSize);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..28], PixelsPerMeter96Dpi);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..32], PixelsPerMeter96Dpi);

        for (var y = 0; y < height; y++)
        {
            var srcRow = y * width * 4;
            var dstRow = BitmapInfoHeaderSize + (height - 1 - y) * stride;
            for (var x = 0; x < width; x++)
            {
                var s = srcRow + x * 4;
                var d = dstRow + x * 3;
                var b = bgra[s];
                var g = bgra[s + 1];
                var r = bgra[s + 2];
                var a = bgra[s + 3];
                if (a == 255)
                {
                    dib[d] = b;
                    dib[d + 1] = g;
                    dib[d + 2] = r;
                }
                else if (a == 0)
                {
                    dib[d] = 255;
                    dib[d + 1] = 255;
                    dib[d + 2] = 255;
                }
                else
                {
                    var inv = 255 - a;
                    dib[d] = (byte)((b * a + 255 * inv + 127) / 255);
                    dib[d + 1] = (byte)((g * a + 255 * inv + 127) / 255);
                    dib[d + 2] = (byte)((r * a + 255 * inv + 127) / 255);
                }
            }
        }

        return dib;
    }
}
