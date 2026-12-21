using Avalonia;
using JeekPhoto.Client;
using JeekPhoto.Services;
using JeekTools;
using JeekTools.Update;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto;

internal static class Program
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(Program));
    private static EventWaitHandle? _activationEvent;

    internal static event Action? ActivationRequested;

    [STAThread]
    public static void Main(string[] args)
    {
        if (SelfUpdateApplier.TryHandleApplyUpdate(
                args,
                out var applyExitCode,
                isPayloadFile: AppUpdateService.IsUpdatePayloadFile,
                targetExeName: "JeekPhoto.exe"))
        {
            Environment.ExitCode = applyExitCode;
            return;
        }

        using var mutex = new Mutex(true, DebugInstanceContext.SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            // A second launch opens the management window of the running instance.
            try
            {
                using var existing = EventWaitHandle.OpenExisting(DebugInstanceContext.ActivationEventName);
                existing.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
            }

            return;
        }

        _activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, DebugInstanceContext.ActivationEventName);
        _ = Task.Run(() =>
        {
            while (_activationEvent.WaitOne())
                ActivationRequested?.Invoke();
        });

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

        Log.ZLogInformation($"JeekPhoto starting, instance {DebugInstanceContext.InstanceId}");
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
            Log.ZLogInformation($"JeekPhoto exiting");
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
