using System.Security.Cryptography;
using System.Text;

namespace JeekPhoto.Services;

/// <summary>
/// Named-pipe naming shared by the app and the JeekPhotoMcp stdio adapter (the adapter links
/// this file), so both sides derive the same name from the same executable directory and
/// parallel Debug worktrees never answer for each other.
/// </summary>
public static class McpPipeNames
{
    public const string DebugBase = "JeekPhoto.Mcp.Debug";

    /// <summary>Stable 12-hex identity of an installation, hashed from its executable directory.</summary>
    public static string InstanceId(string executableDirectory) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.GetFullPath(executableDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant())))[..12].ToLowerInvariant();

    public static string Debug(string instanceId) => $"{DebugBase}.{instanceId}";
}
