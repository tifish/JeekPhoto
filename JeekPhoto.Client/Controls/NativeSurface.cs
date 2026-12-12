using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace JeekPhoto.Client.Controls;

/// <summary>
/// A native child window to draw into with Direct3D: LibVLC's HDR-capable video output, or the
/// HDR photo renderer. Mouse input it receives (and that of LibVLC's windows inside it, which
/// are disabled so Windows hands theirs to this one) is forwarded to the Avalonia window, so
/// the controls laid out beneath it handle clicks, drags and the wheel as if it were not there.
/// Being native, it covers any Avalonia content in front of it: layouts keep their buttons out
/// of its area.
/// </summary>
public sealed class NativeSurface : NativeControlHost
{
    private const string ClassName = "JeekPhotoNativeSurface";
    private const uint WsChild = 0x40000000, WsVisible = 0x10000000, WsClipChildren = 0x02000000, WsClipSiblings = 0x04000000;
    private const uint WsExNoActivate = 0x08000000;
    private const uint WmSetFocus = 0x0007, WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmSysKeyDown = 0x0104, WmSysKeyUp = 0x0105;
    private const uint WmMouseFirst = 0x0200, WmMouseLast = 0x020E, WmMouseWheel = 0x020A, WmMouseHWheel = 0x020E;
    private const uint GaRoot = 2;
    private const int SwHide = 0, SwShowNa = 8;

    private static readonly WndProc Procedure = WindowProcedure;
    private static bool _registered;
    private bool _nativeVisible = true;

    public NativeSurface()
    {
        IsHitTestVisible = false;
    }

    /// <summary>When true, the child window starts hidden until <see cref="SetNativeVisible"/> reveals it.</summary>
    public bool InitiallyHidden { get; set; }

    /// <summary>Whether the native child window is currently shown.</summary>
    public bool IsNativeVisible => _nativeVisible;

    /// <summary>Shows or hides the native child window without stealing focus or destroying the HWND.</summary>
    public void SetNativeVisible(bool visible)
    {
        _nativeVisible = visible;
        if (Handle != IntPtr.Zero)
            ShowWindow(Handle, visible ? SwShowNa : SwHide);
    }

    /// <summary>The child window, while it exists.</summary>
    public IntPtr Handle { get; private set; }

    /// <summary>Raised when the window was created (or destroyed: zero).</summary>
    public event Action<IntPtr>? HandleChanged;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        Register();
        _nativeVisible = !InitiallyHidden;
        var style = WsChild | WsClipChildren | WsClipSiblings | (_nativeVisible ? WsVisible : 0);
        Handle = CreateWindowEx(WsExNoActivate, ClassName, "", style,
            0, 0, 1, 1, parent.Handle, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        HandleChanged?.Invoke(Handle);
        return new PlatformHandle(Handle, "HWND");
    }

    /// <summary>
    /// Disables the windows another thread created inside this one (LibVLC's video window), so
    /// Windows hands their mouse input to this window, which passes it on to the Avalonia window.
    /// </summary>
    public void DisableChildWindows()
    {
        if (Handle == IntPtr.Zero)
            return;
        EnumChildWindows(Handle, (child, _) =>
        {
            EnableWindow(child, false);
            return true;
        }, IntPtr.Zero);
    }

    private Task _keepAlive = Task.CompletedTask;

    /// <summary>
    /// Keeps the window until the task is done, even after the control left the screen: LibVLC
    /// stops on another thread and still draws into it meanwhile.
    /// </summary>
    public void KeepAlive(Task task) => _keepAlive = _keepAlive.IsCompleted ? task : Task.WhenAll(_keepAlive, task);

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        Handle = IntPtr.Zero;
        HandleChanged?.Invoke(IntPtr.Zero);
        var window = control.Handle;
        if (_keepAlive.IsCompleted)
        {
            DestroyWindow(window);
            return;
        }

        ShowWindow(window, 0);
        _keepAlive.ContinueWith(_ => Dispatcher.UIThread.Post(() => DestroyWindow(window)), TaskScheduler.Default);
    }

    private static void Register()
    {
        if (_registered)
            return;
        var windowClass = new WndClassEx
        {
            Size = (uint)Marshal.SizeOf<WndClassEx>(),
            WndProc = Marshal.GetFunctionPointerForDelegate(Procedure),
            Instance = GetModuleHandle(null),
            Background = GetStockObject(4), // BLACK_BRUSH
            ClassName = ClassName,
        };
        RegisterClassEx(ref windowClass);
        _registered = true;
    }

    private static IntPtr WindowProcedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WmSetFocus)
        {
            var rootWindow = GetAncestor(hwnd, GaRoot);
            if (rootWindow != IntPtr.Zero)
                SetFocus(rootWindow);
            return IntPtr.Zero;
        }

        if (message is WmKeyDown or WmKeyUp or WmSysKeyDown or WmSysKeyUp)
        {
            var rootWindow = GetAncestor(hwnd, GaRoot);
            if (rootWindow != IntPtr.Zero)
                return SendMessage(rootWindow, message, wParam, lParam);
        }

        if (message is < WmMouseFirst or > WmMouseLast)
            return DefWindowProc(hwnd, message, wParam, lParam);
        // To the Avalonia window, in its coordinates (wheel messages carry screen coordinates already).
        var root = GetAncestor(hwnd, GaRoot);
        if (root == IntPtr.Zero)
            return DefWindowProc(hwnd, message, wParam, lParam);
        if (message is not (WmMouseWheel or WmMouseHWheel))
        {
            var point = new Point { X = (short)(lParam.ToInt64() & 0xFFFF), Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF) };
            MapWindowPoints(hwnd, root, ref point, 1);
            lParam = (IntPtr)((point.Y << 16) | (point.X & 0xFFFF));
        }

        return SendMessage(root, message, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern int MapWindowPoints(IntPtr from, IntPtr to, ref Point point, uint count);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint Size;
        public uint Style;
        public IntPtr WndProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr SmallIcon;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WndClassEx windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc proc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnableWindow(IntPtr hwnd, bool enable);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int index);
}
