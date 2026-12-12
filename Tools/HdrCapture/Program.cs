using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

// HdrCapture <window title part> [output.png]
//   Captures the window's area of the screen as linear light and prints its luminance in nits
//   (max, 99.9th and 99th percentile, share brighter than SDR white). The PNG maps SDR white to
//   80% grey and compresses what is brighter, so HDR highlights stay visible in an SDR picture.
//   Titles may use \u escapes (浏览 for 浏览).

if (args.Length < 1)
{
    Console.Error.WriteLine("Usage: HdrCapture <window title part> [output.png]");
    return 2;
}

Native.SetProcessDpiAwarenessContext(-4); // per monitor v2: real pixels
var title = System.Text.RegularExpressions.Regex.Unescape(args[0]);
var window = Native.FindWindow(title);
if (window == IntPtr.Zero)
{
    Console.Error.WriteLine($"No visible window whose title contains \"{title}\".");
    return 1;
}

// In front, so the capture is of this window and not whatever covers it.
Native.ShowWindow(window, 9);
Native.SetForegroundWindow(window);
Thread.Sleep(700);
Native.GetWindowRect(window, out var rect);
using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
IDXGIOutput6? output = null;
IDXGIAdapter1? adapter = null;
long bestArea = 0;
int centerX = rect.Left + (rect.Right - rect.Left) / 2;
int centerY = rect.Top + (rect.Bottom - rect.Top) / 2;
for (uint a = 0; factory.EnumAdapters1(a, out var candidate).Success; a++)
{
    var keptCandidate = false;
    for (uint o = 0; candidate.EnumOutputs(o, out var each).Success; o++)
    {
        using (each)
        {
            var bounds = each.Description.DesktopCoordinates;
            var containsCenter = centerX >= bounds.Left && centerX < bounds.Right && centerY >= bounds.Top && centerY < bounds.Bottom;
            var overlapW = Math.Max(0, Math.Min(rect.Right, bounds.Right) - Math.Max(rect.Left, bounds.Left));
            var overlapH = Math.Max(0, Math.Min(rect.Bottom, bounds.Bottom) - Math.Max(rect.Top, bounds.Top));
            var area = (long)overlapW * overlapH;
            if (containsCenter || area > bestArea)
            {
                output?.Dispose();
                if (adapter is not null && !ReferenceEquals(adapter, candidate))
                    adapter.Dispose();
                output = each.QueryInterface<IDXGIOutput6>();
                adapter = candidate;
                keptCandidate = true;
                bestArea = containsCenter ? long.MaxValue : area;
                if (containsCenter)
                    break;
            }
        }
    }

    if (!keptCandidate)
        candidate.Dispose();
    if (bestArea == long.MaxValue)
        break;
}

if (output is null || adapter is null)
{
    output?.Dispose();
    adapter?.Dispose();
    Console.Error.WriteLine("The window is on no output.");
    return 1;
}

using var ownedOutput = output;
using var ownedAdapter = adapter;

var description = output.Description1;
var desktop = description.DesktopCoordinates;
Console.WriteLine($"Output {description.DeviceName}: {description.ColorSpace}, peak {description.MaxLuminance} nits, SDR white {Native.SdrWhiteNits(description.DeviceName):0} nits");

D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, null, out var device).CheckError();
if (device is null)
{
    Console.Error.WriteLine("D3D11CreateDevice returned null.");
    return 1;
}
using (device)
using (var duplication = DuplicateAsFloat(output, device))
{
    // The first frames may carry no image yet.
    ID3D11Texture2D? frame = null;
    for (var attempt = 0; attempt < 20 && frame is null; attempt++)
    {
        var result = duplication.AcquireNextFrame(500, out var info, out var resource);
        if (result.Failure)
            continue;
        if (info.LastPresentTime == 0 && attempt < 19)
        {
            resource.Dispose();
            duplication.ReleaseFrame();
            continue;
        }

        using (resource)
        {
            using var texture = resource.QueryInterface<ID3D11Texture2D>();
            var staging = texture.Description with
            {
                Usage = ResourceUsage.Staging, BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read, MiscFlags = ResourceOptionFlags.None,
            };
            frame = device.CreateTexture2D(staging);
            device.ImmediateContext.CopyResource(frame, texture);
        }

        duplication.ReleaseFrame();
    }

    if (frame is null)
    {
        Console.Error.WriteLine("No frame captured.");
        return 1;
    }

    using (frame)
    {
        var map = device.ImmediateContext.Map(frame, 0, MapMode.Read);
        try
        {
            int left = Math.Max(0, rect.Left - desktop.Left), top = Math.Max(0, rect.Top - desktop.Top);
            int width = Math.Min(rect.Right, desktop.Right) - Math.Max(rect.Left, desktop.Left);
            int height = Math.Min(rect.Bottom, desktop.Bottom) - Math.Max(rect.Top, desktop.Top);
            if (width <= 0 || height <= 0)
            {
                Console.Error.WriteLine($"Window has no visible area on output ({width}x{height}).");
                return 1;
            }
            var nits = new float[width * height];
            var rgb = new float[width * height * 3];
            unsafe
            {
                for (var y = 0; y < height; y++)
                {
                    var row = (Half*)((byte*)map.DataPointer + (top + y) * map.RowPitch) + left * 4;
                    for (var x = 0; x < width; x++)
                    {
                        float r = (float)row[x * 4], g = (float)row[x * 4 + 1], b = (float)row[x * 4 + 2];
                        var i = y * width + x;
                        rgb[i * 3] = r;
                        rgb[i * 3 + 1] = g;
                        rgb[i * 3 + 2] = b;
                        nits[i] = Math.Max(0, (0.2126f * r + 0.7152f * g + 0.0722f * b) * 80);
                    }
                }
            }

            var sdrWhite = Native.SdrWhiteNits(description.DeviceName);
            var sorted = (float[])nits.Clone();
            Array.Sort(sorted);
            float Percentile(double p) => sorted[Math.Clamp((int)(p * (sorted.Length - 1)), 0, sorted.Length - 1)];
            var above = nits.Count(n => n > sdrWhite * 1.05) / (double)nits.Length;
            Console.WriteLine($"Window {width}x{height}: max {sorted[^1]:0} nits, 99.9% {Percentile(0.999):0}, 99% {Percentile(0.99):0}, " +
                              $"median {Percentile(0.5):0}; {above:P2} brighter than SDR white");
            if (args.Length > 1)
                Save(args[1], rgb, width, height, sdrWhite / 80);
        }
        finally
        {
            device.ImmediateContext.Unmap(frame, 0);
        }
    }
}

return 0;

// IDXGIOutput5::DuplicateOutput1 asking for FP16 (scRGB) frames, called through the vtable: the
// wrapper crashes in it. Slot 26: IUnknown 3, IDXGIObject 4, IDXGIOutput 12, IDXGIOutput1 4, 2/3/4 one each.
static unsafe IDXGIOutputDuplication DuplicateAsFloat(IDXGIOutput6 output, ID3D11Device device)
{
    using var output5 = output.QueryInterface<IDXGIOutput5>();
    var self = output5.NativePointer;
    var duplicate = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, Format*, IntPtr*, int>)(*(void***)self)[26];
    var format = Format.R16G16B16A16_Float;
    IntPtr result;
    Marshal.ThrowExceptionForHR(duplicate(self, device.NativePointer, 0, 1, &format, &result));
    return new IDXGIOutputDuplication(result);
}

// SDR white to 80% grey; brighter compressed (Reinhard on the excess), so highlights stay visible.
static void Save(string path, float[] rgb, int width, int height, float sdrWhite)
{
    using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
    var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
    try
    {
        var bytes = new byte[data.Stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 3;
                for (var c = 0; c < 3; c++)
                {
                    var v = Math.Max(0, rgb[i + c] / sdrWhite);
                    var mapped = v <= 1 ? v * 0.8f : 0.8f + 0.2f * (1 - 1 / v);
                    var srgb = mapped <= 0.0031308f ? mapped * 12.92f : 1.055f * MathF.Pow(mapped, 1 / 2.4f) - 0.055f;
                    bytes[y * data.Stride + x * 3 + 2 - c] = (byte)Math.Clamp(srgb * 255 + 0.5f, 0, 255);
                }
            }
        }

        Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
    }
    finally
    {
        bitmap.UnlockBits(data);
    }
    bitmap.Save(path, ImageFormat.Png);
    Console.WriteLine($"Saved {path}");
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    public static extern bool SetProcessDpiAwarenessContext(nint context);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hwnd);

    public static IntPtr FindWindow(string part)
    {
        var found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            var text = new StringBuilder(512);
            GetWindowText(hwnd, text, 512);
            if (!IsWindowVisible(hwnd) || !text.ToString().Contains(part, StringComparison.OrdinalIgnoreCase))
                return true;
            found = hwnd;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    // DisplayConfig: the SDR white level Windows uses for SDR content on an HDR screen.
    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint Low;
        public int High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo
    {
        public Luid SourceAdapter;
        public uint SourceId;
        public uint SourceModeIndex;
        public uint SourceStatus;
        public Luid TargetAdapter;
        public uint TargetId;
        public uint TargetModeIndex;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public uint RefreshNumerator;
        public uint RefreshDenominator;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint TargetStatus;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceDeviceName
    {
        public uint Type, Size;
        public Luid Adapter;
        public uint Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SdrWhiteLevel
    {
        public uint Type, Size;
        public Luid Adapter;
        public uint Id;
        public uint Level;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths, ref uint modeCount, [Out] byte[] modes, IntPtr topology);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName request);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref SdrWhiteLevel request);

    /// <summary>Nits of SDR white on the display with this GDI name; 80 when unknown.</summary>
    public static float SdrWhiteNits(string gdiName)
    {
        const uint OnlyActivePaths = 2;
        if (GetDisplayConfigBufferSizes(OnlyActivePaths, out var pathCount, out var modeCount) != 0)
            return 80;
        var paths = new PathInfo[pathCount];
        var modes = new byte[modeCount * 64];
        if (QueryDisplayConfig(OnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
            return 80;
        foreach (var path in paths.Take((int)pathCount))
        {
            var name = new SourceDeviceName { Type = 1, Size = (uint)Marshal.SizeOf<SourceDeviceName>(), Adapter = path.SourceAdapter, Id = path.SourceId };
            if (DisplayConfigGetDeviceInfo(ref name) != 0 || name.ViewGdiDeviceName != gdiName)
                continue;
            var white = new SdrWhiteLevel { Type = 11, Size = (uint)Marshal.SizeOf<SdrWhiteLevel>(), Adapter = path.TargetAdapter, Id = path.TargetId };
            if (DisplayConfigGetDeviceInfo(ref white) == 0 && white.Level > 0)
                return white.Level / 1000f * 80;
        }

        return 80;
    }
}
