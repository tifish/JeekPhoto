namespace JeekPhoto.Services;

/// <summary>Identity of this build: Debug worktree instances get their own pipe, port and mutex.</summary>
public static class DebugInstanceContext
{
    public static bool IsDebugBuild { get; } =
#if DEBUG
        true;
#else
        false;
#endif

    public static string InstanceId { get; } = McpPipeNames.InstanceId(AppContext.BaseDirectory);

    public static string WorkspaceRoot { get; } = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));

    public static string DebugMcpPipeName { get; } = IsDebugBuild
        ? McpPipeNames.Debug(InstanceId)
        : McpPipeNames.PipeBase;

    public static string SingleInstanceMutexName => IsDebugBuild
        ? $"JeekPhoto.App.SingleInstance.{InstanceId}"
        : "JeekPhoto.App.SingleInstance";

    public static string ActivationEventName => IsDebugBuild
        ? $"JeekPhoto.App.Activate.{InstanceId}"
        : "JeekPhoto.App.Activate";

    /// <summary>App name for JeekTools.SettingsStorage; Debug instances isolate their Local/Roaming folders per worktree.</summary>
    public static string SettingsStorageAppName => IsDebugBuild
        ? $"JeekPhoto.Debug.{InstanceId}"
        : "JeekPhoto";

    /// <summary>
    /// Release listens on a fixed port; each Debug worktree derives its own port from the
    /// instance id so parallel instances never collide.
    /// </summary>
    public static int DefaultPort { get; } = IsDebugBuild
        ? 52100 + (int)(Convert.ToUInt32(InstanceId[..6], 16) % 800)
        : 52443;

    public static string DecorateTitle(string title) => IsDebugBuild
        ? $"{title} [Debug {InstanceId}]"
        : title;
}
