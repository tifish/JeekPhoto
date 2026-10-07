using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Services;

/// <summary>
/// Copies the adapter built next to the app to the fixed per-user path agents launch, so a
/// running MCP session never locks bin\ and rebuilds keep working.
/// </summary>
public static class McpAdapterInstaller
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(McpAdapterInstaller));

    public static string AdapterPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JeekPhoto", "Mcp", "JeekPhotoMcp.exe");

    public static void Install()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "JeekPhotoMcp.exe");
        if (!File.Exists(source))
            return;

        try
        {
            if (File.Exists(AdapterPath) && Hash.GetFileSHA256(source) == Hash.GetFileSHA256(AdapterPath))
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(AdapterPath)!);
            File.Copy(source, AdapterPath, overwrite: true);
            Log.ZLogInformation($"Installed MCP adapter to {AdapterPath}");
        }
        catch (Exception ex)
        {
            // A running adapter locks the file; the old copy is a protocol-agnostic forwarder.
            Log.ZLogWarning($"Could not update MCP adapter: {ex.Message}");
        }
    }
}
