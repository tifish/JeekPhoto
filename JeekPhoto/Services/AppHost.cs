using JeekPhoto.Core;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;
using AppPaths = JeekPhoto.Core.AppPaths;

namespace JeekPhoto.Services;

/// <summary>Owns the server for the lifetime of the tray app.</summary>
public sealed class AppHost
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(AppHost));

    public AppHost()
    {
        Paths = new AppPaths(AppContext.BaseDirectory);
        IsFirstRun = !File.Exists(Paths.SettingsFile);
        var settings = ServerSettings.Load(Paths);
        if (IsFirstRun)
            settings.Save(Paths);
        Server = new PhotoServer(Paths, settings, DebugInstanceContext.DefaultPort) { Governor = Governor };
        Models = new ModelInstaller(Paths, Server);
        Updater = new AppUpdateService(Paths);
        Updater.CleanUp();
        AutoStartInitialization = InitializeAutoStartAsync();
    }

    public ActivityGovernor Governor { get; } = new();

    public AppPaths Paths { get; }

    public PhotoServer Server { get; }

    public ModelInstaller Models { get; }
    public AppUpdateService Updater { get; }
    public Firewall Firewall { get; } = new();

    public void EnsureFirewall() => Firewall.Start(Server.Port);

    public async Task ApplySettingsAsync(ServerSettings settings)
    {
        var previousPort = Server.Port;
        var wasRunning = Server.IsRunning;
        await Server.ApplySettingsAsync(settings);
        if (Server.Settings.ServerEnabled && Server.IsRunning && (!wasRunning || previousPort != Server.Port))
            EnsureFirewall();
    }

    public async Task SetServerEnabledAsync(bool enabled)
    {
        var settings = Server.Settings.Clone();
        settings.ServerEnabled = enabled;
        await ApplySettingsAsync(settings);
    }

    public Task<string?> AutoStartInitialization { get; }

    private async Task<string?> InitializeAutoStartAsync()
    {
        var error = await Task.Run(() => AutoStart.EnsureDefault(Paths.DataDirectory));
        if (error is not null)
            Log.ZLogWarning($"Could not enable automatic startup: {error}");
        return error;
    }

    public async Task<string?> SetAutoStartAsync(bool enabled)
    {
        await AutoStartInitialization;
        return await Task.Run(() => AutoStart.SetEnabled(enabled, Paths.DataDirectory));
    }

    /// <summary>No settings file existed before this run.</summary>
    public bool IsFirstRun { get; }

    public async Task StartAsync()
    {
        try
        {
            await Server.StartAsync();
            if (Server.Settings.ServerEnabled && Server.IsRunning) EnsureFirewall();
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Server failed to start");
        }
    }

    public async Task StopAsync()
    {
        Models.Cancel();
        try
        {
            await Server.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Server failed to stop cleanly");
        }
        finally
        {
            Governor.Dispose();
        }
    }
}
