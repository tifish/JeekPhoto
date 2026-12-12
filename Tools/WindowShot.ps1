# Captures a window of this worktree's app as it is on screen (unlike the Debug MCP screenshot tool,
# which renders the window again into a bitmap). Brings the window to the front first.
#   Tools\WindowShot.ps1 -Title "浏览照片" -Path shot.png
param(
    [Parameter(Mandatory = $true)][string]$Title,
    [Parameter(Mandatory = $true)][string]$Path
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class WindowShotNative {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();

    public static IntPtr FindWindowByTitle(string titlePart) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, _) => {
            if (!IsWindowVisible(hwnd)) return true;
            var sb = new StringBuilder(512);
            if (GetWindowText(hwnd, sb, sb.Capacity) <= 0) return true;
            if (sb.ToString().IndexOf(titlePart, StringComparison.OrdinalIgnoreCase) >= 0) {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@
try { [void][WindowShotNative]::SetProcessDpiAwarenessContext([IntPtr](-4)) } catch { [void][WindowShotNative]::SetProcessDPIAware() }

$handle = [WindowShotNative]::FindWindowByTitle($Title)
if ($handle -eq [IntPtr]::Zero) { throw "No visible window titled *$Title*" }
[void][WindowShotNative]::ShowWindow($handle, 9)
[void][WindowShotNative]::SetForegroundWindow($handle)
Start-Sleep -Milliseconds 600

$rect = New-Object WindowShotNative+RECT
if (-not [WindowShotNative]::GetWindowRect($handle, [ref]$rect)) { throw "GetWindowRect failed for *$Title*" }
$width = $rect.Right - $rect.Left
$height = $rect.Bottom - $rect.Top
if ($width -le 0 -or $height -le 0) { throw "Window *$Title* has non-positive bounds ($width x $height)." }
$bitmap = New-Object System.Drawing.Bitmap $width, $height
$graphics = $null
try {
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bitmap.Size)
    $bitmap.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
}
finally {
    if ($null -ne $graphics) { $graphics.Dispose() }
    $bitmap.Dispose()
}
Write-Output "Saved $Path ($width x $height)"
