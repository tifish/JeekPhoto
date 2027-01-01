using JeekPhoto.Core;
using JeekTools;
using AppPaths = JeekPhoto.Core.AppPaths;

namespace JeekPhoto.Tests;

public sealed class PreferencesStorageTests : IDisposable
{
    private readonly string _root;
    private readonly string _localConfig;
    private readonly string _userRoamingConfig;
    private readonly string _programDir;

    public PreferencesStorageTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"JeekPhotoPrefsTest_{Guid.NewGuid():N}");
        _localConfig = Path.Combine(_root, "Local", "Config");
        _userRoamingConfig = Path.Combine(_root, "Roaming", "Config");
        _programDir = Path.Combine(_root, "Program");
        Directory.CreateDirectory(_programDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void LegacyServerSettings_MigratesToRoamingPreferencesOnFirstRun()
    {
        var legacyAppDir = Path.Combine(_root, "LegacyApp");
        var legacyPaths = new AppPaths(legacyAppDir);
        new ServerSettings
        {
            Language = "en",
            Theme = "light",
            UpdateCheckIntervalHours = 24,
            AutoDownloadUpdates = false,
            DisableUpdateMirror = true,
        }.Save(legacyPaths);

        using var store = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir, legacyPaths);
        var roaming = store.Roaming;
        Assert.Equal("en", roaming.Language);
        Assert.Equal("light", roaming.Theme);
        Assert.Equal(24, roaming.UpdateCheckIntervalHours);
        Assert.False(roaming.AutoDownloadUpdates);
        Assert.True(roaming.DisableUpdateMirror);
        Assert.True(File.Exists(Path.Combine(_userRoamingConfig, "settings.json")));
    }

    [Fact]
    public void PortableConfigFolder_ForcesPortableModeOverSavedSetting()
    {
        var portableConfig = Path.Combine(_programDir, "Config");
        Directory.CreateDirectory(portableConfig);
        File.WriteAllText(Path.Combine(portableConfig, "settings.json"), """{"Language":"zh","Theme":"dark"}""");

        using var store = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        var snap = store.GetSnapshot();
        Assert.True(snap.IsPortableForced);
        Assert.Equal(StorageLocation.ProgramDirectory, snap.EffectiveLocation);
        Assert.Equal(portableConfig, snap.ActiveRoamingConfigDir);
        Assert.Equal("zh", store.Roaming.Language);
        Assert.Equal("dark", store.Roaming.Theme);
        Assert.True(store.Roaming.AutoDownloadUpdates);
    }

    [Fact]
    public async Task SwitchStorageLocation_MovesFilesAndPersistsMachineSetting()
    {
        using var store = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        store.UpdateRoaming(r =>
        {
            r.Language = "en";
            r.Theme = "light";
        });

        var customBase = Path.Combine(_root, "CustomBase");
        var result = await store.SwitchStorageLocationAsync(
            StorageLocation.CustomDirectory,
            customBase,
            moveExistingFiles: true);

        Assert.True(result.Success);
        Assert.False(result.Cancelled);
        var customConfig = Path.Combine(customBase, "Config");
        Assert.True(File.Exists(Path.Combine(customConfig, "settings.json")));
        Assert.False(Directory.Exists(_userRoamingConfig));

        // Restarting reads MachineSettings from LocalConfigDir and resolves the custom Config dir.
        using var reopened = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        var snap = reopened.GetSnapshot();
        Assert.Equal(StorageLocation.CustomDirectory, snap.EffectiveLocation);
        Assert.Equal(customConfig, snap.ActiveRoamingConfigDir);
        Assert.Equal("en", reopened.Roaming.Language);
        Assert.Equal("light", reopened.Roaming.Theme);
    }

    [Fact]
    public async Task SwitchWithoutMoving_LoadsExistingTargetPreferences()
    {
        using var store = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        store.UpdateRoaming(r =>
        {
            r.Language = "zh";
            r.Theme = "dark";
        });

        var customBase = Path.Combine(_root, "ExistingCustom");
        var customConfig = Path.Combine(customBase, "Config");
        Directory.CreateDirectory(customConfig);
        File.WriteAllText(
            Path.Combine(customConfig, "settings.json"),
            """{"Language":"en","Theme":"light","UpdateCheckIntervalHours":168,"DisableUpdateMirror":true}""");

        RoamingSettings? reloaded = null;
        store.RoamingSettingsReloaded += r => reloaded = r;

        var result = await store.SwitchStorageLocationAsync(
            StorageLocation.CustomDirectory,
            customBase,
            moveExistingFiles: false);

        Assert.True(result.Success);
        Assert.True(result.ReloadedFromTarget);
        Assert.NotNull(reloaded);
        Assert.Equal("en", store.Roaming.Language);
        Assert.Equal("light", store.Roaming.Theme);
        Assert.Equal(168, store.Roaming.UpdateCheckIntervalHours);
        Assert.True(store.Roaming.DisableUpdateMirror);
        // Original user roaming directory remains untouched when not moving.
        Assert.True(File.Exists(Path.Combine(_userRoamingConfig, "settings.json")));
    }

    [Fact]
    public async Task LeavingPortableMode_RequiresMovingOrDeletingProgramConfig()
    {
        var portableConfig = Path.Combine(_programDir, "Config");
        Directory.CreateDirectory(portableConfig);
        File.WriteAllText(Path.Combine(portableConfig, "settings.json"), """{"Language":"en","Theme":"dark"}""");

        using var store = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        Assert.True(store.IsPortableForced);

        var blocked = await store.SwitchStorageLocationAsync(
            StorageLocation.UserDirectory,
            null,
            moveExistingFiles: false,
            deletePortableWhenNotMoving: false);
        Assert.False(blocked.Success);
        Assert.Equal("portable_cleanup_required", blocked.Error);
        Assert.True(Directory.Exists(portableConfig));

        var switched = await store.SwitchStorageLocationAsync(
            StorageLocation.UserDirectory,
            null,
            moveExistingFiles: false,
            deletePortableWhenNotMoving: true);
        Assert.True(switched.Success);
        Assert.False(Directory.Exists(portableConfig));
        Assert.False(store.IsPortableForced);
        Assert.Equal(StorageLocation.UserDirectory, store.GetSnapshot().EffectiveLocation);
    }

    [Fact]
    public async Task MoveConflict_RespectsCancelAndKeepDestination()
    {
        using var store = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        store.UpdateRoaming(r => r.Theme = "dark");

        var customBase = Path.Combine(_root, "ConflictBase");
        var customConfig = Path.Combine(customBase, "Config");
        Directory.CreateDirectory(customConfig);
        File.WriteAllText(Path.Combine(customConfig, "settings.json"), """{"Language":"en","Theme":"light"}""");

        var cancelled = await store.SwitchStorageLocationAsync(
            StorageLocation.CustomDirectory,
            customBase,
            moveExistingFiles: true,
            resolveConflict: (_, _) => Task.FromResult(ConfigFileConflictChoice.Cancel));
        Assert.False(cancelled.Success);
        Assert.True(cancelled.Cancelled);
        Assert.True(File.Exists(Path.Combine(_userRoamingConfig, "settings.json")));

        var keptDest = await store.SwitchStorageLocationAsync(
            StorageLocation.CustomDirectory,
            customBase,
            moveExistingFiles: true,
            resolveConflict: (_, _) => Task.FromResult(ConfigFileConflictChoice.KeepDestination));
        Assert.True(keptDest.Success);
        Assert.Equal("light", store.Roaming.Theme);
        Assert.Equal("en", store.Roaming.Language);
    }

    [Fact]
    public void CustomBaseDirectoryValidation_RejectsInvalidAndConfigLeaf()
    {
        Assert.False(AppPreferencesStore.TryValidateCustomBaseDirectory("", out _, out var errEmpty));
        Assert.Equal("empty", errEmpty);

        Assert.False(AppPreferencesStore.TryValidateCustomBaseDirectory("relative/path", out _, out var errRel));
        Assert.Equal("not_absolute", errRel);

        Assert.False(AppPreferencesStore.TryValidateCustomBaseDirectory(Path.Combine(_root, "Config"), out _, out var errCfg));
        Assert.Equal("ends_with_config", errCfg);

        Assert.True(AppPreferencesStore.TryValidateCustomBaseDirectory(Path.Combine(_root, "MySync"), out var normalized, out var errOk));
        Assert.Null(errOk);
        Assert.EndsWith("MySync", normalized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExternalConfigChange_DebouncesAndReloadsOnlyWhenSettingsFileChanged()
    {
        using var store = new AppPreferencesStore(
            _localConfig,
            _userRoamingConfig,
            _programDir,
            watchDebounce: TimeSpan.FromMilliseconds(150));

        store.UpdateRoaming(r =>
        {
            r.Language = "zh";
            r.Theme = "dark";
        });

        var tcs = new TaskCompletionSource<RoamingSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.RoamingSettingsReloaded += r => tcs.TrySetResult(r);

        // Unrelated file change should not trigger a settings reload.
        File.WriteAllText(Path.Combine(_userRoamingConfig, "unrelated.txt"), "hello");
        await Task.Delay(300);
        Assert.False(tcs.Task.IsCompleted);

        // External edit to settings.json should trigger reload after debounce.
        File.WriteAllText(
            Path.Combine(_userRoamingConfig, "settings.json"),
            """{"Language":"en","Theme":"light","UpdateCheckIntervalHours":24,"DisableUpdateMirror":true}""");

        var reloaded = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("en", reloaded.Language);
        Assert.Equal("light", reloaded.Theme);
        Assert.Equal(24, reloaded.UpdateCheckIntervalHours);
        Assert.True(reloaded.DisableUpdateMirror);
    }

    [Fact]
    public void ThreeWayMerge_PreservesConcurrentChangesToOtherProperties()
    {
        using var storeA = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        storeA.UpdateRoaming(r =>
        {
            r.Language = "zh";
            r.Theme = "dark";
        });

        using var storeB = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);

        // Instance A changes Language; Instance B concurrently changes Theme.
        storeA.UpdateRoaming(r => r.Language = "en");
        storeB.UpdateRoaming(r => r.Theme = "light");

        using var verify = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        Assert.Equal("en", verify.Roaming.Language);
        Assert.Equal("light", verify.Roaming.Theme);
    }

    [Fact]
    public void UpdateMachine_PersistsWindowMaximizedState_WithoutTouchingRoamingSettings()
    {
        using var store = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        store.UpdateMachine(m =>
        {
            m.MainWindowMaximized = true;
            m.BrowserWindowMaximized = true;
        });

        Assert.True(File.Exists(store.MachineSettingsPath));
        Assert.False(File.Exists(store.ActiveRoamingSettingsPath));

        var machineJson = File.ReadAllText(store.MachineSettingsPath);
        Assert.Contains("\"MainWindowMaximized\": true", machineJson, StringComparison.Ordinal);
        Assert.Contains("\"BrowserWindowMaximized\": true", machineJson, StringComparison.Ordinal);

        using var restarted = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        Assert.True(restarted.Machine.MainWindowMaximized);
        Assert.True(restarted.Machine.BrowserWindowMaximized);

        restarted.UpdateMachine(m => m.BrowserWindowMaximized = false);
        using var verify = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        Assert.True(verify.Machine.MainWindowMaximized);
        Assert.False(verify.Machine.BrowserWindowMaximized);
    }

    [Fact]
    public async Task WindowMaximizedState_SurvivesStorageLocationSwitch_AndIsNotCopiedToRoaming()
    {
        using var store = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        store.UpdateRoaming(r => r.Theme = "dark");
        store.UpdateMachine(m =>
        {
            m.MainWindowMaximized = true;
            m.BrowserWindowMaximized = true;
        });

        var customBase = Path.Combine(_root, "CustomWinState");
        var result = await store.SwitchStorageLocationAsync(
            StorageLocation.CustomDirectory,
            customBase,
            moveExistingFiles: true);

        Assert.True(result.Success);
        var roamingJson = File.ReadAllText(Path.Combine(customBase, "Config", "settings.json"));
        Assert.DoesNotContain("WindowMaximized", roamingJson, StringComparison.Ordinal);

        using var reopened = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        Assert.True(reopened.Machine.MainWindowMaximized);
        Assert.True(reopened.Machine.BrowserWindowMaximized);
        Assert.Equal("dark", reopened.Roaming.Theme);
    }

    [Fact]
    public void UpdateMachine_ThreeWayMerge_PreservesConcurrentChanges()
    {
        using var storeA = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        storeA.UpdateMachine(m => m.MainWindowMaximized = false);

        using var storeB = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        storeA.UpdateMachine(m => m.MainWindowMaximized = true);
        storeB.UpdateMachine(m => m.BrowserWindowMaximized = true);

        using var verify = new AppPreferencesStore(_localConfig, _userRoamingConfig, _programDir);
        Assert.True(verify.Machine.MainWindowMaximized);
        Assert.True(verify.Machine.BrowserWindowMaximized);
    }

    [Fact]
    public void LocalWindowPreferencesStore_PersistsBrowserWindowMaximized_AndHandlesCorruptFile()
    {
        var path = Path.Combine(_localConfig, "viewer-settings.json");
        var store = new JeekPhoto.Client.LocalWindowPreferencesStore(path);
        Assert.False(store.BrowserWindowMaximized);

        store.SetBrowserWindowMaximized(true);
        Assert.True(File.Exists(path));

        var reopened = new JeekPhoto.Client.LocalWindowPreferencesStore(path);
        Assert.True(reopened.BrowserWindowMaximized);

        reopened.SetBrowserWindowMaximized(false);
        var verify = new JeekPhoto.Client.LocalWindowPreferencesStore(path);
        Assert.False(verify.BrowserWindowMaximized);

        File.WriteAllText(path, "{not valid json");
        var afterCorrupt = new JeekPhoto.Client.LocalWindowPreferencesStore(path);
        Assert.False(afterCorrupt.BrowserWindowMaximized);
    }
}
