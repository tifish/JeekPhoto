using JeekTools.Sync;

namespace JeekPhoto.Core.Library;

/// <summary>Moves files and folders to the Windows Recycle Bin.</summary>
public static class RecycleBin
{
    /// <summary>Moves a file or directory to the Windows Recycle Bin (no-op if missing).</summary>
    public static void Send(string fullPath) => SyncFileTrash.SendToRecycleBin(fullPath);
}
