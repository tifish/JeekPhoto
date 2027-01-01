using Avalonia;
using JeekPhoto.Client;
using JeekPhoto.Services;
using JeekTools;
using JeekTools.Update;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhotoViewer;

internal static class Program
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(Program));

    public static bool IsDebugBuild =>
#if DEBUG
        true;
#else
        false;
#endif

    /// <summary>Debug builds keep their data next to the exe (per worktree); Release in the user's local app data.</summary>
    public static string DataDirectory { get; } = IsDebugBuild
        ? AppContext.BaseDirectory
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JeekPhotoViewer");

    public static string InstanceId { get; } = McpPipeNames.InstanceId(AppContext.BaseDirectory);

    /// <summary>App name for JeekTools.SettingsStorage; Debug instances isolate their local Config folder per worktree.</summary>
    public static string SettingsStorageAppName => IsDebugBuild
        ? $"JeekPhotoViewer.Debug.{InstanceId}"
        : "JeekPhotoViewer";

    /// <summary>A pairing link from the command line (a jeekphoto:// link clicked somewhere).</summary>
    public static string? StartLink { get; private set; }

    /// <summary>Debug builds: a picture of a pairing QR code to pair from (the tray's pair_viewer tool), deleted after use.</summary>
    public static string? StartPicture { get; private set; }

    internal static event Action<string>? MessageReceived;

    [STAThread]
    public static void Main(string[] args)
    {
        if (SelfUpdateApplier.TryHandleApplyUpdate(
                args,
                out var applyExitCode,
                targetExeName: "JeekPhotoViewer.exe"))
        {
            Environment.ExitCode = applyExitCode;
            return;
        }

        Directory.CreateDirectory(DataDirectory);
        LogManager.LogsDirectory = Path.Combine(DataDirectory, "Logs");
        using var instance = new SingleInstance(IsDebugBuild ? $"JeekPhotoViewer.{InstanceId}" : "JeekPhotoViewer");
        if (instance.IsRunning)
        {
            // A second launch brings the running one forward, passing a pairing link on.
            instance.SendMessage(args.Length > 0 ? args[0] : "activate");
            return;
        }

        instance.StartIPCServer(message => MessageReceived?.Invoke(message));
        StartLink = args.FirstOrDefault(a => a.StartsWith("jeekphoto:", StringComparison.OrdinalIgnoreCase));
        if (IsDebugBuild && Array.IndexOf(args, "--pair-picture") is var at and >= 0 && at + 1 < args.Length)
            StartPicture = args[at + 1];

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                Log.ZLogCritical(ex, $"Unhandled exception (terminating={e.IsTerminating})");
            LogManager.Shutdown();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.ZLogError(e.Exception, $"Unobserved task exception");
            e.SetObserved();
        };

        Log.ZLogInformation($"JeekPhotoViewer starting, instance {InstanceId}");
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.ZLogCritical(ex, $"Fatal error running the application");
            throw;
        }
        finally
        {
            LogManager.Shutdown();
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(AppTheme.CreateFontOptions())
            .LogToTrace();
}
