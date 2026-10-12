using Microsoft.Win32;

namespace JeekPhotoViewer;

/// <summary>
/// Makes jeekphoto:// links (a pairing link clicked in a chat) open this viewer, for the current
/// user only. Release builds only: a Debug build must not take the links from the installed one.
/// </summary>
internal static class ProtocolRegistration
{
    public static void Register()
    {
        if (Program.IsDebugBuild || Environment.ProcessPath is not { } exe)
            return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\jeekphoto");
            key.SetValue("", "URL:JeekPhoto");
            key.SetValue("URL Protocol", "");
            using var command = key.CreateSubKey(@"shell\open\command");
            var value = $"\"{exe}\" \"%1\"";
            if (command.GetValue("") as string != value)
                command.SetValue("", value);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
        }
    }
}
