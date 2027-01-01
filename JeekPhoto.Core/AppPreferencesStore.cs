using System.Security.Cryptography;
using System.Text;
using JeekTools;

namespace JeekPhoto.Core;

/// <summary>
/// Machine-local settings stored under <c>%LocalAppData%\&lt;App&gt;\Config\settings.json</c>.
/// Never moved when switching roaming storage mode.
/// </summary>
public sealed class MachineSettings
{
    public StorageLocation StorageLocation { get; set; } = StorageLocation.UserDirectory;

    /// <summary>Base directory chosen by the user for CustomDirectory mode (without the trailing Config folder).</summary>
    public string CustomConfigDirectory { get; set; } = "";

    /// <summary>Whether the management main window was last maximized.</summary>
    public bool MainWindowMaximized { get; set; }

    /// <summary>Whether the photo browser window was last maximized.</summary>
    public bool BrowserWindowMaximized { get; set; }
}

/// <summary>
/// Roaming user preferences stored under the active Config directory (<c>settings.json</c>).
/// Shared across machines when synced via user profile, portable folder, or custom folder.
/// </summary>
public sealed class RoamingSettings
{
    /// <summary>UI language preference: "" (follow system), "en", or "zh".</summary>
    public string Language { get; set; } = "";

    /// <summary>UI theme preference: "" (follow system), "light", or "dark".</summary>
    public string Theme { get; set; } = "";

    /// <summary>Automatic update check interval in hours (6, 24, 168, or 0).</summary>
    public int UpdateCheckIntervalHours { get; set; } = ServerSettings.DefaultUpdateCheckIntervalHours;

    /// <summary>When true, automatically download updates in the background and install when idle.</summary>
    public bool AutoDownloadUpdates { get; set; } = true;

    /// <summary>When true, disable Tencent CNB mirror and use GitHub only.</summary>
    public bool DisableUpdateMirror { get; set; }
}

public sealed record StorageSwitchResult(
    bool Success,
    bool Cancelled = false,
    bool ReloadedFromTarget = false,
    string? Error = null);

public sealed record StorageSnapshot(
    StorageLocation SavedLocation,
    StorageLocation EffectiveLocation,
    bool IsPortableForced,
    string CustomConfigDirectory,
    string ActiveRoamingConfigDir,
    string LocalConfigDir,
    string ProgramConfigDir,
    string UserRoamingConfigDir);

/// <summary>
/// Manages machine-local and roaming preferences following the JeekTools storage convention:
/// - Machine settings live in <c>%LocalAppData%\&lt;App&gt;\Config\settings.json</c>.
/// - Roaming settings live in UserDirectory / ProgramDirectory (portable) / CustomDirectory <c>Config\settings.json</c>.
/// - Presence of <c>&lt;ProgramDir&gt;\Config</c> forces portable mode on startup.
/// - Watches the active roaming Config directory with 10-second debounce for external edits.
/// - Uses cross-process mutex + three-way merge + atomic replacement on every write.
/// </summary>
public sealed class AppPreferencesStore : IDisposable
{
    private const string ConfigFolderName = "Config";
    private const string SettingsFileName = "settings.json";

    private readonly Lock _gate = new();
    private readonly SettingsStorage? _storage;
    private readonly string _localConfigDir;
    private readonly string _userRoamingConfigDir;
    private readonly string _programDir;
    private readonly string _programConfigDir;
    private readonly ConfigDirectoryWatcher _watcher;

    private MachineSettings _machine = new();
    private MachineSettings _machineBaseline = new();
    private RoamingSettings _roaming = new();
    private RoamingSettings _roamingBaseline = new();
    private string? _lastWrittenRoamingHash;
    private bool _disposed;

    public AppPreferencesStore(
        string appName,
        AppPaths? legacyAppPaths = null,
        TimeSpan? watchDebounce = null)
    {
        _storage = new SettingsStorage(appName);
        _localConfigDir = _storage.LocalConfigDir;
        _userRoamingConfigDir = _storage.RoamingConfigDir;
        _programDir = _storage.ProgramDir;
        _programConfigDir = _storage.ProgramConfigDir;
        _watcher = new ConfigDirectoryWatcher(OnConfigDirectoryChanged, watchDebounce);
        Initialize(legacyAppPaths);
    }

    internal AppPreferencesStore(
        string localConfigDir,
        string userRoamingConfigDir,
        string programDir,
        AppPaths? legacyAppPaths = null,
        TimeSpan? watchDebounce = null)
    {
        _localConfigDir = NormalizePath(localConfigDir);
        _userRoamingConfigDir = NormalizePath(userRoamingConfigDir);
        _programDir = NormalizePath(programDir);
        _programConfigDir = Path.Combine(_programDir, ConfigFolderName);
        _watcher = new ConfigDirectoryWatcher(OnConfigDirectoryChanged, watchDebounce);
        Initialize(legacyAppPaths);
    }

    /// <summary>Raised when roaming settings are reloaded after an external file edit or storage switch.</summary>
    public event Action<RoamingSettings>? RoamingSettingsReloaded;

    /// <summary>Raised whenever storage location or paths change.</summary>
    public event Action<StorageSnapshot>? StorageChanged;

    public string LocalConfigDir => _localConfigDir;
    public string UserRoamingConfigDir => _userRoamingConfigDir;
    public string ProgramDir => _programDir;
    public string ProgramConfigDir => _programConfigDir;
    public string MachineSettingsPath => Path.Combine(_localConfigDir, SettingsFileName);

    public bool IsPortableForced
    {
        get
        {
            try { return Directory.Exists(_programConfigDir); }
            catch { return false; }
        }
    }

    public MachineSettings Machine
    {
        get
        {
            lock (_gate)
                return CloneMachine(_machine);
        }
    }

    public RoamingSettings Roaming
    {
        get
        {
            lock (_gate)
                return CloneRoaming(_roaming);
        }
    }

    public StorageSnapshot GetSnapshot()
    {
        lock (_gate)
            return BuildSnapshotLocked();
    }

    public StorageLocation ResolveEffectiveLocation(StorageLocation savedLocation, string? customBaseDir)
    {
        if (IsPortableForced)
            return StorageLocation.ProgramDirectory;

        var normalized = Enum.IsDefined(savedLocation) ? savedLocation : StorageLocation.UserDirectory;
        if (normalized == StorageLocation.ProgramDirectory)
            return StorageLocation.UserDirectory;
        if (normalized == StorageLocation.CustomDirectory && string.IsNullOrWhiteSpace(customBaseDir))
            return StorageLocation.UserDirectory;
        return normalized;
    }

    public string ResolveConfigRoot(StorageLocation location, string? customBaseDir = null)
    {
        if (_storage is not null)
            return _storage.ResolveConfigRoot(location, customBaseDir);

        return location switch
        {
            StorageLocation.ProgramDirectory => _programConfigDir,
            StorageLocation.CustomDirectory when !string.IsNullOrWhiteSpace(customBaseDir) =>
                Path.Combine(NormalizePath(customBaseDir), ConfigFolderName),
            _ => _userRoamingConfigDir,
        };
    }

    public string ActiveRoamingConfigDir
    {
        get
        {
            lock (_gate)
                return ResolveActiveRoamingConfigDirLocked();
        }
    }

    public string ActiveRoamingSettingsPath => Path.Combine(ActiveRoamingConfigDir, SettingsFileName);

    public void ApplyToServerSettings(ServerSettings target)
    {
        var roaming = Roaming;
        target.Language = roaming.Language;
        target.Theme = roaming.Theme;
        target.UpdateCheckIntervalHours = roaming.UpdateCheckIntervalHours;
        target.AutoDownloadUpdates = roaming.AutoDownloadUpdates;
        target.DisableUpdateMirror = roaming.DisableUpdateMirror;
    }

    public void SyncFromServerSettings(ServerSettings source)
    {
        UpdateRoaming(r =>
        {
            r.Language = source.Language;
            r.Theme = source.Theme;
            r.UpdateCheckIntervalHours = source.UpdateCheckIntervalHours;
            r.AutoDownloadUpdates = source.AutoDownloadUpdates;
            r.DisableUpdateMirror = source.DisableUpdateMirror;
        });
    }

    public MachineSettings UpdateMachine(Action<MachineSettings> mutate)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var candidate = CloneMachine(_machine);
            mutate(candidate);
            NormalizeMachine(candidate);

            if (MachineEquals(candidate, _machine) && File.Exists(MachineSettingsPath))
                return CloneMachine(_machine);

            Directory.CreateDirectory(_localConfigDir);
            if (JsonSettingsFile.TryMergeAndWrite(
                MachineSettingsPath,
                _machineBaseline,
                candidate,
                NormalizeMachine,
                forceAllLocal: false,
                CoreJsonContext.Default.MachineSettings,
                out var merged))
            {
                _machine = merged;
                _machineBaseline = CloneMachine(merged);
            }
            else
            {
                _machine = candidate;
            }

            return CloneMachine(_machine);
        }
    }

    public RoamingSettings UpdateRoaming(Action<RoamingSettings> mutate)
    {
        RoamingSettings result;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var candidate = CloneRoaming(_roaming);
            mutate(candidate);
            NormalizeRoaming(candidate);

            if (RoamingEquals(candidate, _roaming) && File.Exists(Path.Combine(ResolveActiveRoamingConfigDirLocked(), SettingsFileName)))
                return CloneRoaming(_roaming);

            var configDir = ResolveActiveRoamingConfigDirLocked();
            var settingsPath = Path.Combine(configDir, SettingsFileName);
            Directory.CreateDirectory(configDir);

            if (JsonSettingsFile.TryMergeAndWrite(
                settingsPath,
                _roamingBaseline,
                candidate,
                NormalizeRoaming,
                forceAllLocal: false,
                CoreJsonContext.Default.RoamingSettings,
                out var merged))
            {
                _roaming = merged;
                _roamingBaseline = CloneRoaming(merged);
                _lastWrittenRoamingHash = ComputeFileHash(settingsPath);
            }
            else
            {
                _roaming = candidate;
            }

            EnsureWatcherLocked(configDir);
            result = CloneRoaming(_roaming);
        }

        return result;
    }

    /// <summary>Validates a custom base directory (must be an absolute path and must not end with "Config").</summary>
    public static bool TryValidateCustomBaseDirectory(string? rawPath, out string normalized, out string? errorCode)
    {
        normalized = "";
        errorCode = null;
        var trimmed = (rawPath ?? "").Trim();
        if (trimmed.Length == 0)
        {
            errorCode = "empty";
            return false;
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            errorCode = "not_absolute";
            return false;
        }

        try
        {
            var full = NormalizePath(trimmed);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                errorCode = "drive_missing";
                return false;
            }

            var leaf = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.Equals(leaf, ConfigFolderName, StringComparison.OrdinalIgnoreCase))
            {
                errorCode = "ends_with_config";
                return false;
            }

            normalized = full;
            return true;
        }
        catch
        {
            errorCode = "invalid";
            return false;
        }
    }

    /// <summary>
    /// Switches the roaming settings storage location, optionally migrating or cleaning up
    /// existing files per the storage specification.
    /// </summary>
    public async Task<StorageSwitchResult> SwitchStorageLocationAsync(
        StorageLocation targetLocation,
        string? customBaseDirectory,
        bool moveExistingFiles,
        bool deletePortableWhenNotMoving = false,
        Func<string, string, Task<ConfigFileConflictChoice>>? resolveConflict = null)
    {
        string normalizedCustom = "";
        if (targetLocation == StorageLocation.CustomDirectory)
        {
            if (!TryValidateCustomBaseDirectory(customBaseDirectory, out normalizedCustom, out var errorCode))
                return new StorageSwitchResult(false, Error: $"invalid_custom_dir:{errorCode}");
        }

        string sourceConfigDir;
        string destConfigDir;
        bool leavingPortable;
        RoamingSettings currentRoaming;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            sourceConfigDir = ResolveActiveRoamingConfigDirLocked();
            destConfigDir = ResolveConfigRoot(targetLocation, normalizedCustom);
            leavingPortable = IsPortableForced && targetLocation != StorageLocation.ProgramDirectory;
            currentRoaming = CloneRoaming(_roaming);

            if (string.Equals(NormalizePath(sourceConfigDir), NormalizePath(destConfigDir), StringComparison.OrdinalIgnoreCase)
                && _machine.StorageLocation == targetLocation
                && (!string.Equals(targetLocation.ToString(), nameof(StorageLocation.CustomDirectory), StringComparison.Ordinal)
                    || string.Equals(_machine.CustomConfigDirectory, normalizedCustom, StringComparison.OrdinalIgnoreCase)))
            {
                return new StorageSwitchResult(true);
            }

            _watcher.Stop();
        }

        if (leavingPortable && !moveExistingFiles && !deletePortableWhenNotMoving)
        {
            RestartWatcher();
            return new StorageSwitchResult(false, Error: "portable_cleanup_required");
        }

        var reloadedFromTarget = false;
        RoamingSettings? reloadedSettings = null;
        StorageSnapshot snapshot;

        try
        {
            if (moveExistingFiles)
            {
                if (Directory.Exists(sourceConfigDir))
                {
                    var conflictHandler = resolveConflict
                        ?? ((_, _) => Task.FromResult(ConfigFileConflictChoice.UseSource));
                    var moved = await SettingsStorage.TryMoveConfigRootAsync(sourceConfigDir, destConfigDir, conflictHandler);
                    if (!moved)
                    {
                        RestartWatcher();
                        return new StorageSwitchResult(false, Cancelled: true);
                    }
                }
                else
                {
                    Directory.CreateDirectory(destConfigDir);
                }

                // Ensure settings.json exists at destination after moving.
                var destSettingsFile = Path.Combine(destConfigDir, SettingsFileName);
                if (!File.Exists(destSettingsFile))
                {
                    JsonSettingsFile.TryMergeAndWrite<RoamingSettings>(
                        destSettingsFile,
                        currentRoaming,
                        currentRoaming,
                        NormalizeRoaming,
                        forceAllLocal: true,
                        CoreJsonContext.Default.RoamingSettings,
                        out _);
                }
                else if (JsonSettingsFile.TryLoad(destSettingsFile, CoreJsonContext.Default.RoamingSettings, out var afterMove))
                {
                    NormalizeRoaming(afterMove);
                    if (!RoamingEquals(afterMove, currentRoaming))
                    {
                        reloadedFromTarget = true;
                        reloadedSettings = afterMove;
                    }
                }
            }
            else
            {
                if (leavingPortable && deletePortableWhenNotMoving)
                {
                    if (!TryDeleteProgramConfigDir(out var deleteError))
                    {
                        RestartWatcher();
                        return new StorageSwitchResult(false, Error: deleteError ?? "delete_portable_failed");
                    }
                }

                Directory.CreateDirectory(destConfigDir);
                var destSettingsFile = Path.Combine(destConfigDir, SettingsFileName);
                if (File.Exists(destSettingsFile)
                    && JsonSettingsFile.TryLoad(destSettingsFile, CoreJsonContext.Default.RoamingSettings, out var existing))
                {
                    NormalizeRoaming(existing);
                    reloadedFromTarget = true;
                    reloadedSettings = existing;
                }
                else
                {
                    JsonSettingsFile.TryMergeAndWrite<RoamingSettings>(
                        destSettingsFile,
                        currentRoaming,
                        currentRoaming,
                        NormalizeRoaming,
                        forceAllLocal: true,
                        CoreJsonContext.Default.RoamingSettings,
                        out _);
                }
            }

            lock (_gate)
            {
                var nextMachine = CloneMachine(_machine);
                nextMachine.StorageLocation = targetLocation;
                if (targetLocation == StorageLocation.CustomDirectory)
                    nextMachine.CustomConfigDirectory = normalizedCustom;
                NormalizeMachine(nextMachine);

                Directory.CreateDirectory(_localConfigDir);
                if (JsonSettingsFile.TryMergeAndWrite(
                    MachineSettingsPath,
                    _machineBaseline,
                    nextMachine,
                    NormalizeMachine,
                    forceAllLocal: false,
                    CoreJsonContext.Default.MachineSettings,
                    out var mergedMachine))
                {
                    _machine = mergedMachine;
                    _machineBaseline = CloneMachine(mergedMachine);
                }
                else
                {
                    _machine = nextMachine;
                }

                if (reloadedSettings is not null)
                {
                    _roaming = CloneRoaming(reloadedSettings);
                    _roamingBaseline = CloneRoaming(reloadedSettings);
                }
                else
                {
                    var destSettingsFile = Path.Combine(destConfigDir, SettingsFileName);
                    if (JsonSettingsFile.TryLoad(destSettingsFile, CoreJsonContext.Default.RoamingSettings, out var fresh))
                    {
                        NormalizeRoaming(fresh);
                        _roaming = fresh;
                        _roamingBaseline = CloneRoaming(fresh);
                    }
                }

                var activeDir = ResolveActiveRoamingConfigDirLocked();
                _lastWrittenRoamingHash = ComputeFileHash(Path.Combine(activeDir, SettingsFileName));
                EnsureWatcherLocked(activeDir);
                snapshot = BuildSnapshotLocked();
            }
        }
        catch (Exception ex)
        {
            RestartWatcher();
            return new StorageSwitchResult(false, Error: ex.Message);
        }

        StorageChanged?.Invoke(snapshot);
        if (reloadedFromTarget && reloadedSettings is not null)
            RoamingSettingsReloaded?.Invoke(CloneRoaming(reloadedSettings));

        return new StorageSwitchResult(true, ReloadedFromTarget: reloadedFromTarget);
    }

    /// <summary>Manually checks and reloads roaming settings from disk if changed externally.</summary>
    public bool ReloadRoamingIfChanged()
    {
        RoamingSettings? reloaded = null;
        lock (_gate)
        {
            if (_disposed)
                return false;
            var path = Path.Combine(ResolveActiveRoamingConfigDirLocked(), SettingsFileName);
            if (!File.Exists(path))
                return false;

            var hash = ComputeFileHash(path);
            if (hash is not null && string.Equals(hash, _lastWrittenRoamingHash, StringComparison.Ordinal))
                return false;

            if (!JsonSettingsFile.TryLoad(path, CoreJsonContext.Default.RoamingSettings, out var disk))
                return false;

            NormalizeRoaming(disk);
            _lastWrittenRoamingHash = hash;
            if (RoamingEquals(disk, _roaming))
            {
                _roamingBaseline = CloneRoaming(disk);
                return false;
            }

            _roaming = disk;
            _roamingBaseline = CloneRoaming(disk);
            reloaded = CloneRoaming(disk);
        }

        if (reloaded is not null)
        {
            RoamingSettingsReloaded?.Invoke(reloaded);
            return true;
        }

        return false;
    }

    private void Initialize(AppPaths? legacyAppPaths)
    {
        lock (_gate)
        {
            JsonSettingsFile.TryLoad(MachineSettingsPath, CoreJsonContext.Default.MachineSettings, out var machine);
            NormalizeMachine(machine);
            _machine = machine;
            _machineBaseline = CloneMachine(machine);

            var activeDir = ResolveActiveRoamingConfigDirLocked();
            var roamingPath = Path.Combine(activeDir, SettingsFileName);
            var loaded = JsonSettingsFile.TryLoad(roamingPath, CoreJsonContext.Default.RoamingSettings, out var roaming);
            if (!loaded && legacyAppPaths is not null && File.Exists(legacyAppPaths.SettingsFile))
            {
                var legacy = ServerSettings.Load(legacyAppPaths);
                roaming = new RoamingSettings
                {
                    Language = legacy.Language,
                    Theme = legacy.Theme,
                    UpdateCheckIntervalHours = legacy.UpdateCheckIntervalHours,
                    AutoDownloadUpdates = legacy.AutoDownloadUpdates,
                    DisableUpdateMirror = legacy.DisableUpdateMirror,
                };
                NormalizeRoaming(roaming);
                Directory.CreateDirectory(activeDir);
                JsonSettingsFile.TryMergeAndWrite<RoamingSettings>(
                    roamingPath,
                    roaming,
                    roaming,
                    NormalizeRoaming,
                    forceAllLocal: true,
                    CoreJsonContext.Default.RoamingSettings,
                    out var migrated);
                roaming = migrated;
            }
            else
            {
                NormalizeRoaming(roaming);
            }

            _roaming = roaming;
            _roamingBaseline = CloneRoaming(roaming);
            _lastWrittenRoamingHash = ComputeFileHash(roamingPath);

            if (Directory.Exists(activeDir))
                EnsureWatcherLocked(activeDir);
        }
    }

    private void OnConfigDirectoryChanged(IReadOnlySet<string> changedPaths)
    {
        string targetPath;
        lock (_gate)
        {
            if (_disposed)
                return;
            targetPath = Path.Combine(ResolveActiveRoamingConfigDirLocked(), SettingsFileName);
        }

        var settingsTouched = changedPaths.Any(p =>
            string.Equals(NormalizePath(p), NormalizePath(targetPath), StringComparison.OrdinalIgnoreCase));
        if (!settingsTouched)
            return;

        ReloadRoamingIfChanged();
    }

    private void RestartWatcher()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            var dir = ResolveActiveRoamingConfigDirLocked();
            if (Directory.Exists(dir))
                EnsureWatcherLocked(dir);
        }
    }

    private void EnsureWatcherLocked(string configDir)
    {
        if (_disposed || !Directory.Exists(configDir))
            return;
        try
        {
            _watcher.Watch(configDir);
        }
        catch
        {
            // Best-effort watcher setup; never crash settings saves.
        }
    }

    private string ResolveActiveRoamingConfigDirLocked()
    {
        var effective = ResolveEffectiveLocation(_machine.StorageLocation, _machine.CustomConfigDirectory);
        return ResolveConfigRoot(effective, _machine.CustomConfigDirectory);
    }

    private StorageSnapshot BuildSnapshotLocked()
    {
        var forced = IsPortableForced;
        var effective = ResolveEffectiveLocation(_machine.StorageLocation, _machine.CustomConfigDirectory);
        var activeDir = ResolveConfigRoot(effective, _machine.CustomConfigDirectory);
        return new StorageSnapshot(
            SavedLocation: _machine.StorageLocation,
            EffectiveLocation: effective,
            IsPortableForced: forced,
            CustomConfigDirectory: _machine.CustomConfigDirectory,
            ActiveRoamingConfigDir: activeDir,
            LocalConfigDir: _localConfigDir,
            ProgramConfigDir: _programConfigDir,
            UserRoamingConfigDir: _userRoamingConfigDir);
    }

    private bool TryDeleteProgramConfigDir(out string? error)
    {
        if (_storage is not null)
            return _storage.TryDeleteProgramConfig(out error);

        error = null;
        try
        {
            var configRoot = NormalizePath(_programConfigDir);
            var programRoot = NormalizePath(_programDir);
            if (!configRoot.StartsWith(programRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                error = "Program Config path is outside the executable directory.";
                return false;
            }

            if (Directory.Exists(configRoot))
                Directory.Delete(configRoot, recursive: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void NormalizeMachine(MachineSettings settings)
    {
        if (!Enum.IsDefined(settings.StorageLocation))
            settings.StorageLocation = StorageLocation.UserDirectory;
        settings.CustomConfigDirectory = (settings.CustomConfigDirectory ?? "").Trim();
    }

    public static void NormalizeRoaming(RoamingSettings settings)
    {
        settings.Language = ServerSettings.NormalizeLanguage(settings.Language);
        settings.Theme = ServerSettings.NormalizeTheme(settings.Theme);
        settings.UpdateCheckIntervalHours = ServerSettings.NormalizeUpdateCheckIntervalHours(settings.UpdateCheckIntervalHours);
    }

    private static bool MachineEquals(MachineSettings a, MachineSettings b) =>
        a.StorageLocation == b.StorageLocation
        && string.Equals(a.CustomConfigDirectory, b.CustomConfigDirectory, StringComparison.OrdinalIgnoreCase)
        && a.MainWindowMaximized == b.MainWindowMaximized
        && a.BrowserWindowMaximized == b.BrowserWindowMaximized;

    private static bool RoamingEquals(RoamingSettings a, RoamingSettings b) =>
        string.Equals(a.Language, b.Language, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Theme, b.Theme, StringComparison.OrdinalIgnoreCase)
        && a.UpdateCheckIntervalHours == b.UpdateCheckIntervalHours
        && a.AutoDownloadUpdates == b.AutoDownloadUpdates
        && a.DisableUpdateMirror == b.DisableUpdateMirror;

    private static MachineSettings CloneMachine(MachineSettings value) =>
        JsonSettingsFile.Clone(value, CoreJsonContext.Default.MachineSettings);

    private static RoamingSettings CloneRoaming(RoamingSettings value) =>
        JsonSettingsFile.Clone(value, CoreJsonContext.Default.RoamingSettings);

    private static string? ComputeFileHash(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizePath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path.Trim());
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return full;
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        _watcher.Dispose();
    }
}
