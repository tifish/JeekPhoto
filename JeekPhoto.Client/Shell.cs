using System.Diagnostics;

namespace JeekPhoto.Client;

internal static class Shell
{
    /// <summary>Opens Explorer with the file selected.</summary>
    public static void ShowInExplorer(string? path)
    {
        if (path is null || !File.Exists(path))
            return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", path }, UseShellExecute = false });
        }
        catch (Exception)
        {
        }
    }
}
