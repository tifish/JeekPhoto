using System.Runtime.InteropServices;

namespace JeekPhoto.Core.Library;

/// <summary>Moves files and folders to the Windows Recycle Bin.</summary>
public static class RecycleBin
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    /// <summary>Moves a file or directory to the Windows Recycle Bin (no-op if missing).</summary>
    public static void Send(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);
        if (!File.Exists(normalized) && !Directory.Exists(normalized))
            return;

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Recycle Bin is only supported on Windows.");

        var op = new SHFILEOPSTRUCTW
        {
            wFunc = FO_DELETE,
            pFrom = normalized + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
        };
        var result = SHFileOperationW(ref op);
        if (result != 0 || op.fAnyOperationsAborted)
            throw new IOException($"无法将“{Path.GetFileName(normalized)}”移入回收站（错误码 0x{result:X}）。");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public nint hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public nint hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);
}
