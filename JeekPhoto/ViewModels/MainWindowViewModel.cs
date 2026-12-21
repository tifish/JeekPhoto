using System.Collections.ObjectModel;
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

namespace JeekPhoto.ViewModels;

public partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly AppHost _host;
    private readonly DispatcherTimer _timer;
    private bool _disposed;

    public MainWindowViewModel(AppHost host)
    {
        _host = host;
        _title = DebugInstanceContext.DecorateTitle(Localizer.Get(LocKeys.Main_WindowTitle));
        _languageOptions = AppLocalization.BuildLanguageOptions();
        LoadSettings(host.Server.Settings);
        _ = LoadAutoStartAsync(reportInitializationError: true);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => _ = RefreshStatusSafeAsync();
        _timer.Start();
        _ = RefreshStatusSafeAsync();
        RefreshDevices();
        RefreshMeshPeers();
        RefreshSyncStatus();
        host.Server.Devices.Changed += OnDevicesChanged;
        host.Server.Mesh.Changed += OnMeshChanged;
        host.Server.MeshSync.Changed += OnMeshChanged;
        host.Server.Sync.StatusChanged += OnSyncStatusChanged;
        host.Server.SettingsChanged += OnServerSettingsChanged;
        Localizer.LanguageChanged += OnLanguageChanged;
    }

    public ObservableCollection<DeviceRow> Devices { get; } = [];

    public ObservableCollection<MeshPeerRow> MeshPeers { get; } = [];

    public ObservableCollection<DeviceSyncRow> DeviceSyncRows { get; } = [];

    public ObservableCollection<DeviceSyncRow> ConfiguredSyncRows { get; } = [];

    public ObservableCollection<DeviceSyncRow> UnconfiguredSyncRows { get; } = [];

    private bool _userToggledUnconfigured;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnconfiguredToggleText))]
    private bool _isUnconfiguredExpanded;

    public bool HasConfiguredSyncRows => ConfiguredSyncRows.Count > 0;

    public bool HasUnconfiguredSyncRows => UnconfiguredSyncRows.Count > 0;

    public bool HasAnySyncPhones => ConfiguredSyncRows.Count > 0 || UnconfiguredSyncRows.Count > 0;

    public string UnconfiguredSectionTitle
    {
        get
        {
            var attempted = UnconfiguredSyncRows.Count(r => r.HasAttemptedSync);
            return attempted > 0
                ? Localizer.Get(LocKeys.Sync_UnconfiguredTitleAttempted, UnconfiguredSyncRows.Count, attempted)
                : Localizer.Get(LocKeys.Sync_UnconfiguredTitle, UnconfiguredSyncRows.Count);
        }
    }

    public string UnconfiguredToggleText => IsUnconfiguredExpanded
        ? Localizer.Get(LocKeys.Common_Collapse)
        : Localizer.Get(LocKeys.Sync_ExpandConfig);

    [RelayCommand]
    private void ToggleUnconfiguredExpanded()
    {
        _userToggledUnconfigured = true;
        IsUnconfiguredExpanded = !IsUnconfiguredExpanded;
    }

    private int _devicesRefreshPosted;
    private int _meshRefreshPosted;
    private int _syncStatusRefreshPosted;
    private bool _refreshingDevices;
    private bool _devicesRefreshQueued;
    private bool _refreshingMeshPeers;
    private bool _meshPeersRefreshQueued;

    internal bool IsRefreshingDevices => _refreshingDevices;

    internal bool IsRefreshingMeshPeers => _refreshingMeshPeers;

    private void OnDevicesChanged()
    {
        if (_disposed || Interlocked.Exchange(ref _devicesRefreshPosted, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _devicesRefreshPosted, 0);
            RefreshDevices();
        });
    }

    private void OnMeshChanged()
    {
        if (_disposed || Interlocked.Exchange(ref _meshRefreshPosted, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _meshRefreshPosted, 0);
            RefreshMeshPeers();
        });
    }

    private void OnSyncStatusChanged()
    {
        if (_disposed || Interlocked.Exchange(ref _syncStatusRefreshPosted, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _syncStatusRefreshPosted, 0);
            RefreshSyncStatus();
        });
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPcSyncSelected))]
    private bool _isPhoneSyncSelected = true;

    public bool IsPcSyncSelected => !IsPhoneSyncSelected;

    public string PhoneSyncTabLabel => ConfiguredSyncRows.Count > 0
        ? Localizer.Get(LocKeys.Sync_PhoneTabCount, ConfiguredSyncRows.Count)
        : Localizer.Get(LocKeys.Sync_PhoneTab);

    public string PcSyncTabLabel => MeshPeers.Count > 0
        ? Localizer.Get(LocKeys.Sync_PcTabCount, MeshPeers.Count)
        : Localizer.Get(LocKeys.Sync_PcTab);

    public bool HasMeshPeers => MeshPeers.Count > 0;

    [RelayCommand]
    private void SelectPhoneSync() => IsPhoneSyncSelected = true;

    [RelayCommand]
    private void SelectPcSync() => IsPhoneSyncSelected = false;

    [ObservableProperty]
    private string _peerPairingLink = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMeshMessage))]
    private string _meshMessage = "";

    public bool HasMeshMessage => !string.IsNullOrWhiteSpace(MeshMessage);

    [ObservableProperty]
    private bool _meshBusy;

    public void RefreshMeshPeers()
    {
        if (_disposed)
            return;
        if (_refreshingMeshPeers)
        {
            if (!_meshPeersRefreshQueued)
            {
                _meshPeersRefreshQueued = true;
                Dispatcher.UIThread.Post(() =>
                {
                    _meshPeersRefreshQueued = false;
                    RefreshMeshPeers();
                });
            }
            return;
        }

        _refreshingMeshPeers = true;
        try
        {
            MeshPeers.Clear();
            foreach (var peer in Server.Mesh.ListPeers())
            {
                var endpoints = peer.LanHosts.ToList();
                if (!string.IsNullOrWhiteSpace(peer.PublicHost))
                    endpoints.Add(peer.PublicHost);
                var sourceLabel = peer.Source == "direct"
                    ? Localizer.Get(LocKeys.RemoteSettings_DirectPair)
                    : string.IsNullOrEmpty(peer.IntroducedBy)
                        ? Localizer.Get(LocKeys.Sync_MeshAutoDiscovered)
                        : Localizer.Get(LocKeys.Sync_MeshIntroducedBy, peer.IntroducedBy);
                var hasError = peer.SyncEnabled && !string.IsNullOrWhiteSpace(peer.LastError);
                var statusLabel = !peer.SyncEnabled
                    ? Localizer.Get(LocKeys.Sync_MeshDisabled)
                    : hasError
                        ? Localizer.Get(LocKeys.Sync_MeshFailed, peer.LastError!)
                        : peer.LastSyncedAt is { } ts
                            ? Localizer.Get(LocKeys.Sync_MeshLastSynced, $"{ts:HH:mm:ss}", peer.LastSyncSummary)
                            : Localizer.Get(LocKeys.Sync_MeshEnabledWaiting);
                MeshPeers.Add(new MeshPeerRow(
                    peer.DeviceId,
                    peer.Name,
                    endpoints.Count > 0 ? string.Join(AppLocalization.ListSeparator, endpoints) : Localizer.Get(LocKeys.Sync_MeshNoEndpoints),
                    sourceLabel,
                    statusLabel,
                    peer.SyncEnabled,
                    hasError));
            }
            OnPropertyChanged(nameof(PcSyncTabLabel));
            OnPropertyChanged(nameof(HasMeshPeers));
        }
        finally
        {
            _refreshingMeshPeers = false;
        }
    }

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
            MeshMessage = Localizer.Get(LocKeys.Sync_MeshPaired, peer.Name);
            RefreshMeshPeers();
        }
        catch (Exception ex)
        {
            MeshMessage = Localizer.Get(LocKeys.Sync_MeshPairFailed, ex.Message);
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
            RefreshMeshPeers();
        }
        catch (Exception ex)
        {
            MeshMessage = Localizer.Get(LocKeys.Sync_MeshSyncError, ex.Message);
        }
        finally
        {
            MeshBusy = false;
        }
    }

    public async Task SetMeshPeerSyncEnabledAsync(string deviceId, bool enabled)
    {
        Server.Mesh.SetPeerSyncEnabled(deviceId, enabled);
        RefreshMeshPeers();
        if (enabled)
        {
            MeshBusy = true;
            MeshMessage = Localizer.Get(LocKeys.Sync_MeshEnabling);
            try
            {
                await Task.Run(() => Server.MeshSync.SyncPeerAsync(deviceId, waitIfBusy: true));
                MeshMessage = Localizer.Get(LocKeys.Sync_MeshSyncedAt, $"{DateTime.Now:HH:mm:ss}");
            }
            catch (Exception ex)
            {
                MeshMessage = Localizer.Get(LocKeys.Sync_MeshFailed, ex.Message);
            }
            finally
            {
                MeshBusy = false;
                RefreshMeshPeers();
            }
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
            MeshMessage = Localizer.Get(LocKeys.Sync_MeshPeerFailed, ex.Message);
        }
        finally
        {
            MeshBusy = false;
            RefreshMeshPeers();
        }
    }

    public void SetDeviceSyncEnabled(string deviceId, bool enabled)
    {
        Server.Devices.SetSyncEnabled(deviceId, enabled);
        RefreshDevices();
    }

    public void RefreshDevices()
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
                    RefreshDevices();
                });
            }
            return;
        }

        _refreshingDevices = true;
        try
        {
            Devices.Clear();
            var paired = Server.Devices.List().OrderByDescending(d => d.LastSeenAt ?? d.CreatedAt).ToList();
            foreach (var device in paired)
            {
                var roleLabel = device.Role switch
                {
                    "server" => Localizer.Get(LocKeys.Main_RoleServer),
                    "viewer" => Localizer.Get(LocKeys.Main_RoleViewer),
                    _ => Localizer.Get(LocKeys.Main_RolePhone),
                };
                var sourceLabel = device.Source == "mesh"
                    ? Localizer.Get(LocKeys.RemoteSettings_MeshAuto)
                    : Localizer.Get(LocKeys.RemoteSettings_DirectPair);
                Devices.Add(new DeviceRow(
                    device.Id,
                    Localizer.Get(LocKeys.Main_DeviceRowName, device.Name, roleLabel, sourceLabel),
                    Localizer.Get(LocKeys.Main_DeviceAuthorizedAt, $"{device.CreatedAt:yyyy-MM-dd HH:mm}"),
                    device.LastSeenAt is { } seen
                        ? Localizer.Get(LocKeys.Main_DeviceLastSeen, $"{seen:yyyy-MM-dd HH:mm}", device.LastAddress)
                        : Localizer.Get(LocKeys.Main_DeviceNeverSeen)));
            }

            var existingById = DeviceSyncRows.ToDictionary(r => r.DeviceId, StringComparer.Ordinal);
            var configs = Server.Settings.DeviceSyncFolders ?? [];
            var statuses = Server.Sync.GetStatuses().ToDictionary(s => s.DeviceId, StringComparer.Ordinal);
            var phoneDevices = paired.Where(d => d.Role != "server" && d.Role != "viewer").ToList();
            var duplicateNames = phoneDevices
                .GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var builtRows = new List<(DeviceSyncRow Row, DateTimeOffset SortTime)>();
            foreach (var device in phoneDevices)
            {
                var cfg = configs.FirstOrDefault(c => string.Equals(c.DeviceId, device.Id, StringComparison.Ordinal));
                var savedPhotos = cfg?.PhotosDirectory ?? "";
                var savedScreenshots = cfg?.ScreenshotsDirectory ?? "";
                var row = existingById.TryGetValue(device.Id, out var prev)
                    ? prev
                    : new DeviceSyncRow(device.Id, device.Name)
                    {
                        PhotosDirectory = savedPhotos,
                        ScreenshotsDirectory = savedScreenshots,
                    };
                row.DeviceName = device.Name;
                row.SyncEnabled = device.SyncEnabled;
                row.SavedPhotosDirectory = savedPhotos;
                row.SavedScreenshotsDirectory = savedScreenshots;
                var seenText = device.LastSeenAt is { } seen
                    ? Localizer.Get(LocKeys.Sync_RowSeen, $"{seen:MM-dd HH:mm}")
                    : Localizer.Get(LocKeys.Sync_RowPaired, $"{device.CreatedAt:MM-dd HH:mm}");
                row.SubtitleText = duplicateNames.Contains(device.Name) ? $"{seenText} · ID {device.Id}" : seenText;
                if (!row.IsEditing)
                {
                    row.PhotosDirectory = savedPhotos;
                    row.ScreenshotsDirectory = savedScreenshots;
                }
                UpdateDeviceSyncRowPresentation(row, statuses.GetValueOrDefault(device.Id));
                builtRows.Add((row, device.LastSeenAt ?? device.CreatedAt));
            }

            DeviceSyncRows.Clear();
            ConfiguredSyncRows.Clear();
            UnconfiguredSyncRows.Clear();
            foreach (var item in builtRows
                         .OrderByDescending(x => x.Row.IsConfigured)
                         .ThenByDescending(x => x.Row.HasAttemptedSync)
                         .ThenByDescending(x => x.SortTime))
            {
                DeviceSyncRows.Add(item.Row);
                if (item.Row.IsConfigured)
                    ConfiguredSyncRows.Add(item.Row);
                else
                    UnconfiguredSyncRows.Add(item.Row);
            }

            if (!_userToggledUnconfigured)
                IsUnconfiguredExpanded = ConfiguredSyncRows.Count == 0 && UnconfiguredSyncRows.Count > 0;

            OnPropertyChanged(nameof(PhoneSyncTabLabel));
            OnPropertyChanged(nameof(HasConfiguredSyncRows));
            OnPropertyChanged(nameof(HasUnconfiguredSyncRows));
            OnPropertyChanged(nameof(HasAnySyncPhones));
            OnPropertyChanged(nameof(UnconfiguredSectionTitle));
            OnPropertyChanged(nameof(HasDefaultSyncDir));
            OnPropertyChanged(nameof(DefaultSyncDirSummaryText));
            OnPropertyChanged(nameof(DefaultSyncDirToggleText));
            RefreshSyncStatus();
        }
        finally
        {
            _refreshingDevices = false;
        }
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
        var updated = Server.Settings.Clone();
        updated.Language = code;
        _ = Task.Run(() => _host.ApplySettingsAsync(updated));
    }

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
            SelectedLanguageIndex = AppLocalization.LanguageCodeToIndex(Server.Settings.Language);
        }
        finally
        {
            _loadingLanguage = false;
        }
        UpdateDefaultLanHostHint();
        OnPropertyChanged(nameof(PhoneSyncTabLabel));
        OnPropertyChanged(nameof(PcSyncTabLabel));
        OnPropertyChanged(nameof(UnconfiguredSectionTitle));
        OnPropertyChanged(nameof(UnconfiguredToggleText));
        OnPropertyChanged(nameof(DefaultSyncDirSummaryText));
        OnPropertyChanged(nameof(DefaultSyncDirToggleText));
        foreach (var row in DeviceSyncRows)
            row.RefreshLanguage();
        RefreshDevices();
        RefreshMeshPeers();
        RefreshSyncStatus();
        RefreshFirewall();
        _ = RefreshStatusSafeAsync();
    });

    private PhotoServer Server => _host.Server;

    [ObservableProperty]
    private string _photoRoot = "";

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
    [NotifyPropertyChangedFor(nameof(HasDefaultSyncDir))]
    [NotifyPropertyChangedFor(nameof(DefaultSyncDirSummaryText))]
    [NotifyPropertyChangedFor(nameof(DefaultSyncDirToggleText))]
    private string _syncDirectory = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefaultSyncDirToggleText))]
    private bool _isDefaultSyncDirEditing;

    public bool HasDefaultSyncDir => !string.IsNullOrWhiteSpace(Server.Settings.SyncDirectory);

    public string DefaultSyncDirSummaryText => string.IsNullOrWhiteSpace(Server.Settings.SyncDirectory)
        ? Localizer.Get(LocKeys.Sync_DefaultRootUnset)
        : Localizer.Get(LocKeys.Sync_DefaultRootSet, Server.Settings.SyncDirectory);

    public string DefaultSyncDirToggleText => IsDefaultSyncDirEditing
        ? Localizer.Get(LocKeys.Common_Collapse)
        : string.IsNullOrWhiteSpace(Server.Settings.SyncDirectory) ? Localizer.Get(LocKeys.Common_Set) : Localizer.Get(LocKeys.Common_Edit);

    [RelayCommand]
    private void ToggleDefaultSyncDirEditing() => IsDefaultSyncDirEditing = !IsDefaultSyncDirEditing;

    [RelayCommand]
    private async Task ClearDefaultSyncDirectoryAsync()
    {
        SyncDirectory = "";
        await SaveDefaultSyncDirectoryAsync();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSyncSettingsMessage))]
    private string _syncSettingsMessage = "";

    public bool HasSyncSettingsMessage => !string.IsNullOrWhiteSpace(SyncSettingsMessage);

    [ObservableProperty]
    private string _phoneSyncSummaryText = Localizer.Get(LocKeys.Sync_PhoneSummaryUnconfigured);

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
            await Task.Run(() => _host.SetServerEnabledAsync(value));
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
        _loadingLanguage = true;
        SelectedLanguageIndex = AppLocalization.LanguageCodeToIndex(settings.Language);
        _loadingLanguage = false;
        PhotoRoot = settings.PhotoRoot;
        CacheDirectory = settings.CacheDirectory;
        Port = settings.Port > 0 ? settings.Port.ToString() : "";
        LanHost = settings.LanHost;
        PublicHost = settings.PublicHost;
        PublicPort = settings.PublicPort > 0 ? settings.PublicPort.ToString() : "";
        ServerName = settings.ServerName;
        SyncDirectory = settings.SyncDirectory;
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
        var byDevice = statuses.ToDictionary(s => s.DeviceId, StringComparer.Ordinal);
        foreach (var row in DeviceSyncRows)
            UpdateDeviceSyncRowPresentation(row, byDevice.GetValueOrDefault(row.DeviceId));
        OnPropertyChanged(nameof(UnconfiguredSectionTitle));

        var configuredIds = ConfiguredSyncRows.Select(r => r.DeviceId).ToHashSet(StringComparer.Ordinal);
        var active = statuses.FirstOrDefault(s => s.Active);
        if (active is not null)
        {
            SyncActive = true;
            SyncIndeterminate = active.Total <= 0;
            SyncProgressMax = active.Total > 0 ? active.Total : 1;
            SyncProgressValue = active.Total > 0 ? Math.Clamp(active.Done, 0, active.Total) : 0;
            var catLabel = AppLocalization.CategoryLabel(active.Category ?? SyncCategory.Photos);
            var detail = active.Total > 0
                ? $"{active.Done}/{active.Total}" + (string.IsNullOrEmpty(active.CurrentFile) ? "" : $" · {active.CurrentFile}")
                : (string.IsNullOrEmpty(active.Phase) ? Localizer.Get(LocKeys.Sync_ScanningPhase) : active.Phase);
            SyncText = Localizer.Get(LocKeys.Sync_ActiveMain, active.DeviceName, catLabel, detail);
            PhoneSyncSummaryText = Localizer.Get(LocKeys.Sync_ActiveSummary, active.DeviceName, catLabel, detail);
            PhoneSyncSummaryIsError = false;
            return;
        }

        SyncActive = false;
        SyncIndeterminate = false;
        SyncProgressMax = 1;
        SyncProgressValue = 0;

        // Prioritize configured devices so unconfigured/stale devices never hijack the top status.
        var configuredStatuses = statuses.Where(s => configuredIds.Contains(s.DeviceId)).ToList();
        var latestConfiguredError = configuredStatuses.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.Error));
        var latestConfiguredCompleted = configuredStatuses.FirstOrDefault(s => s.LastCompletedAt is not null);

        if (latestConfiguredError is { Error: { Length: > 0 } err })
        {
            SyncText = Localizer.Get(LocKeys.Sync_ErrorMain, latestConfiguredError.DeviceName, err);
            PhoneSyncSummaryText = Localizer.Get(LocKeys.Sync_ErrorSummary, latestConfiguredError.DeviceName, err);
            PhoneSyncSummaryIsError = true;
        }
        else if (ConfiguredSyncRows.Count > 0)
        {
            var enabledCount = ConfiguredSyncRows.Count(r => r.SyncEnabled);
            PhoneSyncSummaryIsError = false;
            if (latestConfiguredCompleted is { LastCompletedAt: { } completed })
            {
                SyncText = Localizer.Get(LocKeys.Sync_IdleCompleted, latestConfiguredCompleted.DeviceName, $"{completed:MM-dd HH:mm:ss}", latestConfiguredCompleted.LastSummary);
                PhoneSyncSummaryText = Localizer.Get(LocKeys.Sync_ConfiguredSummary, ConfiguredSyncRows.Count, enabledCount);
            }
            else
            {
                SyncText = enabledCount > 0
                    ? Localizer.Get(LocKeys.Sync_ReadyMain)
                    : Localizer.Get(LocKeys.Sync_AllPausedMain);
                PhoneSyncSummaryText = enabledCount > 0
                    ? Localizer.Get(LocKeys.Sync_ReadySummary, ConfiguredSyncRows.Count)
                    : Localizer.Get(LocKeys.Sync_AllPausedSummary, ConfiguredSyncRows.Count);
            }
        }
        else if (DeviceSyncRows.Count == 0)
        {
            SyncText = Localizer.Get(LocKeys.Sync_NoPhonesMain);
            PhoneSyncSummaryText = Localizer.Get(LocKeys.Sync_NoPhonesSummary);
            PhoneSyncSummaryIsError = false;
        }
        else
        {
            SyncText = Localizer.Get(LocKeys.Sync_NeedFoldersMain);
            PhoneSyncSummaryText = Localizer.Get(LocKeys.Sync_NeedFoldersSummary);
            PhoneSyncSummaryIsError = false;
        }
    }

    private void UpdateDeviceSyncRowPresentation(DeviceSyncRow row, DeviceSyncStatus? status)
    {
        var hasDefaultRoot = !string.IsNullOrWhiteSpace(Server.Settings.SyncDirectory);
        var effectivePhotos = Server.Sync.ResolveDirectory(row.DeviceId, row.DeviceName, SyncCategory.Photos, createFallbackIfRootExists: false);
        var effectiveScreenshots = Server.Sync.ResolveDirectory(row.DeviceId, row.DeviceName, SyncCategory.Screenshots, createFallbackIfRootExists: false);
        var hasCustomPhotos = !string.IsNullOrWhiteSpace(row.SavedPhotosDirectory);
        var hasCustomScreenshots = !string.IsNullOrWhiteSpace(row.SavedScreenshotsDirectory);

        row.HasDefaultSyncRoot = hasDefaultRoot;
        row.EffectivePhotosText = effectivePhotos is not null
            ? hasCustomPhotos ? effectivePhotos : Localizer.Get(LocKeys.Sync_RowDefaultSuffix, effectivePhotos)
            : Localizer.Get(LocKeys.Sync_RowUnsetPhotos);
        row.EffectiveScreenshotsText = effectiveScreenshots is not null
            ? hasCustomScreenshots ? effectiveScreenshots : Localizer.Get(LocKeys.Sync_RowDefaultSuffix, effectiveScreenshots)
            : Localizer.Get(LocKeys.Sync_RowUnsetScreenshots);
        row.IsConfigured = effectivePhotos is not null || effectiveScreenshots is not null;
        row.HasCustomDirectories = hasCustomPhotos || hasCustomScreenshots;
        row.HasAttemptedSync = status is not null;
        row.StatusText = FormatDeviceSyncStatus(status);
        row.StatusIsError = row.IsConfigured && row.SyncEnabled && !string.IsNullOrWhiteSpace(status?.Error);

        if (!row.IsConfigured)
        {
            row.StateBadgeText = Localizer.Get(LocKeys.Sync_BadgeUnconfigured);
            row.IsBadgeInfo = false;
            row.IsBadgeSuccess = false;
            row.IsBadgeError = false;
        }
        else if (!row.SyncEnabled)
        {
            row.StateBadgeText = Localizer.Get(LocKeys.Sync_BadgePaused);
            row.IsBadgeInfo = false;
            row.IsBadgeSuccess = false;
            row.IsBadgeError = false;
        }
        else if (status is { Active: true })
        {
            row.StateBadgeText = Localizer.Get(LocKeys.Sync_BadgeSyncing);
            row.IsBadgeInfo = true;
            row.IsBadgeSuccess = false;
            row.IsBadgeError = false;
        }
        else if (status is { Error.Length: > 0 })
        {
            row.StateBadgeText = Localizer.Get(LocKeys.Sync_BadgeError);
            row.IsBadgeInfo = false;
            row.IsBadgeSuccess = false;
            row.IsBadgeError = true;
        }
        else
        {
            row.StateBadgeText = Localizer.Get(LocKeys.Sync_BadgeReady);
            row.IsBadgeInfo = false;
            row.IsBadgeSuccess = true;
            row.IsBadgeError = false;
        }
    }

    private static string FormatDeviceSyncStatus(DeviceSyncStatus? status)
    {
        if (status is null)
            return Localizer.Get(LocKeys.Sync_RowNeverSynced);
        if (status.Active)
        {
            var cat = AppLocalization.CategoryLabel(status.Category ?? SyncCategory.Photos);
            return status.Total > 0
                ? Localizer.Get(LocKeys.Sync_RowSyncingCount, cat, status.Done, status.Total, status.CurrentFile).Trim()
                : Localizer.Get(LocKeys.Sync_RowSyncingPhase, cat, status.Phase);
        }

        if (!string.IsNullOrWhiteSpace(status.Error))
            return Localizer.Get(LocKeys.Sync_RowLastError, status.Error);
        if (status.LastCompletedAt is { } completed)
            return Localizer.Get(LocKeys.Sync_RowLastSync, $"{completed:MM-dd HH:mm}", status.LastSummary);
        return Localizer.Get(LocKeys.Sync_RowNeverSynced);
    }

    [RelayCommand]
    private async Task SaveDefaultSyncDirectoryAsync()
    {
        var path = SyncDirectory.Trim();
        if (path.Length > 0 && !TryEnsureDirectory(path, out var error))
        {
            SyncSettingsMessage = error;
            return;
        }

        var settings = Server.Settings.Clone();
        settings.SyncDirectory = path;
        try
        {
            await Task.Run(() => _host.ApplySettingsAsync(settings));
        }
        catch (Exception ex)
        {
            SyncSettingsMessage = Localizer.Get(LocKeys.Sync_SaveFailed, ex.Message);
            return;
        }
        SyncDirectory = Server.Settings.SyncDirectory;
        IsDefaultSyncDirEditing = false;
        RefreshDevices();
        RefreshSyncStatus();
        SyncSettingsMessage = path.Length > 0
            ? Localizer.Get(LocKeys.Sync_DefaultSaved, $"{DateTime.Now:HH:mm:ss}")
            : Localizer.Get(LocKeys.Sync_DefaultCleared, $"{DateTime.Now:HH:mm:ss}");
    }

    public async Task SaveDeviceSyncAsync(DeviceSyncRow row)
    {
        var photosDir = row.PhotosDirectory.Trim();
        var screenshotsDir = row.ScreenshotsDirectory.Trim();
        if (photosDir.Length > 0 && !TryEnsureDirectory(photosDir, out var photosError))
        {
            row.Message = Localizer.Get(LocKeys.Sync_PhotosDirInvalid, photosError);
            return;
        }

        if (screenshotsDir.Length > 0 && !TryEnsureDirectory(screenshotsDir, out var screenshotsError))
        {
            row.Message = Localizer.Get(LocKeys.Sync_ScreenshotsDirInvalid, screenshotsError);
            return;
        }

        var settings = Server.Settings.Clone();
        settings.DeviceSyncFolders ??= [];
        settings.DeviceSyncFolders.RemoveAll(c => string.Equals(c.DeviceId, row.DeviceId, StringComparison.Ordinal));
        if (photosDir.Length > 0 || screenshotsDir.Length > 0)
        {
            settings.DeviceSyncFolders.Add(new DeviceSyncConfig
            {
                DeviceId = row.DeviceId,
                PhotosDirectory = photosDir,
                ScreenshotsDirectory = screenshotsDir,
            });
        }

        var wasConfigured = row.IsConfigured;
        try
        {
            await Task.Run(() => _host.ApplySettingsAsync(settings));
        }
        catch (Exception ex)
        {
            row.Message = Localizer.Get(LocKeys.Sync_SaveFailed, ex.Message);
            return;
        }
        if (!wasConfigured && (photosDir.Length > 0 || screenshotsDir.Length > 0) && !row.SyncEnabled)
            Server.Devices.SetSyncEnabled(row.DeviceId, true);
        row.PhotosDirectory = photosDir;
        row.ScreenshotsDirectory = screenshotsDir;
        row.SavedPhotosDirectory = photosDir;
        row.SavedScreenshotsDirectory = screenshotsDir;
        row.IsEditing = false;
        RefreshDevices();
        row.Message = photosDir.Length > 0 || screenshotsDir.Length > 0
            ? Localizer.Get(LocKeys.Sync_RowSaved, $"{DateTime.Now:HH:mm:ss}")
            : Localizer.Get(LocKeys.Sync_RowCleared, $"{DateTime.Now:HH:mm:ss}");
    }

    public async Task ResetDeviceSyncToDefaultAsync(DeviceSyncRow row)
    {
        row.PhotosDirectory = "";
        row.ScreenshotsDirectory = "";
        await SaveDeviceSyncAsync(row);
    }

    public void CancelEditDeviceSync(DeviceSyncRow row)
    {
        row.PhotosDirectory = row.SavedPhotosDirectory;
        row.ScreenshotsDirectory = row.SavedScreenshotsDirectory;
        row.Message = "";
        row.IsEditing = false;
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
        var settings = Server.Settings.Clone();
        settings.PhotoRoot = PhotoRoot.Trim();
        settings.CacheDirectory = CacheDirectory.Trim();
        settings.LanHost = LanHost.Trim();
        settings.PublicHost = PublicHost.Trim();
        settings.ServerName = ServerName.Trim();

        if (!TryParsePort(Port, out var port) || !TryParsePort(PublicPort, out var publicPort))
        {
            SettingsMessage = Localizer.Get(LocKeys.Settings_InvalidPort);
            return;
        }

        if (!PairingService.TryValidateConfiguredLanHosts(settings.LanHost, out var lanError))
        {
            SettingsMessage = lanError;
            return;
        }

        settings.Port = port;
        settings.PublicPort = publicPort;
        if (!Directory.Exists(settings.PhotoRoot))
        {
            SettingsMessage = Localizer.Get(LocKeys.Browser_PhotoRootNotFound, settings.PhotoRoot);
            return;
        }

        try
        {
            await Task.Run(() => _host.ApplySettingsAsync(settings));
            LoadSettings(Server.Settings);
            await RefreshStatusAsync();
            SettingsMessage = Localizer.Get(LocKeys.Settings_SavedAt, $"{DateTime.Now:HH:mm:ss}");
        }
        catch (Exception ex)
        {
            SettingsMessage = Localizer.Get(LocKeys.Sync_SaveFailed, ex.Message);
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
            PhotoRoot = Server.Settings.PhotoRoot;
            RefreshDevices();
            RefreshSyncStatus();
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        Server.Devices.Changed -= OnDevicesChanged;
        Server.Mesh.Changed -= OnMeshChanged;
        Server.MeshSync.Changed -= OnMeshChanged;
        Server.Sync.StatusChanged -= OnSyncStatusChanged;
        Server.SettingsChanged -= OnServerSettingsChanged;
        Localizer.LanguageChanged -= OnLanguageChanged;
    }
}

public sealed record DeviceRow(string Id, string Name, string PairedText, string SeenText);

public sealed record MeshPeerRow(
    string DeviceId,
    string Name,
    string HostsText,
    string SourceText,
    string StatusText,
    bool SyncEnabled,
    bool HasError = false);

public partial class DeviceSyncRow(string deviceId, string deviceName) : ObservableObject
{
    public string DeviceId { get; } = deviceId;

    [ObservableProperty]
    private string _deviceName = deviceName;

    [ObservableProperty]
    private string _subtitleText = "";

    [ObservableProperty]
    private bool _syncEnabled = true;

    [ObservableProperty]
    private string _photosDirectory = "";

    [ObservableProperty]
    private string _screenshotsDirectory = "";

    public string SavedPhotosDirectory { get; set; } = "";

    public string SavedScreenshotsDirectory { get; set; } = "";

    [ObservableProperty]
    private string _effectivePhotosText = Localizer.Get(LocKeys.Common_NotSet);

    [ObservableProperty]
    private string _effectiveScreenshotsText = Localizer.Get(LocKeys.Common_NotSet);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowReadOnlyDetails))]
    private bool _isConfigured;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DirectoryPlaceholderText))]
    [NotifyPropertyChangedFor(nameof(ClearConfigButtonText))]
    private bool _hasDefaultSyncRoot;

    [ObservableProperty]
    private bool _hasCustomDirectories;

    [ObservableProperty]
    private bool _hasAttemptedSync;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowReadOnlyDetails))]
    private bool _isEditing;

    public bool ShowReadOnlyDetails => IsConfigured && !IsEditing;

    public string EditButtonText => IsEditing
        ? Localizer.Get(LocKeys.Common_Collapse)
        : (IsConfigured ? Localizer.Get(LocKeys.Sync_EditFolders) : Localizer.Get(LocKeys.Sync_ConfigureFolders));

    public string DirectoryPlaceholderText => HasDefaultSyncRoot
        ? Localizer.Get(LocKeys.Sync_DirPlaceholderDefault)
        : Localizer.Get(LocKeys.Sync_DirPlaceholderNone);

    public string ClearConfigButtonText => HasDefaultSyncRoot
        ? Localizer.Get(LocKeys.Sync_ResetToDefault)
        : Localizer.Get(LocKeys.Sync_RemoveFolderConfig);

    [ObservableProperty]
    private string _stateBadgeText = Localizer.Get(LocKeys.Sync_BadgeUnconfigured);

    [ObservableProperty]
    private bool _isBadgeSuccess;

    [ObservableProperty]
    private bool _isBadgeInfo;

    [ObservableProperty]
    private bool _isBadgeError;

    [ObservableProperty]
    private string _statusText = Localizer.Get(LocKeys.Sync_RowNeverSynced);

    public void RefreshLanguage()
    {
        OnPropertyChanged(nameof(EditButtonText));
        OnPropertyChanged(nameof(DirectoryPlaceholderText));
        OnPropertyChanged(nameof(ClearConfigButtonText));
    }

    [ObservableProperty]
    private bool _statusIsError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    private string _message = "";

    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);
}
