using System.Security.Cryptography;
using System.Text;

namespace JeekPhoto.Services;

/// <summary>
/// Named-pipe naming shared by the app and the JeekPhotoMcp stdio adapter (the adapter links
/// this file), so both sides derive the same name. A single unified MCP surface is served in
/// both Debug and Release builds.
/// </summary>
public static class McpPipeNames
{
    public const string PipeBase = "JeekPhoto.Mcp";
    public const string ViewerBase = "JeekPhotoViewer.Mcp";
    public const string DebugBase = PipeBase;

    /// <summary>Stable 12-hex identity of an installation, hashed from its executable directory.</summary>
    public static string InstanceId(string executableDirectory) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.GetFullPath(executableDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant())))[..12].ToLowerInvariant();

    public static string Debug(string? instanceId) =>
        string.IsNullOrWhiteSpace(instanceId) || instanceId.Equals("release", StringComparison.OrdinalIgnoreCase)
            ? PipeBase
            : $"{PipeBase}.{instanceId.Trim()}";

    public static string Viewer(string? instanceId) =>
        string.IsNullOrWhiteSpace(instanceId) || instanceId.Equals("release", StringComparison.OrdinalIgnoreCase)
            ? ViewerBase
            : $"{ViewerBase}.{instanceId.Trim()}";
}
