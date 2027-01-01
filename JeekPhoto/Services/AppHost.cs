using JeekPhoto.Client.Controls;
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
    private readonly SemaphoreSlim _settingsGate = new(1, 1);

    public AppHost(AppPreferencesStore? preferences = null) : this(new AppPaths(AppContext.BaseDirectory), preferences)
    {
        Updater.CleanUp();
        AutoStartInitialization = InitializeAutoStartAsync();
    }

    internal AppHost(AppPaths paths, AppPreferencesStore? preferences)
    {
        Paths = paths;
        Preferences = preferences ?? new AppPreferencesStore(DebugInstanceContext.SettingsStorageAppName, legacyAppPaths: Paths);
        IsFirstRun = !File.Exists(Paths.SettingsFile);
        var settings = ServerSettings.Load(Paths);
        Preferences.ApplyToServerSettings(settings);
        if (IsFirstRun)
            settings.Save(Paths);
        Server = new PhotoServer(Paths, settings, DebugInstanceContext.DefaultPort) { Governor = Governor };
        Preferences.RoamingSettingsReloaded += OnRoamingSettingsReloaded;
        VideoPlayer.ActivePlaybackChanged += Governor.SetLocalPlaybackActive;
        Models = new ModelInstaller(Paths, Server);
        Updater = new AppUpdateService(Paths, settings.DisableUpdateMirror, settings.AutoDownloadUpdates);
        Server.RefreshAppUpdateAsync = EnsureFreshCompanionApkForPhoneAsync;
    }

    private static readonly TimeSpan CompanionRefreshCooldown = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CompanionRefreshWaitLimit = TimeSpan.FromSeconds(3);

    private async Task EnsureFreshCompanionApkForPhoneAsync(CancellationToken ct)
    {
        var sync = Updater.CompanionApk;
        var current = sync.Current();
        var lastChecked = sync.LastCheckedAt;
        var stale = current is null
            || lastChecked is null
            || DateTimeOffset.UtcNow - lastChecked.Value >= CompanionRefreshCooldown;
        if (!stale)
            return;

        var syncTask = Task.Run(async () =>
        {
            try { await Updater.SyncCompanionApkAsync(); }
            catch (Exception ex) { Log.ZLogDebug($"On-demand companion APK sync failed: {ex.Message}"); }
        });

        try
        {
            await syncTask.WaitAsync(CompanionRefreshWaitLimit, ct);
        }
        catch (TimeoutException)
        {
            // Keep downloading in the background while returning the cached release promptly.
        }
    }

    public ActivityGovernor Governor { get; } = new();

    public AppPaths Paths { get; }

    public AppPreferencesStore Preferences { get; }

    public PhotoServer Server { get; }

    public ModelInstaller Models { get; }
    public AppUpdateService Updater { get; }
    public Firewall Firewall { get; } = new();

    public void EnsureFirewall() => Firewall.Start(Server.Port);

    // Clone inside the gate so a concurrent preference reload or toggle cannot restore an old root.
    public async Task UpdateSettingsAsync(Action<ServerSettings> edit, bool syncPreferences = true)
    {
        await _settingsGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(async () =>
            {
                var previousPort = Server.Port;
                var wasRunning = Server.IsRunning;
                var settings = Server.Settings.Clone();
                edit(settings);
                if (syncPreferences)
                    Preferences.SyncFromServerSettings(settings);
                await Server.ApplySettingsAsync(settings);
                Updater.Configure(Server.Settings.DisableUpdateMirror, Server.Settings.AutoDownloadUpdates);
                if (Server.Settings.ServerEnabled && Server.IsRunning && (!wasRunning || previousPort != Server.Port))
                    EnsureFirewall();
            }).ConfigureAwait(false);
        }
        finally
        {
            _settingsGate.Release();
        }
    }

    private async void OnRoamingSettingsReloaded(RoamingSettings roaming)
    {
        try
        {
            await UpdateSettingsAsync(Preferences.ApplyToServerSettings, syncPreferences: false);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to apply reloaded roaming settings");
        }
    }

    public Task SetServerEnabledAsync(bool enabled) => UpdateSettingsAsync(s => s.ServerEnabled = enabled);

    public Task<string?> AutoStartInitialization { get; } = Task.FromResult<string?>(null);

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
            Preferences.RoamingSettingsReloaded -= OnRoamingSettingsReloaded;
            Preferences.Dispose();
            VideoPlayer.ActivePlaybackChanged -= Governor.SetLocalPlaybackActive;
            Governor.Dispose();
        }
    }
}
