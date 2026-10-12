using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ZXing;
using ZXing.Common;

namespace JeekPhoto.Client.Remote;

/// <summary>Finds a QR code in a picture, such as a forwarded chat screenshot of the pairing code.</summary>
public static class QrDecoder
{
    public static string? Decode(Bitmap bitmap)
    {
        // Large screenshots decode better (and faster) a little smaller; small ones as they are.
        foreach (var side in new[] { 0, 1600, 1000 })
        {
            if (side > 0 && Math.Max(bitmap.PixelSize.Width, bitmap.PixelSize.Height) <= side)
                continue;
            using var scaled = side == 0 ? null : Scale(bitmap, side);
            if (DecodeOnce(scaled ?? bitmap) is { } text)
                return text;
        }

        return null;
    }

    private static Bitmap Scale(Bitmap bitmap, int side)
    {
        var scale = (double)side / Math.Max(bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        return bitmap.CreateScaledBitmap(new PixelSize((int)(bitmap.PixelSize.Width * scale), (int)(bitmap.PixelSize.Height * scale)));
    }

    private static string? DecodeOnce(Bitmap bitmap)
    {
        int width = bitmap.PixelSize.Width, height = bitmap.PixelSize.Height;
        // Through a BGRA bitmap, whatever the picture's own pixel format.
        var pixels = new byte[width * height * 4];
        using (var copy = new WriteableBitmap(bitmap.PixelSize, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque))
        {
            using (var target = copy.Lock())
                bitmap.CopyPixels(target);
            using var locked = copy.Lock();
            for (var y = 0; y < height; y++)
                Marshal.Copy(locked.Address + y * locked.RowBytes, pixels, y * width * 4, width * 4);
        }

        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions { TryHarder = true, PossibleFormats = [BarcodeFormat.QR_CODE] },
        };
        return reader.Decode(new RGBLuminanceSource(pixels, width, height, RGBLuminanceSource.BitmapFormat.BGRA32))?.Text;
    }
}
