using System.Runtime.InteropServices;
using Vortice.DXGI;

namespace JeekPhoto.Client.Imaging;

/// <summary>An HDR screen: its peak brightness and the brightness Windows gives SDR white on it, in nits.</summary>
public sealed record HdrDisplayInfo(float PeakNits, float SdrWhiteNits)
{
    /// <summary>How much brighter than SDR white the screen goes, as log2 (what gain maps are weighted by).</summary>
    public float HeadroomLog2 => MathF.Log2(Math.Max(1, PeakNits / SdrWhiteNits));
}

/// <summary>Whether the monitor a window is on shows HDR (Windows' "使用 HDR" is on), and how bright.</summary>
public static class HdrDisplay
{
    /// <summary>The window's monitor when it is in HDR mode, otherwise null.</summary>
    public static HdrDisplayInfo? For(IntPtr window)
    {
        try
        {
            var monitor = MonitorFromWindow(window, 2); // nearest
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                using (adapter)
                {
                    for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                    {
                        using (output)
                        {
                            if (output.Description.Monitor != monitor)
                                continue;
                            using var output6 = output.QueryInterface<IDXGIOutput6>();
                            var description = output6.Description1;
                            if (description.ColorSpace != ColorSpaceType.RgbFullG2084NoneP2020)
                                return null;
                            return new HdrDisplayInfo(Math.Max(description.MaxLuminance, 400), SdrWhiteNits(description.DeviceName));
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is COMException or SharpGen.Runtime.SharpGenException)
        {
        }

        return null;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    // DisplayConfig: the SDR white level ("SDR 内容亮度") Windows uses for SDR content on an HDR screen.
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
    private static float SdrWhiteNits(string gdiName)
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
