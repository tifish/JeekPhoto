using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using JeekPhoto.Client.Imaging;

namespace JeekPhoto.Client;

/// <summary>Abstraction for writing text and images to the system clipboard (replaceable in tests).</summary>
public interface IClipboardService
{
    void SetText(string text);

    void SetImage(ClipboardImageData image);
}

/// <summary>
/// Writes text (CF_UNICODETEXT) and images (PNG + 24-bit CF_DIB) directly to the Windows clipboard
/// using Win32 APIs so Native AOT builds need no WinForms/WPF dependencies and pasting works across
/// WeChat, MS Paint, browsers, Office, and Avalonia.
/// </summary>
public sealed class WindowsClipboard : IClipboardService
{
    private const uint CfDib = 8;
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private const int OpenRetryCount = 15;
    private const int OpenRetryDelayMs = 20;

    private static readonly Lazy<uint> CfPng = new(() =>
    {
        var format = RegisterClipboardFormatW("PNG");
        return format != 0 ? format : throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to register PNG clipboard format.");
    });

    public static WindowsClipboard Instance { get; } = new();

    public void SetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var bytes = Encoding.Unicode.GetBytes(text + "\0");
        WithOpenClipboard(() => WriteFormat(CfUnicodeText, bytes));
    }

    public void SetImage(ClipboardImageData image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var pngFormat = CfPng.Value;
        WithOpenClipboard(() =>
        {
            if (image.PngBytes.Length > 0)
                WriteFormat(pngFormat, image.PngBytes);
            WriteFormat(CfDib, image.DibBytes);
        });
    }

    private static void WithOpenClipboard(Action write)
    {
        var opened = false;
        var lastError = 0;
        for (var i = 0; i < OpenRetryCount; i++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                opened = true;
                break;
            }

            lastError = Marshal.GetLastWin32Error();
            Thread.Sleep(OpenRetryDelayMs);
        }

        if (!opened)
            throw new Win32Exception(lastError, "Failed to open the Windows clipboard.");

        try
        {
            if (!EmptyClipboard())
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to empty the Windows clipboard.");
            write();
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static void WriteFormat(uint format, byte[] data)
    {
        var hGlobal = GlobalAlloc(GmemMoveable, (UIntPtr)data.Length);
        if (hGlobal == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GlobalAlloc failed for clipboard payload.");

        var locked = GlobalLock(hGlobal);
        if (locked == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            GlobalFree(hGlobal);
            throw new Win32Exception(err, "GlobalLock failed for clipboard payload.");
        }

        try
        {
            Marshal.Copy(data, 0, locked, data.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        if (SetClipboardData(format, hGlobal) == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            GlobalFree(hGlobal);
            throw new Win32Exception(err, $"SetClipboardData failed for format {format}.");
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);
}
