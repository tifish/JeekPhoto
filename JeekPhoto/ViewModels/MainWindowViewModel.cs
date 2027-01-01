using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Security;
using JeekPhoto.Core.Sync;
using JeekPhoto.Services;
using JeekTools;
using JeekTools.Update;

namespace JeekPhoto.ViewModels;

public enum StorageSwitchConfirmation
{
    Cancel,
    MoveFiles,
    UseNewWithoutMoving,
    DeletePortableAndSwitch,
}

public partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly AppHost _host;
    private ServerSettings _lastSettings;
    private readonly DispatcherTimer _timer;
    private bool _disposed;

    public MainWindowViewModel(AppHost host)
    {
        _host = host;
        _title = DebugInstanceContext.DecorateTitle(Localizer.Get(LocKeys.Main_WindowTitle));
        _languageOptions = AppLocalization.BuildLanguageOptions();
        _themeOptions = AppTheme.BuildThemeOptions();
        _storageLocationOptions = BuildStorageLocationOptions();
        _updateIntervalOptions = BuildUpdateIntervalOptions();
        _lastSettings = host.Server.Settings;
        LoadSettings(_lastSettings);
        LoadStorageState(host.Preferences.GetSnapshot());
        _ = LoadAutoStartAsync(reportInitializationError: true);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => _ = RefreshStatusSafeAsync();
        _timer.Start();
        _ = RefreshStatusSafeAsync();
        RefreshPairedDevices();
        RefreshSyncStatus();
        RefreshUpdateState(host.Updater.Snapshot);
        host.Server.Devices.Changed += OnDevicesOrMeshChanged;
        host.Server.Mesh.Changed += OnDevicesOrMeshChanged;
        host.Server.MeshSync.Changed += OnDevicesOrMeshChanged;
        host.Server.Sync.StatusChanged += OnSyncStatusChanged;
        host.Server.SettingsChanged += OnServerSettingsChanged;
        host.Preferences.StorageChanged += OnPreferencesStorageChanged;
        host.Preferences.RoamingSettingsReloaded += OnPreferencesRoamingReloaded;
        host.Updater.StateChanged += OnUpdateStateChanged;
        Localizer.LanguageChanged += OnLanguageChanged;
        AppTheme.ThemeChanged += OnThemeChanged;
    }

    public ObservableCollection<PairedDeviceItem> PairedDevices { get; } = [];

    public ObservableCollection<PairedDeviceItem> VisiblePairedDevices { get; } = [];

    public ObservableCollection<PairedDeviceItem> MeshPeerItems { get; } = [];

    public ObservableCollection<ActiveSyncSessionItem> ActiveSyncItems { get; } = [];

    public bool HasActiveSync => ActiveSyncItems.Count > 0;

    public string ActiveSyncBadgeText => HasActiveSync
        ? Localizer.Get(LocKeys.Sync_ActiveCountBadge, ActiveSyncItems.Count)
        : Localizer.Get(LocKeys.Sync_IdleBadge);

    [ObservableProperty]
    private string _syncIdleSummaryText = "";

    private const int DefaultVisibleDeviceCount = 2;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceListToggleText))]
    private bool _isAllDevicesExpanded;

    public bool HasPairedDevices => PairedDevices.Count > 0;

    public bool HasMoreDevices => PairedDevices.Count > DefaultVisibleDeviceCount;

    public string DeviceListToggleText => IsAllDevicesExpanded
        ? Localizer.Get(LocKeys.Common_Collapse)
        : Localizer.Get(LocKeys.Settings_ShowAllDevices, PairedDevices.Count);

    [RelayCommand]
    private void ToggleAllDevicesExpanded()
    {
        IsAllDevicesExpanded = !IsAllDevicesExpanded;
        RebuildVisiblePairedDevices();
    }

    private void RebuildVisiblePairedDevices()
    {
        var wasRefreshing = _refreshingDevices;
        _refreshingDevices = true;
        try
        {
            VisiblePairedDevices.Clear();
            var limit = IsAllDevicesExpanded ? PairedDevices.Count : Math.Min(DefaultVisibleDeviceCount, PairedDevices.Count);
            for (var i = 0; i < limit; i++)
                VisiblePairedDevices.Add(PairedDevices[i]);
        }
        finally
        {
            _refreshingDevices = wasRefreshing;
        }
    }

    public bool HasMeshPeers => MeshPeerItems.Count > 0;

    private int _devicesRefreshPosted;
    private int _syncStatusRefreshPosted;
    private bool _refreshingDevices;
    private bool _devicesRefreshQueued;

    internal bool IsRefreshingDevices => _refreshingDevices;

    private void OnDevicesOrMeshChanged()
    {
        if (_disposed || Interlocked.Exchange(ref _devicesRefreshPosted, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _devicesRefreshPosted, 0);
            RefreshPairedDevices();
            RefreshSyncStatus();
        });
    }

    private void OnSyncStatusChanged()
    {
        if (_disposed || Interlocked.Exchange(ref _syncStatusRefreshPosted, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _syncStatusRefreshPosted, 0);
            RefreshPairedDevices();
            RefreshSyncStatus();
        });
    }

    [ObservableProperty]
    private bool _isConnectPcExpanded;

    [RelayCommand]
    private void ToggleConnectPc() => IsConnectPcExpanded = !IsConnectPcExpanded;

    [ObservableProperty]
    private string _peerPairingLink = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMeshMessage))]
    private string _meshMessage = "";

    public bool HasMeshMessage => !string.IsNullOrWhiteSpace(MeshMessage);

    [ObservableProperty]
    private bool _meshBusy;

    [RelayCommand]
    private async Task PairPeerServerAsync()
    {
        var link = PeerPairingLink.Trim();
        if (link.Length == 0)
        {
            MeshMessage = Localizer.Get(LocKeys.Sync_MeshPastePrompt);
            return;
        }
        MeshBusy = true;
        MeshMessage = Localizer.Get(LocKeys.Sync_MeshPairing);
        try
        {
            var peer = await Task.Run(() => Server.MeshSync.PairWithServerAsync(link));
            PeerPairingLink = "";
            IsConnectPcExpanded = false;
            MeshMessage = Localizer.Get(LocKeys.Sync_MeshPaired, peer.Name);
            RefreshPairedDevices();
        }
        catch (Exception ex)
        {
            var detail = ex.Message.Contains("时间：", StringComparison.Ordinal)
                ? ex.Message
                : ErrorDiagnostics.Format(summary: ex.Message, operation: "电脑互联配对", error: ex);
            MeshMessage = Localizer.Get(LocKeys.Sync_MeshPairFailed, detail);
        }
        finally
        {
            MeshBusy = false;
        }
    }

    [RelayCommand]
    private async Task SyncAllMeshPeersAsync()
    {
        MeshBusy = true;
        MeshMessage = Localizer.Get(LocKeys.Sync_MeshSyncingAll);
        try
        {
            var (synced, failed) = await Task.Run(() => Server.MeshSync.SyncAllPeersAsync(waitIfBusy: true));
            MeshMessage = failed == 0
                ? Localizer.Get(LocKeys.Sync_MeshSyncAllDone, synced, $"{DateTime.Now:HH:mm:ss}")
                : Localizer.Get(LocKeys.Sync_MeshSyncAllPartial, synced, failed);
            RefreshPairedDevices();
        }
        catch (Exception ex)
        {
            var detail = ex.Message.Contains("时间：", StringComparison.Ordinal)
                ? ex.Message
                : ErrorDiagnostics.Format(summary: ex.Message, operation: "电脑互联全部同步", error: ex);
            MeshMessage = Localizer.Get(LocKeys.Sync_MeshSyncError, detail);
        }
        finally
        {
            MeshBusy = false;
        }
    }

    public async Task SyncSingleMeshPeerAsync(string deviceId)
    {
        MeshBusy = true;
        try
        {
            await Task.Run(() => Server.MeshSync.SyncPeerAsync(deviceId, waitIfBusy: true));
            MeshMessage = Localizer.Get(LocKeys.Sync_MeshPeerSynced, $"{DateTime.Now:HH:mm:ss}");
        }
        catch (Exception ex)
        {
            var detail = ex.Message.Contains("时间：", StringComparison.Ordinal)
                ? ex.Message
                : ErrorDiagnostics.Format(summary: ex.Message, operation: "电脑互联同步", error: ex, target: deviceId);
            MeshMessage = Localizer.Get(LocKeys.Sync_MeshPeerFailed, detail);
        }
        finally
        {
            MeshBusy = false;
            RefreshPairedDevices();
        }
    }

    public ObservableCollection<DevicePhoneSyncFolderEditor> PhoneSyncDeviceFolders { get; } = [];

    public bool HasPhoneSyncDeviceFolders => PhoneSyncDeviceFolders.Count > 0;

    private void SyncPhoneDeviceFolderEditors(IReadOnlyList<PairedDevice> devices, bool overwriteDrafts)
    {
        var phones = devices
            .Where(d => d.Role != "server" && d.Role != "viewer")
            .OrderByDescending(d => d.LastSeenAt ?? d.CreatedAt)
            .ToList();
        var savedById = (Server.Settings.DeviceSyncFolders ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c.DeviceId))
            .ToDictionary(c => c.DeviceId, StringComparer.Ordinal);
        var existingById = PhoneSyncDeviceFolders.ToDictionary(e => e.DeviceId, StringComparer.Ordinal);
        var statusesById = Server.Sync.GetStatuses().ToDictionary(s => s.DeviceId, StringComparer.Ordinal);
        var phoneSyncOn = Server.Settings.PhoneSyncEnabled;

        PhoneSyncDeviceFolders.Clear();
        foreach (var phone in phones)
        {
            savedById.TryGetValue(phone.Id, out var saved);
            DevicePhoneSyncFolderEditor editor;
            if (!overwriteDrafts && existingById.TryGetValue(phone.Id, out var prev))
            {
                prev.DeviceName = phone.Name;
                prev.RefreshLanguage();
                editor = prev;
            }
            else
            {
                editor = new DevicePhoneSyncFolderEditor(
                    phone.Id,
                    phone.Name,
                    saved?.PhotosDirectory ?? "",
                    saved?.ScreenshotsDirectory ?? "");
            }

            var status = statusesById.GetValueOrDefault(phone.Id);
            var effectivePhotos = Server.Sync.ResolveDirectory(phone.Id, phone.Name, SyncCategory.Photos, createFallbackIfRootExists: false);
            var effectiveScreenshots = Server.Sync.ResolveDirectory(phone.Id, phone.Name, SyncCategory.Screenshots, createFallbackIfRootExists: false);
            var hasAnyDir = effectivePhotos is not null || effectiveScreenshots is not null;
            var statusText = hasAnyDir || status is not null
                ? SyncStatusFormatter.FormatPhoneRowStatus(status)
                : Localizer.Get(LocKeys.Sync_RowUnconfigured);
            var statusIsError = phoneSyncOn && hasAnyDir && !string.IsNullOrWhiteSpace(status?.Error);
            var (stateBadge, isSuccess, isInfo, isError) = BuildPhoneStateBadge(phoneSyncOn, hasAnyDir, status);
            editor.UpdateSyncState(statusText, statusIsError, stateBadge, isSuccess, isInfo, isError);
            PhoneSyncDeviceFolders.Add(editor);
        }

        OnPropertyChanged(nameof(HasPhoneSyncDeviceFolders));
    }

    private static (string Badge, bool IsSuccess, bool IsInfo, bool IsError) BuildPhoneStateBadge(
        bool phoneSyncOn,
        bool hasAnyDir,
        DeviceSyncStatus? status)
    {
        if (!phoneSyncOn)
            return (Localizer.Get(LocKeys.Sync_BadgeDisabled), false, false, false);
        if (!hasAnyDir)
            return (Localizer.Get(LocKeys.Sync_BadgeUnconfigured), false, false, false);
        if (status is { Active: true })
        {
            var badge = SyncStatusFormatter.FormatDirectionOrPhase(status.Direction, status.Phase);
            var isDownload = status.Direction == SyncTransferDirection.Download;
            return (badge, isDownload, !isDownload, false);
        }
        if (status is { Error.Length: > 0 })
            return (Localizer.Get(LocKeys.Sync_BadgeError), false, false, true);
        return (Localizer.Get(LocKeys.Sync_BadgeReady), true, false, false);
    }

    public void RefreshPairedDevices()
    {
        if (_disposed)
            return;
        if (_refreshingDevices)
        {
            if (!_devicesRefreshQueued)
            {
                _devicesRefreshQueued = true;
                Dispatcher.UIThread.Post(() =>
                {
                    _devicesRefreshQueued = false;
                    RefreshPairedDevices();
                });
            }
            return;
        }

        _refreshingDevices = true;
        try
        {
            var devices = Server.Devices.List().OrderByDescending(d => d.LastSeenAt ?? d.CreatedAt).ToList();
            var peers = Server.Mesh.ListPeers();
            var peersById = peers.ToDictionary(p => p.DeviceId, StringComparer.Ordinal);
            var activeMeshByPeerId = Server.MeshSync.GetActiveSyncs()
                .GroupBy(s => s.PeerId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var statusesById = Server.Sync.GetStatuses().ToDictionary(s => s.DeviceId, StringComparer.Ordinal);
            var customConfigs = (Server.Settings.DeviceSyncFolders ?? [])
                .Where(c => !string.IsNullOrWhiteSpace(c.DeviceId)
                            && (!string.IsNullOrWhiteSpace(c.PhotosDirectory) || !string.IsNullOrWhiteSpace(c.ScreenshotsDirectory)))
                .ToDictionary(c => c.DeviceId, StringComparer.Ordinal);
            var phoneSyncOn = Server.Settings.PhoneSyncEnabled;

            var built = new List<PairedDeviceItem>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            // 1. Paired devices (phones, viewers, and server PCs).
            foreach (var device in devices)
            {
                if (!seenIds.Add(device.Id))
                    continue;

                if (peersById.TryGetValue(device.Id, out var matchingPeer))
                {
                    built.Add(BuildMeshPeerItem(matchingPeer, activeMeshByPeerId.GetValueOrDefault(matchingPeer.DeviceId)));
                    continue;
                }

                var isPhone = device.Role != "server" && device.Role != "viewer";
                var roleLabel = device.Role switch
                {
                    "server" => Localizer.Get(LocKeys.Main_RoleServer),
                    "viewer" => Localizer.Get(LocKeys.Main_RoleViewer),
                    _ => Localizer.Get(LocKeys.Main_RolePhone),
                };
                var sourceLabel = device.Source == "mesh"
                    ? (!string.IsNullOrWhiteSpace(device.IntroducedBy) && !string.Equals(device.IntroducedBy, "mesh", StringComparison.OrdinalIgnoreCase)
                        ? Localizer.Get(LocKeys.RemoteSettings_MeshIntroduced, device.IntroducedBy)
                        : Localizer.Get(LocKeys.RemoteSettings_MeshAuto))
                    : Localizer.Get(LocKeys.RemoteSettings_DirectPair);
                var authorizedText = Localizer.Get(LocKeys.Main_DeviceAuthorizedAt, $"{device.CreatedAt:yyyy-MM-dd HH:mm}");
                var seenText = device.LastSeenAt is { } seen
                    ? Localizer.Get(LocKeys.Main_DeviceLastSeen, $"{seen:yyyy-MM-dd HH:mm}", device.LastAddress)
                    : Localizer.Get(LocKeys.Main_DeviceNeverSeen);
                var meta = $"{authorizedText} · {seenText}";

                var status = statusesById.GetValueOrDefault(device.Id);
                var stateBadge = "";
                bool isSuccess = false, isInfo = false, isError = false;
                var statusText = "";
                var statusIsError = false;
                var customFolderSummary = "";

                if (isPhone)
                {
                    var effectivePhotos = Server.Sync.ResolveDirectory(device.Id, device.Name, SyncCategory.Photos, createFallbackIfRootExists: false);
                    var effectiveScreenshots = Server.Sync.ResolveDirectory(device.Id, device.Name, SyncCategory.Screenshots, createFallbackIfRootExists: false);
                    var hasAnyDir = effectivePhotos is not null || effectiveScreenshots is not null;

                    (stateBadge, isSuccess, isInfo, isError) = BuildPhoneStateBadge(phoneSyncOn, hasAnyDir, status);
                    statusText = hasAnyDir || status is not null
                        ? SyncStatusFormatter.FormatPhoneRowStatus(status)
                        : Localizer.Get(LocKeys.Sync_RowUnconfigured);
                    statusIsError = phoneSyncOn && hasAnyDir && !string.IsNullOrWhiteSpace(status?.Error);

                    if (customConfigs.TryGetValue(device.Id, out var custom))
                    {
                        var parts = new List<string>(2);
                        if (!string.IsNullOrWhiteSpace(custom.PhotosDirectory))
                            parts.Add($"{Localizer.Get(LocKeys.Sync_CatPhotos)}: {custom.PhotosDirectory}");
                        if (!string.IsNullOrWhiteSpace(custom.ScreenshotsDirectory))
                            parts.Add($"{Localizer.Get(LocKeys.Sync_CatScreenshots)}: {custom.ScreenshotsDirectory}");
                        if (parts.Count > 0)
                            customFolderSummary = Localizer.Get(LocKeys.Settings_DeviceFolderSummary, string.Join(" · ", parts));
                    }
                }

                built.Add(new PairedDeviceItem(
                    Id: device.Id,
                    Name: device.Name,
                    RoleBadgeText: $"{roleLabel} · {sourceLabel}",
                    MetaText: meta,
                    IsPhone: isPhone,
                    IsPcPeer: false,
                    StateBadgeText: stateBadge,
                    IsBadgeSuccess: isSuccess,
                    IsBadgeInfo: isInfo,
                    IsBadgeError: isError,
                    StatusText: statusText,
                    StatusIsError: statusIsError,
                    CustomFolderSummary: customFolderSummary));
            }

            // 2. Remaining mesh peer PCs not listed in Devices (e.g., outgoing-paired or gossip-discovered).
            foreach (var peer in peers)
            {
                if (!seenIds.Add(peer.DeviceId))
                    continue;
                built.Add(BuildMeshPeerItem(peer, activeMeshByPeerId.GetValueOrDefault(peer.DeviceId)));
            }

            PairedDevices.Clear();
            MeshPeerItems.Clear();
            foreach (var item in built)
            {
                PairedDevices.Add(item);
                if (item.IsPcPeer)
                    MeshPeerItems.Add(item);
            }
            RebuildVisiblePairedDevices();
            SyncPhoneDeviceFolderEditors(devices, overwriteDrafts: false);

            OnPropertyChanged(nameof(HasPairedDevices));
            OnPropertyChanged(nameof(HasMoreDevices));
            OnPropertyChanged(nameof(DeviceListToggleText));
            OnPropertyChanged(nameof(HasMeshPeers));
        }
        finally
        {
            _refreshingDevices = false;
        }
    }

    private static PairedDeviceItem BuildMeshPeerItem(MeshPeerRecord peer, MeshActiveSyncStatus? activeSync)
    {
        var endpoints = peer.LanHosts.ToList();
        if (!string.IsNullOrWhiteSpace(peer.PublicHost))
            endpoints.Add(peer.PublicHost);
        var sourceLabel = peer.Source == "direct"
            ? Localizer.Get(LocKeys.RemoteSettings_DirectPair)
            : string.IsNullOrEmpty(peer.IntroducedBy)
                ? Localizer.Get(LocKeys.Sync_MeshAutoDiscovered)
                : Localizer.Get(LocKeys.Sync_MeshIntroducedBy, peer.IntroducedBy);
        var hasError = activeSync is null && !string.IsNullOrWhiteSpace(peer.LastError);
        var statusLabel = activeSync is not null
            ? SyncStatusFormatter.FormatMeshPeerActiveStatus(activeSync)
            : hasError
                ? Localizer.Get(LocKeys.Sync_MeshFailed, peer.LastError!)
                : peer.LastSyncedAt is { } ts
                    ? Localizer.Get(LocKeys.Sync_MeshLastSynced, $"{ts:HH:mm:ss}", peer.LastSyncSummary)
                    : Localizer.Get(LocKeys.Sync_MeshEnabledWaiting);
        var hostsText = endpoints.Count > 0
            ? string.Join(AppLocalization.ListSeparator, endpoints)
            : Localizer.Get(LocKeys.Sync_MeshNoEndpoints);
        string stateBadge;
        bool isSuccess, isInfo, isError;
        if (activeSync is not null)
        {
            stateBadge = SyncStatusFormatter.FormatDirectionOrPhase(activeSync.Direction, activeSync.Phase);
            isSuccess = activeSync.Direction == SyncTransferDirection.Download;
            isInfo = activeSync.Direction != SyncTransferDirection.Download;
            isError = false;
        }
        else if (hasError)
        {
            stateBadge = Localizer.Get(LocKeys.Sync_BadgeError);
            isSuccess = false;
            isInfo = false;
            isError = true;
        }
        else
        {
            stateBadge = Localizer.Get(LocKeys.Sync_BadgeReady);
            isSuccess = true;
            isInfo = false;
            isError = false;
        }

        return new PairedDeviceItem(
            Id: peer.DeviceId,
            Name: peer.Name,
            RoleBadgeText: $"{Localizer.Get(LocKeys.Main_RoleServer)} · {sourceLabel}",
            MetaText: hostsText,
            IsPhone: false,
            IsPcPeer: true,
            StateBadgeText: stateBadge,
            IsBadgeSuccess: isSuccess,
            IsBadgeInfo: isInfo,
            IsBadgeError: isError,
            StatusText: statusLabel,
            StatusIsError: hasError,
            CustomFolderSummary: "");
    }

    [ObservableProperty]
    private string _title;

    public string VersionText => Localizer.Get(LocKeys.Main_VersionText, AppVersion.DisplayText);

    [ObservableProperty]
    private IReadOnlyList<string> _languageOptions;

    [ObservableProperty]
    private int _selectedLanguageIndex;

    private bool _loadingLanguage;

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        if (_loadingLanguage || value < 0)
            return;
        var code = AppLocalization.LanguageIndexToCode(value);
        if (string.Equals(Server.Settings.Language, code, StringComparison.OrdinalIgnoreCase))
            return;
        AppLocalization.ApplyLanguage(code);
        _ = _host.UpdateSettingsAsync(s => s.Language = code);
    }

    [ObservableProperty]
    private IReadOnlyList<string> _themeOptions;

    [ObservableProperty]
    private int _selectedThemeIndex;

    private bool _loadingTheme;

    partial void OnSelectedThemeIndexChanged(int value)
    {
        if (_loadingTheme || value < 0)
            return;
        var code = AppTheme.ThemeIndexToCode(value);
        if (string.Equals(Server.Settings.Theme, code, StringComparison.OrdinalIgnoreCase))
            return;
        AppTheme.ApplyTheme(code);
        _ = _host.UpdateSettingsAsync(s => s.Theme = code);
    }

    /// <summary>Provided by the view to show the storage-switch confirmation modal dialog.</summary>
    public Func<bool, string, Task<StorageSwitchConfirmation>>? ConfirmStorageSwitchAsync { get; set; }

    /// <summary>Provided by the view to resolve file collisions when moving Config directories.</summary>
    public Func<string, string, Task<ConfigFileConflictChoice>>? ResolveStorageConflictAsync { get; set; }

    [ObservableProperty]
    private IReadOnlyList<string> _storageLocationOptions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomStorageSelected))]
    private int _selectedStorageLocationIndex;

    public bool IsCustomStorageSelected => SelectedStorageLocationIndex == 2;

    [ObservableProperty]
    private string _customConfigDirectory = "";

    [ObservableProperty]
    private bool _isPortableForced;

    [ObservableProperty]
    private string _activeRoamingConfigDir = "";

    [ObservableProperty]
    private string _localConfigDir = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStorageMessage))]
    private string _storageMessage = "";

    public bool HasStorageMessage => !string.IsNullOrWhiteSpace(StorageMessage);

    [ObservableProperty]
    private bool _storageMessageIsError;

    [ObservableProperty]
    private bool _storageBusy;

    private bool _loadingStorage;

    private static IReadOnlyList<string> BuildStorageLocationOptions() =>
    [
        Localizer.Get(LocKeys.Settings_StorageUserDir),
        Localizer.Get(LocKeys.Settings_StoragePortable),
        Localizer.Get(LocKeys.Settings_StorageCustom),
    ];

    private static int StorageLocationToIndex(StorageLocation location) => location switch
    {
        StorageLocation.ProgramDirectory => 1,
        StorageLocation.CustomDirectory => 2,
        _ => 0,
    };

    private static StorageLocation StorageIndexToLocation(int index) => index switch
    {
        1 => StorageLocation.ProgramDirectory,
        2 => StorageLocation.CustomDirectory,
        _ => StorageLocation.UserDirectory,
    };

    private void LoadStorageState(StorageSnapshot snapshot)
    {
        _loadingStorage = true;
        try
        {
            SelectedStorageLocationIndex = StorageLocationToIndex(snapshot.EffectiveLocation);
            CustomConfigDirectory = snapshot.CustomConfigDirectory;
            IsPortableForced = snapshot.IsPortableForced;
            ActiveRoamingConfigDir = snapshot.ActiveRoamingConfigDir;
            LocalConfigDir = snapshot.LocalConfigDir;
        }
        finally
        {
            _loadingStorage = false;
        }
    }

    partial void OnSelectedStorageLocationIndexChanged(int value)
    {
        if (_loadingStorage || value < 0)
            return;

        var target = StorageIndexToLocation(value);
        var current = _host.Preferences.GetSnapshot();
        if (target == current.EffectiveLocation)
            return;

        if (target == StorageLocation.CustomDirectory)
        {
            // Show custom directory row first; user enters or picks a folder and clicks Switch Location.
            StorageMessage = "";
            StorageMessageIsError = false;
            return;
        }

        _ = SwitchStorageLocationInteractiveAsync(target, customBaseDirectory: null);
    }

    [RelayCommand]
    private async Task ApplyCustomStorageLocationAsync()
    {
        await SwitchStorageLocationInteractiveAsync(StorageLocation.CustomDirectory, CustomConfigDirectory);
    }

    public async Task SwitchStorageLocationInteractiveAsync(StorageLocation target, string? customBaseDirectory)
    {
        if (StorageBusy)
            return;

        string normalizedCustom = "";
        if (target == StorageLocation.CustomDirectory)
        {
            if (!AppPreferencesStore.TryValidateCustomBaseDirectory(customBaseDirectory, out normalizedCustom, out var errCode))
            {
                StorageMessageIsError = true;
                StorageMessage = FormatCustomDirError(errCode);
                return;
            }
        }

        var snapshot = _host.Preferences.GetSnapshot();
        var destConfigDir = _host.Preferences.ResolveConfigRoot(target, normalizedCustom);
        var leavingPortable = snapshot.IsPortableForced && target != StorageLocation.ProgramDirectory;

        StorageSwitchConfirmation choice;
        if (ConfirmStorageSwitchAsync is { } confirm)
        {
            choice = await confirm(leavingPortable, destConfigDir);
        }
        else
        {
            choice = StorageSwitchConfirmation.MoveFiles;
        }

        if (choice == StorageSwitchConfirmation.Cancel)
        {
            LoadStorageState(_host.Preferences.GetSnapshot());
            return;
        }

        StorageBusy = true;
        StorageMessage = "";
        StorageMessageIsError = false;
        try
        {
            var moveFiles = choice == StorageSwitchConfirmation.MoveFiles;
            var deletePortable = choice == StorageSwitchConfirmation.DeletePortableAndSwitch;
            var result = await _host.Preferences.SwitchStorageLocationAsync(
                target,
                normalizedCustom,
                moveExistingFiles: moveFiles,
                deletePortableWhenNotMoving: deletePortable,
                resolveConflict: ResolveStorageConflictAsync);

            var updatedSnapshot = _host.Preferences.GetSnapshot();
            LoadStorageState(updatedSnapshot);

            if (result.Cancelled)
                return;

            if (!result.Success)
            {
                StorageMessageIsError = true;
                StorageMessage = FormatSwitchError(result.Error);
                return;
            }

            StorageMessageIsError = false;
            StorageMessage = result.ReloadedFromTarget
                ? Localizer.Get(LocKeys.Settings_StorageSwitchedReloaded, updatedSnapshot.ActiveRoamingConfigDir)
                : Localizer.Get(LocKeys.Settings_StorageSwitched, updatedSnapshot.ActiveRoamingConfigDir);
        }
        finally
        {
            StorageBusy = false;
        }
    }

    [RelayCommand]
    private void OpenRoamingConfigDirectory() => OpenFolderInExplorer(ActiveRoamingConfigDir);

    [RelayCommand]
    private void OpenLocalConfigDirectory() => OpenFolderInExplorer(LocalConfigDir);

    [RelayCommand]
    private void OpenPhotoRoot()
    {
        var root = ServerSettings.NormalizePhotoRoot(PhotoRoot);
        SettingsMessage = root.Length == 0
            ? Localizer.Get(LocKeys.Settings_InvalidPhotoRoot)
            : OpenFolderInExplorer(root) is { } error
                ? Localizer.Get(LocKeys.Settings_OpenRootFailed, error)
                : "";
    }

    private static string? OpenFolderInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static string FormatCustomDirError(string? code) => code switch
    {
        "empty" => Localizer.Get(LocKeys.Settings_StorageErrEmpty),
        "not_absolute" => Localizer.Get(LocKeys.Settings_StorageErrNotAbs),
        "drive_missing" => Localizer.Get(LocKeys.Settings_StorageErrDriveMissing),
        "ends_with_config" => Localizer.Get(LocKeys.Settings_StorageErrEndsWithConfig),
        _ => Localizer.Get(LocKeys.Settings_StorageErrFailed, code ?? ""),
    };

    private static string FormatSwitchError(string? error)
    {
        if (error is not null && error.StartsWith("invalid_custom_dir:", StringComparison.Ordinal))
            return FormatCustomDirError(error["invalid_custom_dir:".Length..]);
        return Localizer.Get(LocKeys.Settings_StorageErrFailed, error ?? "");
    }

    private void OnPreferencesStorageChanged(StorageSnapshot snapshot) => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed)
            LoadStorageState(snapshot);
    });

    private void OnPreferencesRoamingReloaded(RoamingSettings roaming) => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed)
            return;
        StorageMessageIsError = false;
        StorageMessage = Localizer.Get(LocKeys.Settings_StorageReloadedExternal);
    });

    private void OnThemeChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed)
            return;
        _loadingTheme = true;
        try
        {
            SelectedThemeIndex = AppTheme.ThemeCodeToIndex(AppTheme.SavedTheme);
        }
        finally
        {
            _loadingTheme = false;
        }
    });

    private void OnLanguageChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed)
            return;
        Title = DebugInstanceContext.DecorateTitle(Localizer.Get(LocKeys.Main_WindowTitle));
        OnPropertyChanged(nameof(VersionText));
        _loadingLanguage = true;
        try
        {
            LanguageOptions = AppLocalization.BuildLanguageOptions();
            SelectedLanguageIndex = AppLocalization.LanguageCodeToIndex(AppLocalization.SavedLanguage);
        }
        finally
        {
            _loadingLanguage = false;
        }
        _loadingTheme = true;
        try
        {
            ThemeOptions = AppTheme.BuildThemeOptions();
            SelectedThemeIndex = AppTheme.ThemeCodeToIndex(AppTheme.SavedTheme);
        }
        finally
        {
            _loadingTheme = false;
        }
        _loadingStorage = true;
        try
        {
            StorageLocationOptions = BuildStorageLocationOptions();
            SelectedStorageLocationIndex = StorageLocationToIndex(_host.Preferences.GetSnapshot().EffectiveLocation);
        }
        finally
        {
            _loadingStorage = false;
        }
        _loadingUpdateSettings = true;
        try
        {
            UpdateIntervalOptions = BuildUpdateIntervalOptions();
            SelectedUpdateIntervalIndex = ServerSettings.UpdateIntervalHoursToIndex(Server.Settings.UpdateCheckIntervalHours);
            AutoDownloadUpdates = Server.Settings.AutoDownloadUpdates;
            DisableUpdateMirror = Server.Settings.DisableUpdateMirror;
        }
        finally
        {
            _loadingUpdateSettings = false;
        }
        OnPropertyChanged(nameof(UpdateChannelHintText));
        RefreshUpdateState(_host.Updater.Snapshot);
        UpdateDefaultLanHostHint();
        foreach (var editor in PhoneSyncDeviceFolders)
            editor.RefreshLanguage();
        OnPropertyChanged(nameof(DeviceListToggleText));
        RefreshPairedDevices();
        RefreshSyncStatus();
        RefreshFirewall();
        _ = RefreshStatusSafeAsync();
    });

    private PhotoServer Server => _host.Server;

    private bool _loadingPhoneSyncEnabled;

    [ObservableProperty]
    private bool _phoneSyncEnabled = true;

    [ObservableProperty]
    private bool _phoneSyncToggleBusy;

    partial void OnPhoneSyncEnabledChanged(bool value)
    {
        if (!_loadingPhoneSyncEnabled)
            _ = SetPhoneSyncEnabledAsync(value);
    }

    private async Task SetPhoneSyncEnabledAsync(bool value)
    {
        PhoneSyncToggleBusy = true;
        try
        {
            await _host.UpdateSettingsAsync(s => s.PhoneSyncEnabled = value);
            RefreshPairedDevices();
            RefreshSyncStatus();
            SettingsMessage = Localizer.Get(LocKeys.Settings_SavedAt, $"{DateTime.Now:HH:mm:ss}");
        }
        catch (Exception ex)
        {
            SettingsMessage = Localizer.Get(LocKeys.Sync_SaveFailed, ex.Message);
            _loadingPhoneSyncEnabled = true;
            PhoneSyncEnabled = Server.Settings.PhoneSyncEnabled;
            _loadingPhoneSyncEnabled = false;
        }
        finally
        {
            PhoneSyncToggleBusy = false;
        }
    }

    private int _photoRootSaveVersion;
    private int _inFlightPhotoRootVersion;
    private string? _inFlightPhotoRoot;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPhotoRoot))]
    private string _photoRoot = "";

    public bool HasPhotoRoot => !string.IsNullOrWhiteSpace(PhotoRoot);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPhotoRootMessage))]
    private string _photoRootMessage = "";

    public bool HasPhotoRootMessage => !string.IsNullOrWhiteSpace(PhotoRootMessage);

    [ObservableProperty]
    private bool _photoRootMessageIsError;

    [RelayCommand]
    private Task ClearPhotoRootAsync()
    {
        PhotoRoot = "";
        return SavePhotoRootCoreAsync("", rollbackOnFailure: true);
    }

    public Task ApplyPhotoRootAsync(string path)
    {
        PhotoRoot = path;
        return SavePhotoRootCoreAsync(path, rollbackOnFailure: true);
    }

    public Task CommitPhotoRootAsync(string? rawText = null)
    {
        var candidate = rawText ?? PhotoRoot;
        if (!string.Equals(PhotoRoot, candidate, StringComparison.Ordinal))
            PhotoRoot = candidate;
        var rawRoot = candidate.Trim();
        var currentSaved = Server.Settings.PhotoRoot.Trim();

        if (_inFlightPhotoRoot is not null && _inFlightPhotoRootVersion == _photoRootSaveVersion)
        {
            if (string.Equals(_inFlightPhotoRoot, rawRoot, StringComparison.Ordinal))
                return Task.CompletedTask;
        }
        else if (rawRoot.Length == 0 && currentSaved.Length == 0)
        {
            return Task.CompletedTask;
        }
        else
        {
            var normalized = ServerSettings.NormalizePhotoRoot(rawRoot);
            if (rawRoot.Length > 0 && normalized.Length > 0
                && string.Equals(normalized, ServerSettings.NormalizePhotoRoot(currentSaved), StringComparison.OrdinalIgnoreCase))
            {
                return Task.CompletedTask;
            }
        }

        return SavePhotoRootCoreAsync(rawRoot, rollbackOnFailure: false);
    }

    private async Task SavePhotoRootCoreAsync(string input, bool rollbackOnFailure)
    {
        var rawRoot = input.Trim();
        var root = ServerSettings.NormalizePhotoRoot(rawRoot);
        var version = ++_photoRootSaveVersion;

        if (rawRoot.Length > 0 && root.Length == 0)
        {
            if (rollbackOnFailure)
                PhotoRoot = Server.Settings.PhotoRoot;
            PhotoRootMessageIsError = true;
            PhotoRootMessage = Localizer.Get(LocKeys.Settings_InvalidPhotoRoot);
            return;
        }

        _inFlightPhotoRoot = rawRoot;
        _inFlightPhotoRootVersion = version;
        try
        {
            await _host.UpdateSettingsAsync(s => s.PhotoRoot = root, syncPreferences: false);
            if (_disposed || version != _photoRootSaveVersion)
                return;
            if (string.Equals(PhotoRoot.Trim(), rawRoot, StringComparison.Ordinal))
            {
                if (PhotoRoot != root)
                    PhotoRoot = root;
                PhotoRootMessageIsError = false;
                PhotoRootMessage = Localizer.Get(LocKeys.Settings_SavedAt, $"{DateTime.Now:HH:mm:ss}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && root.Length > 0 && !Directory.Exists(root))
        {
            if (_disposed || version != _photoRootSaveVersion)
                return;
            if (rollbackOnFailure)
                PhotoRoot = Server.Settings.PhotoRoot;
            PhotoRootMessageIsError = true;
            PhotoRootMessage = Localizer.Get(LocKeys.Settings_RootCreationFailed);
        }
        catch (Exception ex)
        {
            if (_disposed || version != _photoRootSaveVersion)
                return;
            if (rollbackOnFailure)
                PhotoRoot = Server.Settings.PhotoRoot;
            PhotoRootMessageIsError = true;
            PhotoRootMessage = Localizer.Get(LocKeys.Sync_SaveFailed, ex.Message);
        }
        finally
        {
            if (_inFlightPhotoRootVersion == version)
                _inFlightPhotoRoot = null;
        }
    }

    partial void OnPhotoRootChanged(string value)
    {
        PhotoRootMessage = "";
        PhotoRootMessageIsError = false;
    }

    [ObservableProperty]
    private string _cacheDirectory = "";

    [ObservableProperty]
    private string _port = "";

    [ObservableProperty]
    private string _lanHost = "";

    [ObservableProperty]
    private string _defaultLanHostHint = "";

    [ObservableProperty]
    private string _publicHost = "";

    [ObservableProperty]
    private string _publicPort = "";

    [ObservableProperty]
    private string _serverName = "";

    [ObservableProperty]
    private string _endpointText = "";

    [ObservableProperty]
    private string _fingerprintText = "";

    [ObservableProperty]
    private string _libraryText = "";

    [ObservableProperty]
    private string _scanText = "";

    [ObservableProperty]
    private string _imagesText = "";

    [ObservableProperty]
    private string _contentText = "";

    [ObservableProperty]
    private string _peopleText = "";

    [ObservableProperty]
    private string _syncText = Localizer.Get(LocKeys.Sync_Idle);

    [ObservableProperty]
    private bool _syncActive;

    [ObservableProperty]
    private bool _syncIndeterminate;

    [ObservableProperty]
    private double _syncProgressMax = 1;

    [ObservableProperty]
    private double _syncProgressValue;

    [ObservableProperty]
    private string _phoneSyncSummaryText = "";

    [ObservableProperty]
    private bool _phoneSyncSummaryIsError;

    [ObservableProperty]
    private string _appText = "";

    /// <summary>Shown while a model is missing or being installed, and with the outcome afterwards.</summary>
    [ObservableProperty]
    private bool _modelsVisible;

    [ObservableProperty]
    private bool _modelsButtonVisible;

    [ObservableProperty]
    private string _modelsButtonText = "";

    [ObservableProperty]
    private string _modelsText = "";

    [ObservableProperty]
    private string _settingsMessage = "";

    [ObservableProperty]
    private bool _autoStartEnabled;

    [ObservableProperty]
    private bool _serverEnabled = true;

    [ObservableProperty]
    private bool _serverToggleBusy;

    [ObservableProperty]
    private string _systemMessage = "";

    [ObservableProperty]
    private bool _autoStartBusy = true;

    [ObservableProperty]
    private string _firewallText = Localizer.Get(LocKeys.Firewall_Pending);

    [ObservableProperty]
    private bool _firewallBusy;

    private bool _loadingAutoStart;
    private bool _loadingServerEnabled;
    private bool _loadingUpdateSettings;

    [ObservableProperty]
    private IReadOnlyList<string> _updateIntervalOptions = [];

    [ObservableProperty]
    private int _selectedUpdateIntervalIndex;

    [ObservableProperty]
    private bool _autoDownloadUpdates = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateChannelHintText))]
    private bool _disableUpdateMirror;

    public string UpdateChannelHintText => DisableUpdateMirror
        ? Localizer.Get(LocKeys.Settings_UpdateChannelGitHubOnly)
        : Localizer.Get(LocKeys.Settings_UpdateChannelHint);

    [ObservableProperty]
    private string _updateStatusText = "";

    [ObservableProperty]
    private bool _updateStatusIsError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateNotes))]
    private string _updateNotesText = "";

    public bool HasUpdateNotes => !string.IsNullOrWhiteSpace(UpdateNotesText);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyUpdate))]
    private bool _hasAvailableUpdate;

    [ObservableProperty]
    private string _updateBadgeText = "";

    [ObservableProperty]
    private string _applyUpdateButtonText = Localizer.Get(LocKeys.About_ApplyBtn);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdate))]
    [NotifyPropertyChangedFor(nameof(CanApplyUpdate))]
    [NotifyPropertyChangedFor(nameof(ShowUpdateProgressBar))]
    private bool _isUpdateChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdate))]
    [NotifyPropertyChangedFor(nameof(CanApplyUpdate))]
    [NotifyPropertyChangedFor(nameof(ShowUpdateProgressBar))]
    private bool _isUpdateDownloading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdate))]
    [NotifyPropertyChangedFor(nameof(CanApplyUpdate))]
    [NotifyPropertyChangedFor(nameof(ShowUpdateProgressBar))]
    private bool _isUpdateApplying;

    [ObservableProperty]
    private bool _updateProgressIndeterminate = true;

    [ObservableProperty]
    private double _updateProgressValue;

    public bool CanCheckUpdate => !IsUpdateChecking && !IsUpdateDownloading && !IsUpdateApplying;

    public bool CanApplyUpdate => HasAvailableUpdate && !IsUpdateChecking && !IsUpdateDownloading && !IsUpdateApplying;

    public bool ShowUpdateProgressBar => IsUpdateChecking || IsUpdateDownloading || IsUpdateApplying;

    partial void OnSelectedUpdateIntervalIndexChanged(int value)
    {
        if (_loadingUpdateSettings || value < 0)
            return;
        var hours = ServerSettings.UpdateIntervalIndexToHours(value);
        if (Server.Settings.UpdateCheckIntervalHours == hours)
            return;
        _ = _host.UpdateSettingsAsync(s => s.UpdateCheckIntervalHours = hours);
        RefreshUpdateState(_host.Updater.Snapshot);
    }

    partial void OnAutoDownloadUpdatesChanged(bool value)
    {
        if (_loadingUpdateSettings)
            return;
        if (Server.Settings.AutoDownloadUpdates == value)
            return;
        _ = _host.UpdateSettingsAsync(s => s.AutoDownloadUpdates = value);
    }

    partial void OnDisableUpdateMirrorChanged(bool value)
    {
        if (_loadingUpdateSettings)
            return;
        if (Server.Settings.DisableUpdateMirror == value)
            return;
        _ = _host.UpdateSettingsAsync(s => s.DisableUpdateMirror = value);
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (!CanCheckUpdate)
            return;
        if (Avalonia.Application.Current is App app)
            await app.ManualCheckAndUpdateAsync();
        else
            await _host.Updater.CheckWithCompanionAsync(manual: true);
    }

    [RelayCommand]
    private void CancelUpdate() => _host.Updater.CancelDownload();

    private void OnUpdateStateChanged(DesktopUpdateSnapshot snapshot) => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed)
            RefreshUpdateState(snapshot);
    });

    private void RefreshUpdateState(DesktopUpdateSnapshot snapshot)
    {
        IsUpdateChecking = snapshot.IsChecking;
        IsUpdateDownloading = snapshot.IsDownloading;
        IsUpdateApplying = snapshot.IsApplying;
        HasAvailableUpdate = snapshot.Available is not null;
        UpdateStatusIsError = snapshot.State == DesktopUpdateState.Error;

        if (snapshot.Available is { } available)
        {
            UpdateBadgeText = snapshot.IsReadyToInstall
                ? Localizer.Get(LocKeys.Main_UpdateBadgeReady, available.Manifest.DisplayVersion)
                : Localizer.Get(LocKeys.Main_UpdateBadgeAvailable, available.Manifest.DisplayVersion);
            ApplyUpdateButtonText = snapshot.IsReadyToInstall
                ? Localizer.Get(LocKeys.Update_InstallNowWithVersion, available.Manifest.DisplayVersion)
                : Localizer.Get(LocKeys.Update_ApplyWithVersion, available.Manifest.DisplayVersion);
            UpdateNotesText = available.Manifest.Notes ?? "";
        }
        else
        {
            UpdateBadgeText = "";
            ApplyUpdateButtonText = Localizer.Get(LocKeys.About_ApplyBtn);
            UpdateNotesText = "";
        }

        if (snapshot.IsApplying)
        {
            UpdateProgressIndeterminate = true;
            var ver = snapshot.StagedUpdate?.DisplayVersion ?? snapshot.Available?.Manifest.DisplayVersion ?? "";
            UpdateStatusText = Localizer.Get(LocKeys.Update_ApplyingStatus, ver);
            return;
        }

        if (snapshot.IsDownloading)
        {
            var progress = snapshot.DownloadProgress;
            if (progress is not null)
            {
                var sourceLabel = AppLocalization.SourceDisplayName(progress.SourceName);
                if (progress.TotalBytes is > 0)
                {
                    UpdateProgressIndeterminate = false;
                    UpdateProgressValue = Math.Clamp((double)progress.ReceivedBytes / progress.TotalBytes.Value, 0, 1);
                    var pct = (int)Math.Round(UpdateProgressValue * 100);
                    UpdateStatusText = Localizer.Get(LocKeys.About_DownloadingPct, sourceLabel, pct, progress.ReceivedBytes / (1024.0 * 1024.0), progress.TotalBytes.Value / (1024.0 * 1024.0));
                }
                else
                {
                    UpdateProgressIndeterminate = true;
                    UpdateStatusText = Localizer.Get(LocKeys.About_DownloadingSize, sourceLabel, progress.ReceivedBytes / (1024.0 * 1024.0));
                }
            }
            else
            {
                UpdateProgressIndeterminate = true;
                UpdateStatusText = Localizer.Get(LocKeys.About_DownloadingSelect);
            }
            return;
        }

        if (snapshot.IsChecking)
        {
            UpdateProgressIndeterminate = true;
            UpdateStatusText = Localizer.Get(LocKeys.About_Checking);
            return;
        }

        if (snapshot.State == DesktopUpdateState.Error)
        {
            UpdateStatusText = FormatErrorStatus(snapshot);
            return;
        }

        if (snapshot.IsReadyToInstall && snapshot.StagedUpdate is { } staged)
        {
            if (!snapshot.AutoDownloadEnabled)
            {
                UpdateStatusText = Localizer.Get(LocKeys.Update_ReadyManualHint, staged.DisplayVersion);
            }
            else if (snapshot.DeferredReason != AutoUpdateBlockReason.None
                && AppLocalization.AutoUpdateBlockReasonLabel(snapshot.DeferredReason) is { Length: > 0 } reasonLabel)
            {
                UpdateStatusText = Localizer.Get(LocKeys.Update_ReadyDeferredHint, staged.DisplayVersion, reasonLabel);
            }
            else
            {
                UpdateStatusText = Localizer.Get(LocKeys.Update_ReadyAutoHint, staged.DisplayVersion);
            }
            return;
        }

        if (snapshot.Available is { } ready)
        {
            var sourceLabel = AppLocalization.SourceDisplayName(ready.ManifestSource.Name);
            var sizeText = ready.Manifest.Size > 0 ? Localizer.Get(LocKeys.Update_SizeSuffix, ready.Manifest.Size / (1024.0 * 1024.0)) : "";
            UpdateStatusText = AppVersion.IsDev
                ? Localizer.Get(LocKeys.Update_DevFound, ready.Manifest.DisplayVersion, sourceLabel, sizeText)
                : Localizer.Get(LocKeys.Update_ReleaseFound, ready.Manifest.DisplayVersion, AppVersion.DisplayText, sourceLabel, sizeText);
            return;
        }

        if (snapshot.State == DesktopUpdateState.UpToDate)
        {
            var apkNote = FormatCompanionNote(snapshot.LastCompanionSync);
            var checkedSuffix = snapshot.LastCheckedAt is { } checkedAt
                ? Localizer.Get(LocKeys.Update_LastCheckedSuffix, $"{checkedAt.ToLocalTime():HH:mm:ss}")
                : "";
            UpdateStatusText = (string.IsNullOrEmpty(apkNote)
                ? Localizer.Get(LocKeys.Update_AlreadyLatestSimple, AppVersion.DisplayText)
                : Localizer.Get(LocKeys.Update_AlreadyLatest, AppVersion.DisplayText, apkNote)) + checkedSuffix;
            return;
        }

        UpdateStatusText = AppVersion.IsDev
            ? Localizer.Get(LocKeys.Main_UpdateIdleDev)
            : Localizer.Get(LocKeys.Main_UpdateIdleRelease, FormatUpdateIntervalLabel(Server.Settings.UpdateCheckIntervalHours));
    }

    public static string FormatErrorStatus(DesktopUpdateSnapshot snapshot)
    {
        if (snapshot.LastErrorKind == DesktopUpdateErrorKind.Download)
            return Localizer.Get(LocKeys.About_UpdateFailed, snapshot.LastError ?? "");

        var apkNote = FormatCompanionNote(snapshot.LastCompanionSync);
        return !string.IsNullOrEmpty(apkNote)
            ? Localizer.Get(LocKeys.Update_DesktopCheckFailedWithApk, snapshot.LastError ?? "", apkNote)
            : Localizer.Get(LocKeys.About_CheckFailed, snapshot.LastError ?? "");
    }

    private static string FormatCompanionNote(CompanionSyncResult? companion) => companion switch
    {
        { Downloaded: true } => Localizer.Get(LocKeys.Update_CompanionUpdated, companion.Release.VersionName),
        { Release: var rel } => Localizer.Get(LocKeys.Update_CompanionUpToDate, rel.VersionName),
        _ => "",
    };

    private static IReadOnlyList<string> BuildUpdateIntervalOptions() =>
    [
        Localizer.Get(LocKeys.Settings_UpdateEvery6Hours),
        Localizer.Get(LocKeys.Settings_UpdateDaily),
        Localizer.Get(LocKeys.Settings_UpdateWeekly),
        Localizer.Get(LocKeys.Settings_UpdateNever),
    ];

    private static string FormatUpdateIntervalLabel(int hours) => ServerSettings.NormalizeUpdateCheckIntervalHours(hours) switch
    {
        6 => Localizer.Get(LocKeys.Settings_UpdateEvery6Hours),
        24 => Localizer.Get(LocKeys.Settings_UpdateDaily),
        168 => Localizer.Get(LocKeys.Settings_UpdateWeekly),
        _ => Localizer.Get(LocKeys.Settings_UpdateNever),
    };

    partial void OnAutoStartEnabledChanged(bool value)
    {
        if (!_loadingAutoStart)
            _ = SetAutoStartAsync(value);
    }

    partial void OnServerEnabledChanged(bool value)
    {
        if (!_loadingServerEnabled)
            _ = SetServerEnabledAsync(value);
    }

    private async Task SetServerEnabledAsync(bool value)
    {
        ServerToggleBusy = true;
        try
        {
            await _host.SetServerEnabledAsync(value);
            SystemMessage = value
                ? Localizer.Get(LocKeys.Settings_ServerEnabledMsg, Server.Port)
                : Localizer.Get(LocKeys.Settings_ServerDisabledMsg);
            await RefreshStatusAsync();
        }
        catch (Exception ex)
        {
            SystemMessage = Localizer.Get(LocKeys.Settings_ServerToggleFailed, ex.Message);
            _loadingServerEnabled = true;
            ServerEnabled = Server.Settings.ServerEnabled;
            _loadingServerEnabled = false;
        }
        finally
        {
            ServerToggleBusy = false;
        }
    }

    // schtasks runs off the UI thread: a blocking wait there pumps messages, so a queued tray
    // click could re-enter the window creation and open another management window.
    private async Task SetAutoStartAsync(bool value)
    {
        AutoStartBusy = true;
        var error = await _host.SetAutoStartAsync(value);
        SystemMessage = error is null
            ? value ? Localizer.Get(LocKeys.Settings_AutoStartOn) : Localizer.Get(LocKeys.Settings_AutoStartOff)
            : Localizer.Get(LocKeys.Settings_AutoStartFailed, error);
        await LoadAutoStartAsync();
    }

    private async Task LoadAutoStartAsync(bool reportInitializationError = false)
    {
        var error = await _host.AutoStartInitialization;
        if (reportInitializationError && error is not null)
            SystemMessage = Localizer.Get(LocKeys.Settings_AutoStartInitFailed, error);
        var enabled = await Task.Run(AutoStart.IsEnabled);
        _loadingAutoStart = true;
        AutoStartEnabled = enabled;
        _loadingAutoStart = false;
        AutoStartBusy = false;
    }

    [RelayCommand]
    private void AllowFirewall()
    {
        _host.EnsureFirewall();
        RefreshFirewall();
    }

    private void RefreshFirewall()
    {
        var state = _host.Firewall.Status;
        FirewallBusy = state.State is "checking" or "repairing" or "awaiting_user";
        FirewallText = state.State switch
        {
            "ready" => Localizer.Get(LocKeys.Firewall_Ready, state.Port),
            "checking" => Localizer.Get(LocKeys.Firewall_Checking),
            "repairing" => Localizer.Get(LocKeys.Firewall_Repairing),
            "awaiting_user" => Localizer.Get(LocKeys.Firewall_AwaitingUser),
            "repair_needed" => Localizer.Get(LocKeys.Firewall_RepairNeeded, state.Port),
            "blocked" => Localizer.Get(LocKeys.Firewall_Blocked, state.Error),
            "error" or "cancelled" => Localizer.Get(LocKeys.Firewall_Error, state.Error),
            _ => Localizer.Get(LocKeys.Firewall_WaitingServer),
        };
    }

    public string DefaultCacheDirectory => _host.Paths.DefaultCacheDirectory;

    private void LoadSettings(ServerSettings settings)
    {
        _loadingServerEnabled = true;
        ServerEnabled = settings.ServerEnabled;
        _loadingServerEnabled = false;
        _loadingPhoneSyncEnabled = true;
        PhoneSyncEnabled = settings.PhoneSyncEnabled;
        _loadingPhoneSyncEnabled = false;
        _loadingLanguage = true;
        SelectedLanguageIndex = AppLocalization.LanguageCodeToIndex(settings.Language);
        _loadingLanguage = false;
        _loadingTheme = true;
        SelectedThemeIndex = AppTheme.ThemeCodeToIndex(settings.Theme);
        _loadingTheme = false;
        _loadingUpdateSettings = true;
        SelectedUpdateIntervalIndex = ServerSettings.UpdateIntervalHoursToIndex(settings.UpdateCheckIntervalHours);
        AutoDownloadUpdates = settings.AutoDownloadUpdates;
        DisableUpdateMirror = settings.DisableUpdateMirror;
        _loadingUpdateSettings = false;
        OnPropertyChanged(nameof(UpdateChannelHintText));
        PhotoRoot = settings.PhotoRoot;
        CacheDirectory = settings.CacheDirectory;
        Port = settings.Port > 0 ? settings.Port.ToString() : "";
        LanHost = settings.LanHost;
        PublicHost = settings.PublicHost;
        PublicPort = settings.PublicPort > 0 ? settings.PublicPort.ToString() : "";
        ServerName = settings.ServerName;
        SyncPhoneDeviceFolderEditors(Server.Devices.List(), overwriteDrafts: true);
        UpdateDefaultLanHostHint();
    }

    private void UpdateDefaultLanHostHint()
    {
        var detected = PairingService.DetectLanIps();
        DefaultLanHostHint = detected.Count > 0
            ? Localizer.Get(LocKeys.Settings_LanHostDetected, string.Join(AppLocalization.CommaSeparator, detected))
            : Localizer.Get(LocKeys.Settings_LanHostDefault);
    }

    public void RefreshSyncStatus()
    {
        if (_disposed)
            return;

        var statuses = Server.Sync.GetStatuses();
        var meshActiveSyncs = Server.MeshSync.GetActiveSyncs();
        var activeSessions = SyncStatusFormatter.BuildActiveSessions(statuses, meshActiveSyncs);

        ActiveSyncItems.Clear();
        foreach (var session in activeSessions)
            ActiveSyncItems.Add(session);
        OnPropertyChanged(nameof(HasActiveSync));
        OnPropertyChanged(nameof(ActiveSyncBadgeText));

        var phones = Server.Devices.List().Where(d => d.Role != "server" && d.Role != "viewer").ToList();
        var peers = Server.Mesh.ListPeers();
        var phoneIds = phones.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var phoneStatuses = statuses.Where(s => phoneIds.Contains(s.DeviceId) || s.Active).ToList();
        var activePhone = phoneStatuses.FirstOrDefault(s => s.Active);
        var latestPhoneError = phoneStatuses.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.Error));
        var latestPhoneCompleted = phoneStatuses.FirstOrDefault(s => s.LastCompletedAt is not null);
        var showLatestPhoneError = latestPhoneError is not null
                                   && (latestPhoneCompleted is null || latestPhoneError.UpdatedAt >= latestPhoneCompleted.UpdatedAt);

        // Phone-specific card header summary.
        if (activePhone is not null)
        {
            var catLabel = AppLocalization.CategoryLabel(activePhone.Category ?? SyncCategory.Photos);
            var dirLabel = SyncStatusFormatter.FormatDirectionOrPhase(activePhone.Direction, activePhone.Phase);
            var detail = activePhone.Total > 0
                ? $"{dirLabel} · {activePhone.Done}/{activePhone.Total}" + (string.IsNullOrEmpty(activePhone.CurrentFile) ? "" : $" · {activePhone.CurrentFile}")
                : (string.IsNullOrEmpty(activePhone.CurrentFile) ? dirLabel : $"{dirLabel} · {activePhone.CurrentFile}");
            PhoneSyncSummaryText = Localizer.Get(LocKeys.Sync_ActiveSummary, activePhone.DeviceName, catLabel, detail);
            PhoneSyncSummaryIsError = false;
        }
        else if (!Server.Settings.PhoneSyncEnabled)
        {
            PhoneSyncSummaryText = Localizer.Get(LocKeys.Sync_PhoneDisabledSummary);
            PhoneSyncSummaryIsError = false;
        }
        else if (showLatestPhoneError && latestPhoneError is { Error: { Length: > 0 } phoneErr })
        {
            PhoneSyncSummaryText = Localizer.Get(LocKeys.Sync_ErrorSummary, latestPhoneError.DeviceName, phoneErr);
            PhoneSyncSummaryIsError = true;
        }
        else if (phones.Count == 0)
        {
            PhoneSyncSummaryText = "";
            PhoneSyncSummaryIsError = false;
        }
        else
        {
            PhoneSyncSummaryIsError = false;
            var configuredPhoneCount = phones.Count(p =>
                Server.Sync.ResolveDirectory(p.Id, p.Name, SyncCategory.Photos, createFallbackIfRootExists: false) is not null
                || Server.Sync.ResolveDirectory(p.Id, p.Name, SyncCategory.Screenshots, createFallbackIfRootExists: false) is not null);
            if (latestPhoneCompleted is { LastCompletedAt: { } completed })
                PhoneSyncSummaryText = Localizer.Get(LocKeys.Sync_RowLastSync, $"{completed:MM-dd HH:mm}", latestPhoneCompleted.LastSummary);
            else if (configuredPhoneCount == 0)
                PhoneSyncSummaryText = Localizer.Get(LocKeys.Sync_NoneConfiguredSummary, phones.Count);
            else
                PhoneSyncSummaryText = Localizer.Get(LocKeys.Sync_ReadySummary, configuredPhoneCount);
        }

        // Unified active sync state (Status card + Sync tab progress).
        if (activeSessions.Count > 0)
        {
            var primary = activeSessions[0];
            SyncActive = true;
            SyncIndeterminate = primary.IsIndeterminate;
            SyncProgressMax = primary.ProgressMax;
            SyncProgressValue = primary.ProgressValue;
            SyncText = SyncStatusFormatter.FormatStatusCardActiveText(activeSessions);
            SyncIdleSummaryText = "";
            return;
        }

        SyncActive = false;
        SyncIndeterminate = false;
        SyncProgressMax = 1;
        SyncProgressValue = 0;

        var overview = Localizer.Get(LocKeys.Sync_IdleOverview, peers.Count, phones.Count);
        var latestMeshErrorPeer = peers.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.LastError));
        var latestMeshCompletedPeer = peers
            .Where(p => p.LastSyncedAt is not null)
            .OrderByDescending(p => p.LastSyncedAt)
            .FirstOrDefault();

        if (!Server.Settings.PhoneSyncEnabled && peers.Count == 0)
        {
            SyncText = Localizer.Get(LocKeys.Sync_PhoneDisabledMain);
            SyncIdleSummaryText = overview;
            return;
        }

        if (showLatestPhoneError && latestPhoneError is { Error: { Length: > 0 } err })
        {
            SyncText = Localizer.Get(LocKeys.Sync_ErrorMain, latestPhoneError.DeviceName, err);
            SyncIdleSummaryText = $"{overview} · {SyncText}";
        }
        else if (latestMeshErrorPeer is { LastError: { Length: > 0 } meshErr })
        {
            SyncText = Localizer.Get(LocKeys.Sync_MeshIdleError, latestMeshErrorPeer.Name, meshErr);
            SyncIdleSummaryText = $"{overview} · {SyncText}";
        }
        else if (latestPhoneCompleted is { LastCompletedAt: { } completed }
                 && (latestMeshCompletedPeer?.LastSyncedAt is null || completed >= latestMeshCompletedPeer.LastSyncedAt.Value))
        {
            SyncText = Localizer.Get(LocKeys.Sync_IdleCompleted, latestPhoneCompleted.DeviceName, $"{completed:MM-dd HH:mm:ss}", latestPhoneCompleted.LastSummary);
            SyncIdleSummaryText = $"{overview} · {Localizer.Get(LocKeys.Sync_RowLastSync, $"{completed:MM-dd HH:mm}", $"{latestPhoneCompleted.DeviceName} ({latestPhoneCompleted.LastSummary})")}";
        }
        else if (latestMeshCompletedPeer is { LastSyncedAt: { } meshTs })
        {
            SyncText = Localizer.Get(LocKeys.Sync_MeshIdleCompleted, latestMeshCompletedPeer.Name, $"{meshTs:MM-dd HH:mm:ss}", latestMeshCompletedPeer.LastSyncSummary);
            SyncIdleSummaryText = $"{overview} · {SyncText}";
        }
        else if (!Server.Settings.PhoneSyncEnabled)
        {
            SyncText = Localizer.Get(LocKeys.Sync_PhoneDisabledMain);
            SyncIdleSummaryText = overview;
        }
        else if (phones.Count == 0)
        {
            SyncText = Localizer.Get(LocKeys.Sync_NoPhonesMain);
            SyncIdleSummaryText = overview;
        }
        else
        {
            var configuredPhoneCount = phones.Count(p =>
                Server.Sync.ResolveDirectory(p.Id, p.Name, SyncCategory.Photos, createFallbackIfRootExists: false) is not null
                || Server.Sync.ResolveDirectory(p.Id, p.Name, SyncCategory.Screenshots, createFallbackIfRootExists: false) is not null);
            SyncText = configuredPhoneCount == 0
                ? Localizer.Get(LocKeys.Sync_NoneConfiguredMain)
                : Localizer.Get(LocKeys.Sync_ReadyMain);
            SyncIdleSummaryText = overview;
        }
    }

    private static bool TryEnsureDirectory(string path, out string error)
    {
        error = "";
        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                error = Localizer.Get(LocKeys.Sync_NeedAbsPath);
                return false;
            }

            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                error = Localizer.Get(LocKeys.Sync_DriveNotFound, root ?? "");
                return false;
            }

            Directory.CreateDirectory(full);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private bool _refreshing;
    private long? _windowsClientVersion;
    private bool _windowsClientChecked;

    private async Task RefreshStatusSafeAsync()
    {
        try
        {
            await RefreshStatusAsync();
        }
        catch
        {
            // Periodic status poll; ignore transient shutdown or IO errors.
        }
    }

    /// <summary>
    /// Reads the status off the UI thread: it queries the index and checks files, which can take
    /// seconds on a cold disk and would leave the window and tray icon unresponsive meanwhile.
    /// </summary>
    public async Task RefreshStatusAsync()
    {
        if (_disposed)
            return;
        RefreshFirewall();
        if (_refreshing)
            return;
        _refreshing = true;
        ServerStatus status;
        try
        {
            var server = Server;
            status = await Task.Run(server.GetStatus);
            if (!status.GenerationPaused && _host.Governor.AllowedParallelism(1) > 0)
            {
                var windowsRelease = await Task.Run(server.WindowsClient.Current);
                _windowsClientChecked = true;
                _windowsClientVersion = windowsRelease?.Release.VersionCode;
            }
        }
        finally
        {
            _refreshing = false;
        }

        if (_disposed)
            return;

        var addressParts = new List<string>();
        if (status.LanHosts is { Count: > 0 } lanHosts)
            addressParts.Add(Localizer.Get(LocKeys.Main_LanPrefix, string.Join(AppLocalization.CommaSeparator, lanHosts)));
        if (status.PublicHost is { Length: > 0 } publicHost)
            addressParts.Add(Localizer.Get(LocKeys.Main_PublicPrefix, publicHost));
        EndpointText = !status.ServerEnabled
            ? Localizer.Get(LocKeys.Main_EndpointDisabled)
            : status.Listening
                ? Localizer.Get(LocKeys.Main_EndpointRunning, status.Port) + (addressParts.Count > 0 ? $"{Environment.NewLine}{string.Join(" · ", addressParts)}" : "")
                : Localizer.Get(LocKeys.Main_EndpointNotRunning, status.Port, status.ListenError);
        if (!_loadingServerEnabled && !ServerToggleBusy && ServerEnabled != status.ServerEnabled)
        {
            _loadingServerEnabled = true;
            ServerEnabled = status.ServerEnabled;
            _loadingServerEnabled = false;
        }
        FingerprintText = Server.CertificateFingerprint;
        LibraryText = Localizer.Get(LocKeys.Main_LibrarySummary, status.PhotoCount, status.VideoCount, status.FolderCount);
        ScanText = status.Scanning
            ? Localizer.Get(LocKeys.Main_ScanScanning, status.ScanInspected, status.ScanToInspect)
            : status.LastScanError is { Length: > 0 } error
                ? Localizer.Get(LocKeys.Main_ScanError, error)
                : status.LastScanFinished is { } finished
                    ? Localizer.Get(LocKeys.Main_ScanUpToDate, $"{finished:MM-dd HH:mm:ss}")
                    : Localizer.Get(LocKeys.Main_ScanWaiting);
        AppText = status.OfferedAppVersion is { } version
            ? Localizer.Get(LocKeys.Main_AppMobileCached, version)
            : _host.Updater.CompanionApk.IsSyncing
                ? Localizer.Get(LocKeys.Main_AppMobileSyncing)
                : Localizer.Get(LocKeys.Main_AppMobileMissing, _host.Paths.AndroidDirectory);
        var activity = status.GenerationPaused ? Localizer.Get(LocKeys.Main_ManualPaused) : _host.Governor.Describe();
        var backgroundPaused = status.GenerationPaused || _host.Governor.AllowedParallelism(1) == 0;
        var windowsAppText = !_windowsClientChecked
            ? Localizer.Get(LocKeys.Main_AppWinWaiting)
            : _windowsClientVersion is { } pcVersion
                ? Localizer.Get(LocKeys.Main_AppWinReady, pcVersion)
                : Localizer.Get(LocKeys.Main_AppWinMissing, _host.Paths.WindowsDirectory);
        AppText += Environment.NewLine + windowsAppText;
        if (backgroundPaused)
        {
            LibraryText += Localizer.Get(LocKeys.Main_LibraryPausedSuffix);
            if (status.LastScanFinished is null)
                ScanText = Localizer.Get(LocKeys.Main_ScanWaitingPaused, activity);
        }
        ImagesText = status.ImagesPending > 0
            ? Localizer.Get(LocKeys.Main_ImagesPending, status.ImagesPending, status.ImagesGenerated, status.ImagesFailed, status.ImageWorkers, activity)
            : backgroundPaused ? Localizer.Get(LocKeys.Main_ImagesPaused, activity)
            : Localizer.Get(LocKeys.Main_ImagesDone, status.ImagesGenerated, status.ImagesFailed);
        ContentText = !status.ContentAvailable
            ? Localizer.Get(LocKeys.Main_ContentUnavailable)
            : status.ContentPending > 0
                ? Localizer.Get(LocKeys.Main_ContentPending, status.ContentPending, status.ContentIndexed, status.ContentDevice is { Length: > 0 } device ? device : Localizer.Get(LocKeys.Main_Waiting), activity)
                : backgroundPaused ? Localizer.Get(LocKeys.Main_ContentPaused, activity)
                : Localizer.Get(LocKeys.Main_ContentDone, status.ContentIndexed);
        PeopleText = !status.PeopleAvailable
            ? Localizer.Get(LocKeys.Main_PeopleUnavailable)
            : Localizer.Get(
                LocKeys.Main_PeopleSummary,
                status.FacesPending > 0 ? Localizer.Get(LocKeys.Main_PeoplePendingPart, status.FacesPending, status.FaceDevice is { Length: > 0 } faceDevice ? faceDevice : Localizer.Get(LocKeys.Main_Waiting), activity) : "",
                status.FaceCount,
                status.PeopleCount,
                status.FaceGroupCount,
                status.FacesGrouping ? Localizer.Get(LocKeys.Main_PeopleGroupingSuffix) : "");
        var models = _host.Models;
        var missing = !status.ContentAvailable || !status.PeopleAvailable;
        ModelsVisible = missing || models.Running || models.Message.Length > 0;
        ModelsButtonVisible = missing || models.Running;
        ModelsButtonText = models.Running ? Localizer.Get(LocKeys.Common_Cancel) : Localizer.Get(LocKeys.Main_InstallModels);
        ModelsText = models.Running || models.Message.Length > 0
            ? models.Message
            : Localizer.Get(LocKeys.Main_ModelsHint);
    }

    /// <summary>Installs the missing models, or cancels a running install.</summary>
    [RelayCommand]
    private async Task InstallModelsAsync()
    {
        if (_host.Models.Running)
            _host.Models.Cancel();
        else
            _host.Models.Start();
        await RefreshStatusAsync();
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        var rawRoot = PhotoRoot.Trim();
        var root = ServerSettings.NormalizePhotoRoot(rawRoot);
        var cacheDirectory = CacheDirectory.Trim();
        var lanHost = LanHost.Trim();
        var publicHost = PublicHost.Trim();
        var serverName = ServerName.Trim();

        if (!TryParsePort(Port, out var port) || !TryParsePort(PublicPort, out var publicPort))
        {
            SettingsMessage = Localizer.Get(LocKeys.Settings_InvalidPort);
            return;
        }

        if (!PairingService.TryValidateConfiguredLanHosts(lanHost, out var lanError))
        {
            SettingsMessage = lanError;
            return;
        }

        if (rawRoot.Length > 0 && root.Length == 0)
        {
            SettingsMessage = Localizer.Get(LocKeys.Settings_InvalidPhotoRoot);
            return;
        }

        foreach (var editor in PhoneSyncDeviceFolders)
        {
            var devPhotos = editor.PhotosDirectory.Trim();
            if (devPhotos.Length > 0 && !TryEnsureDirectory(devPhotos, out var devPhotosError))
            {
                SettingsMessage = Localizer.Get(LocKeys.Sync_PhoneDeviceDirInvalid, editor.DeviceName, Localizer.Get(LocKeys.Sync_CatPhotos), devPhotosError);
                return;
            }
            var devShots = editor.ScreenshotsDirectory.Trim();
            if (devShots.Length > 0 && !TryEnsureDirectory(devShots, out var devShotsError))
            {
                SettingsMessage = Localizer.Get(LocKeys.Sync_PhoneDeviceDirInvalid, editor.DeviceName, Localizer.Get(LocKeys.Sync_CatScreenshots), devShotsError);
                return;
            }
        }

        try
        {
            var folders = PhoneSyncDeviceFolders.Select(e => (e.DeviceId, e.PhotosDirectory, e.ScreenshotsDirectory)).ToArray();
            await _host.UpdateSettingsAsync(settings =>
            {
                settings.PhotoRoot = root;
                settings.CacheDirectory = cacheDirectory;
                settings.LanHost = lanHost;
                settings.PublicHost = publicHost;
                settings.ServerName = serverName;
                settings.Port = port;
                settings.PublicPort = publicPort;
                foreach (var (id, photos, screenshots) in folders)
                    settings.SetDevicePhoneSyncFolders(id, photos, screenshots);
            });
            LoadSettings(Server.Settings);
            PhotoRootMessage = "";
            PhotoRootMessageIsError = false;
            RefreshPairedDevices();
            RefreshSyncStatus();
            await RefreshStatusAsync();
            SettingsMessage = Localizer.Get(LocKeys.Settings_SavedAt, $"{DateTime.Now:HH:mm:ss}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && root.Length > 0 && !Directory.Exists(root))
        {
            SettingsMessage = Localizer.Get(LocKeys.Settings_RootCreationFailed);
        }
        catch (Exception ex)
        {
            var detail = ErrorDiagnostics.Format(summary: ex.Message, operation: "保存设置", error: ex);
            SettingsMessage = Localizer.Get(LocKeys.Sync_SaveFailed, detail);
        }
    }

    private static bool TryParsePort(string text, out int port)
    {
        port = 0;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        return int.TryParse(text.Trim(), out port) && port is > 0 and < 65536;
    }

    private void OnServerSettingsChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
                return;
            // Refresh only changed paths so an immediate save leaves unrelated drafts intact.
            var previous = _lastSettings;
            var current = _lastSettings = Server.Settings;
            if (current.PhotoRoot != previous.PhotoRoot
                && string.Equals(PhotoRoot.Trim(), previous.PhotoRoot.Trim(), StringComparison.Ordinal))
                PhotoRoot = current.PhotoRoot;
            if (current.CacheDirectory != previous.CacheDirectory)
                CacheDirectory = current.CacheDirectory;
            static (string, string, string) Paths(DeviceSyncConfig c) => (c.DeviceId, c.PhotosDirectory, c.ScreenshotsDirectory);
            if (!current.DeviceSyncFolders.Select(Paths).SequenceEqual(previous.DeviceSyncFolders.Select(Paths)))
                SyncPhoneDeviceFolderEditors(Server.Devices.List(), overwriteDrafts: true);
            _loadingPhoneSyncEnabled = true;
            PhoneSyncEnabled = Server.Settings.PhoneSyncEnabled;
            _loadingPhoneSyncEnabled = false;
            _loadingLanguage = true;
            SelectedLanguageIndex = AppLocalization.LanguageCodeToIndex(Server.Settings.Language);
            _loadingLanguage = false;
            _loadingTheme = true;
            SelectedThemeIndex = AppTheme.ThemeCodeToIndex(Server.Settings.Theme);
            _loadingTheme = false;
            _loadingUpdateSettings = true;
            SelectedUpdateIntervalIndex = ServerSettings.UpdateIntervalHoursToIndex(Server.Settings.UpdateCheckIntervalHours);
            AutoDownloadUpdates = Server.Settings.AutoDownloadUpdates;
            DisableUpdateMirror = Server.Settings.DisableUpdateMirror;
            _loadingUpdateSettings = false;
            OnPropertyChanged(nameof(UpdateChannelHintText));
            RefreshUpdateState(_host.Updater.Snapshot);
            RefreshPairedDevices();
            RefreshSyncStatus();
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        Server.Devices.Changed -= OnDevicesOrMeshChanged;
        Server.Mesh.Changed -= OnDevicesOrMeshChanged;
        Server.MeshSync.Changed -= OnDevicesOrMeshChanged;
        Server.Sync.StatusChanged -= OnSyncStatusChanged;
        Server.SettingsChanged -= OnServerSettingsChanged;
        _host.Preferences.StorageChanged -= OnPreferencesStorageChanged;
        _host.Preferences.RoamingSettingsReloaded -= OnPreferencesRoamingReloaded;
        _host.Updater.StateChanged -= OnUpdateStateChanged;
        Localizer.LanguageChanged -= OnLanguageChanged;
        AppTheme.ThemeChanged -= OnThemeChanged;
    }
}

public sealed partial class DevicePhoneSyncFolderEditor : ObservableObject
{
    public DevicePhoneSyncFolderEditor(
        string deviceId,
        string deviceName,
        string photosDirectory,
        string screenshotsDirectory)
    {
        DeviceId = deviceId;
        _deviceName = deviceName;
        _photosDirectory = photosDirectory;
        _screenshotsDirectory = screenshotsDirectory;
    }

    public string DeviceId { get; }

    [ObservableProperty]
    private string _deviceName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPhotosDirectory))]
    [NotifyPropertyChangedFor(nameof(HasConfiguredFolders))]
    [NotifyPropertyChangedFor(nameof(BadgeText))]
    private string _photosDirectory;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScreenshotsDirectory))]
    [NotifyPropertyChangedFor(nameof(HasConfiguredFolders))]
    [NotifyPropertyChangedFor(nameof(BadgeText))]
    private string _screenshotsDirectory;

    public bool HasPhotosDirectory => !string.IsNullOrWhiteSpace(PhotosDirectory);

    public bool HasScreenshotsDirectory => !string.IsNullOrWhiteSpace(ScreenshotsDirectory);

    public bool HasConfiguredFolders => HasPhotosDirectory || HasScreenshotsDirectory;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSyncStatusText))]
    private string _syncStatusText = "";

    [ObservableProperty]
    private bool _syncStatusIsError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSyncStateBadge))]
    private string _syncStateBadgeText = "";

    [ObservableProperty]
    private bool _isSyncBadgeSuccess;

    [ObservableProperty]
    private bool _isSyncBadgeInfo;

    [ObservableProperty]
    private bool _isSyncBadgeError;

    public bool HasSyncStatusText => !string.IsNullOrWhiteSpace(SyncStatusText);

    public bool HasSyncStateBadge => !string.IsNullOrWhiteSpace(SyncStateBadgeText);

    public void UpdateSyncState(string statusText, bool isError, string stateBadge, bool badgeSuccess, bool badgeInfo, bool badgeError)
    {
        SyncStatusText = statusText;
        SyncStatusIsError = isError;
        SyncStateBadgeText = stateBadge;
        IsSyncBadgeSuccess = badgeSuccess;
        IsSyncBadgeInfo = badgeInfo;
        IsSyncBadgeError = badgeError;
    }

    public string BadgeText => (HasPhotosDirectory, HasScreenshotsDirectory) switch
    {
        (true, true) => Localizer.Get(LocKeys.Settings_DeviceBadgeBoth),
        (true, false) => Localizer.Get(LocKeys.Settings_DeviceBadgePhotosOnly),
        (false, true) => Localizer.Get(LocKeys.Settings_DeviceBadgeScreenshotsOnly),
        (false, false) => Localizer.Get(LocKeys.Settings_DeviceBadgeUnset),
    };

    public void RefreshLanguage() => OnPropertyChanged(nameof(BadgeText));

    [RelayCommand]
    private void ClearPhotos() => PhotosDirectory = "";

    [RelayCommand]
    private void ClearScreenshots() => ScreenshotsDirectory = "";

    [RelayCommand]
    private void ClearAll()
    {
        PhotosDirectory = "";
        ScreenshotsDirectory = "";
    }
}

public sealed record PairedDeviceItem(
    string Id,
    string Name,
    string RoleBadgeText,
    string MetaText,
    bool IsPhone,
    bool IsPcPeer,
    string StateBadgeText,
    bool IsBadgeSuccess,
    bool IsBadgeInfo,
    bool IsBadgeError,
    string StatusText,
    bool StatusIsError,
    string CustomFolderSummary)
{
    public bool HasStateBadge => !string.IsNullOrEmpty(StateBadgeText);
    public bool HasStatusText => !string.IsNullOrEmpty(StatusText);
    public bool HasCustomFolderOverride => !string.IsNullOrEmpty(CustomFolderSummary);
}
