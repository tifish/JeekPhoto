using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
        Title = DebugInstanceContext.DecorateTitle("JeekPhoto 照片服务");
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
                ? $"其他已配对手机（未配置同步，{UnconfiguredSyncRows.Count} 台 · {attempted} 台曾尝试同步）"
                : $"其他已配对手机（未配置同步，{UnconfiguredSyncRows.Count} 台）";
        }
    }

    public string UnconfiguredToggleText => IsUnconfiguredExpanded ? "收起" : "展开配置";

    [RelayCommand]
    private void ToggleUnconfiguredExpanded()
    {
        _userToggledUnconfigured = true;
        IsUnconfiguredExpanded = !IsUnconfiguredExpanded;
    }

    private void OnDevicesChanged() => Dispatcher.UIThread.Post(RefreshDevices);

    private void OnMeshChanged() => Dispatcher.UIThread.Post(RefreshMeshPeers);

    private void OnSyncStatusChanged() => Dispatcher.UIThread.Post(RefreshSyncStatus);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPcSyncSelected))]
    private bool _isPhoneSyncSelected = true;

    public bool IsPcSyncSelected => !IsPhoneSyncSelected;

    public string PhoneSyncTabLabel => ConfiguredSyncRows.Count > 0 ? $"手机照片同步（{ConfiguredSyncRows.Count}）" : "手机照片同步";

    public string PcSyncTabLabel => MeshPeers.Count > 0 ? $"多台电脑同步（{MeshPeers.Count}）" : "多台电脑同步";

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
        MeshPeers.Clear();
        foreach (var peer in Server.Mesh.ListPeers())
        {
            var endpoints = peer.LanHosts.ToList();
            if (!string.IsNullOrWhiteSpace(peer.PublicHost))
                endpoints.Add(peer.PublicHost);
            var sourceLabel = peer.Source == "direct"
                ? "直接配对"
                : string.IsNullOrEmpty(peer.IntroducedBy) ? "自动发现" : $"自动发现 · 由 {peer.IntroducedBy} 介绍";
            var hasError = peer.SyncEnabled && !string.IsNullOrWhiteSpace(peer.LastError);
            var statusLabel = !peer.SyncEnabled
                ? "仅互联，未开启收藏与人物同步"
                : hasError
                    ? $"同步失败：{peer.LastError}"
                    : peer.LastSyncedAt is { } ts
                        ? $"最近同步（{ts:HH:mm:ss}）：{peer.LastSyncSummary}"
                        : "已开启，等待同步";
            MeshPeers.Add(new MeshPeerRow(
                peer.DeviceId,
                peer.Name,
                endpoints.Count > 0 ? string.Join("、", endpoints) : "暂无地址",
                sourceLabel,
                statusLabel,
                peer.SyncEnabled,
                hasError));
        }
        OnPropertyChanged(nameof(PcSyncTabLabel));
        OnPropertyChanged(nameof(HasMeshPeers));
    }

    [RelayCommand]
    private async Task PairPeerServerAsync()
    {
        var link = PeerPairingLink.Trim();
        if (link.Length == 0)
        {
            MeshMessage = "请先粘贴对方电脑的配对链接（jeekphoto://pair?...）。";
            return;
        }
        MeshBusy = true;
        MeshMessage = "正在与对方电脑配对并合并同步网络…";
        try
        {
            var peer = await Task.Run(() => Server.MeshSync.PairWithServerAsync(link));
            PeerPairingLink = "";
            MeshMessage = $"已与“{peer.Name}”连接并加入同一同步网络。";
            RefreshMeshPeers();
        }
        catch (Exception ex)
        {
            MeshMessage = $"连接失败：{ex.Message}";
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
        MeshMessage = "正在同步网内已启用的节点…";
        try
        {
            var (synced, failed) = await Task.Run(() => Server.MeshSync.SyncAllPeersAsync(waitIfBusy: true));
            MeshMessage = failed == 0
                ? $"同步完成（{synced} 台节点，{DateTime.Now:HH:mm:ss}）。"
                : $"同步完成：成功 {synced} 台，失败 {failed} 台。";
            RefreshMeshPeers();
        }
        catch (Exception ex)
        {
            MeshMessage = $"同步出错：{ex.Message}";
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
            MeshMessage = "已启用同步，正在自动授权并同步…";
            try
            {
                await Task.Run(() => Server.MeshSync.SyncPeerAsync(deviceId, waitIfBusy: true));
                MeshMessage = $"已同步（{DateTime.Now:HH:mm:ss}）。";
            }
            catch (Exception ex)
            {
                MeshMessage = $"同步失败：{ex.Message}";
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
            MeshMessage = $"节点同步完成（{DateTime.Now:HH:mm:ss}）。";
        }
        catch (Exception ex)
        {
            MeshMessage = $"节点同步失败：{ex.Message}";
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
        Devices.Clear();
        var paired = Server.Devices.List().OrderByDescending(d => d.LastSeenAt ?? d.CreatedAt).ToList();
        foreach (var device in paired)
        {
            var roleLabel = device.Role switch
            {
                "server" => "电脑",
                "viewer" => "查看器",
                _ => "手机",
            };
            var sourceLabel = device.Source == "mesh" ? "网内自动授权" : "直接配对";
            Devices.Add(new DeviceRow(
                device.Id,
                $"{device.Name}（{roleLabel} · {sourceLabel}）",
                $"授权于 {device.CreatedAt:yyyy-MM-dd HH:mm}",
                device.LastSeenAt is { } seen ? $"最近访问 {seen:yyyy-MM-dd HH:mm}，来自 {device.LastAddress}" : "尚未访问"));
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
            var seenText = device.LastSeenAt is { } seen ? $"最近访问 {seen:MM-dd HH:mm}" : $"配对于 {device.CreatedAt:MM-dd HH:mm}";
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

    public string Title { get; }

    public string VersionText { get; } = $"当前版本：{AppVersion.DisplayText}";

    private PhotoServer Server => _host.Server;

    [ObservableProperty]
    private string _photoRoot = "";

    [ObservableProperty]
    private string _cacheDirectory = "";

    [ObservableProperty]
    private string _defaultOrganizeDirectory = "";

    [ObservableProperty]
    private string _port = "";

    [ObservableProperty]
    private string _lanHost = "";

    [ObservableProperty]
    private string _defaultLanHostHint = "留空自动检测本机局域网 IP（可填多个，用逗号分隔）";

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
    private string _syncText = "照片同步：空闲";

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
        ? "未设置（仅同步上方单独配置了目录的手机）"
        : $"{Server.Settings.SyncDirectory}（未单独指定的手机自动保存到 <手机名>\\Camera 与 Screenshots）";

    public string DefaultSyncDirToggleText => IsDefaultSyncDirEditing
        ? "收起"
        : string.IsNullOrWhiteSpace(Server.Settings.SyncDirectory) ? "设置" : "修改";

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
    private string _phoneSyncSummaryText = "尚未为手机配置同步目录。";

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
    private string _firewallText = "防火墙：等待检查";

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
                ? $"已开启网络服务端口（HTTPS {Server.Port}）。"
                : "已手动关闭网络服务端口（本地照片浏览仍可正常使用）。";
            await RefreshStatusAsync();
        }
        catch (Exception ex)
        {
            SystemMessage = $"切换服务端口状态失败：{ex.Message}";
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
            ? value ? "已设置：登录 Windows 后自动启动，意外退出时每分钟自动重启。" : "已取消登录时自动启动。"
            : $"设置失败：{error}";
        await LoadAutoStartAsync();
    }

    private async Task LoadAutoStartAsync(bool reportInitializationError = false)
    {
        var error = await _host.AutoStartInitialization;
        if (reportInitializationError && error is not null)
            SystemMessage = $"设置自动启动失败：{error}";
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
            "ready" => $"防火墙：已允许本程序的 TCP {state.Port} 入站连接。",
            "checking" => "防火墙：正在检查…",
            "repairing" => "防火墙：正在自动配置…",
            "awaiting_user" => "防火墙：请在 Windows 管理员授权窗口中确认。",
            "repair_needed" => $"防火墙：TCP {state.Port} 尚未放行，请点击重试防火墙配置。",
            "blocked" => $"防火墙：有自定义或策略阻止规则，请在 Windows 防火墙中检查。{state.Error}",
            "error" or "cancelled" => $"防火墙：{state.Error}",
            _ => "防火墙：等待服务启动。",
        };
    }

    public string DefaultCacheDirectory => _host.Paths.DefaultCacheDirectory;

    private void LoadSettings(ServerSettings settings)
    {
        _loadingServerEnabled = true;
        ServerEnabled = settings.ServerEnabled;
        _loadingServerEnabled = false;
        PhotoRoot = settings.PhotoRoot;
        CacheDirectory = settings.CacheDirectory;
        DefaultOrganizeDirectory = settings.DefaultOrganizeDirectory;
        Port = settings.Port > 0 ? settings.Port.ToString() : "";
        LanHost = settings.LanHost;
        PublicHost = settings.PublicHost;
        PublicPort = settings.PublicPort > 0 ? settings.PublicPort.ToString() : "";
        ServerName = settings.ServerName;
        SyncDirectory = settings.SyncDirectory;
        var detected = PairingService.DetectLanIps();
        DefaultLanHostHint = detected.Count > 0
            ? $"留空自动检测（当前：{string.Join("，", detected)}），可手动指定 IP 或内网域名"
            : "留空自动检测本机局域网 IP（可填多个，用逗号分隔）";
    }

    public void RefreshSyncStatus()
    {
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
            var catLabel = active.Category switch
            {
                SyncCategory.Photos => "照片",
                SyncCategory.Screenshots => "截图",
                _ => "照片",
            };
            var detail = active.Total > 0
                ? $"{active.Done}/{active.Total}" + (string.IsNullOrEmpty(active.CurrentFile) ? "" : $" · {active.CurrentFile}")
                : (string.IsNullOrEmpty(active.Phase) ? "正在扫描…" : active.Phase);
            SyncText = $"照片同步：正在与 {active.DeviceName} 同步{catLabel}（{detail}）";
            PhoneSyncSummaryText = $"正在与 {active.DeviceName} 同步{catLabel}（{detail}）";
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
            SyncText = $"照片同步：{latestConfiguredError.DeviceName} 上次出错：{err}";
            PhoneSyncSummaryText = $"{latestConfiguredError.DeviceName} 上次出错：{err}";
            PhoneSyncSummaryIsError = true;
        }
        else if (ConfiguredSyncRows.Count > 0)
        {
            var enabledCount = ConfiguredSyncRows.Count(r => r.SyncEnabled);
            PhoneSyncSummaryIsError = false;
            if (latestConfiguredCompleted is { LastCompletedAt: { } completed })
            {
                SyncText = $"照片同步：空闲（{latestConfiguredCompleted.DeviceName} 最近于 {completed:MM-dd HH:mm:ss}：{latestConfiguredCompleted.LastSummary}）";
                PhoneSyncSummaryText = $"已配置 {ConfiguredSyncRows.Count} 台手机（{enabledCount} 台允许同步）· 在手机端设置同步方向与 Wi-Fi 策略";
            }
            else
            {
                SyncText = enabledCount > 0
                    ? "照片同步：目录已就绪，在手机端开启同步开关后会自动同步"
                    : "照片同步：已配置手机均已暂停同步";
                PhoneSyncSummaryText = enabledCount > 0
                    ? $"已配置 {ConfiguredSyncRows.Count} 台手机 · 在手机端开启同步并选择方向后会自动同步"
                    : $"已配置 {ConfiguredSyncRows.Count} 台手机，当前均已暂停同步";
            }
        }
        else if (DeviceSyncRows.Count == 0)
        {
            SyncText = "照片同步：尚未配对手机";
            PhoneSyncSummaryText = "尚未配对手机，点击右侧“配对手机…”完成扫码配对。";
            PhoneSyncSummaryIsError = false;
        }
        else
        {
            SyncText = "照片同步：尚未为已配对手机指定同步目录";
            PhoneSyncSummaryText = "在下方为需要同步的手机指定电脑目录，或在底部设置默认同步根目录。";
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
            ? hasCustomPhotos ? effectivePhotos : $"{effectivePhotos}（默认根目录）"
            : "未设置（不同步照片）";
        row.EffectiveScreenshotsText = effectiveScreenshots is not null
            ? hasCustomScreenshots ? effectiveScreenshots : $"{effectiveScreenshots}（默认根目录）"
            : "未设置（不同步截图）";
        row.IsConfigured = effectivePhotos is not null || effectiveScreenshots is not null;
        row.HasCustomDirectories = hasCustomPhotos || hasCustomScreenshots;
        row.HasAttemptedSync = status is not null;
        row.StatusText = FormatDeviceSyncStatus(status);
        row.StatusIsError = row.IsConfigured && row.SyncEnabled && !string.IsNullOrWhiteSpace(status?.Error);

        if (!row.IsConfigured)
        {
            row.StateBadgeText = "未配置";
            row.IsBadgeInfo = false;
            row.IsBadgeSuccess = false;
            row.IsBadgeError = false;
        }
        else if (!row.SyncEnabled)
        {
            row.StateBadgeText = "已暂停";
            row.IsBadgeInfo = false;
            row.IsBadgeSuccess = false;
            row.IsBadgeError = false;
        }
        else if (status is { Active: true })
        {
            row.StateBadgeText = "同步中";
            row.IsBadgeInfo = true;
            row.IsBadgeSuccess = false;
            row.IsBadgeError = false;
        }
        else if (status is { Error.Length: > 0 })
        {
            row.StateBadgeText = "出错";
            row.IsBadgeInfo = false;
            row.IsBadgeSuccess = false;
            row.IsBadgeError = true;
        }
        else
        {
            row.StateBadgeText = "已就绪";
            row.IsBadgeInfo = false;
            row.IsBadgeSuccess = true;
            row.IsBadgeError = false;
        }
    }

    private static string FormatDeviceSyncStatus(DeviceSyncStatus? status)
    {
        if (status is null)
            return "尚未同步";
        if (status.Active)
        {
            var cat = status.Category == SyncCategory.Screenshots ? "截图" : "照片";
            return status.Total > 0
                ? $"正在同步{cat} {status.Done}/{status.Total} {status.CurrentFile}".Trim()
                : $"正在同步{cat}（{status.Phase}）";
        }

        if (!string.IsNullOrWhiteSpace(status.Error))
            return $"上次出错：{status.Error}";
        if (status.LastCompletedAt is { } completed)
            return $"最近同步 {completed:MM-dd HH:mm}：{status.LastSummary}";
        return "尚未同步";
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
            SyncSettingsMessage = $"保存失败：{ex.Message}";
            return;
        }
        SyncDirectory = Server.Settings.SyncDirectory;
        IsDefaultSyncDirEditing = false;
        RefreshDevices();
        RefreshSyncStatus();
        SyncSettingsMessage = path.Length > 0
            ? $"默认根目录已保存（{DateTime.Now:HH:mm:ss}）"
            : $"已清空默认根目录（{DateTime.Now:HH:mm:ss}）";
    }

    public async Task SaveDeviceSyncAsync(DeviceSyncRow row)
    {
        var photosDir = row.PhotosDirectory.Trim();
        var screenshotsDir = row.ScreenshotsDirectory.Trim();
        if (photosDir.Length > 0 && !TryEnsureDirectory(photosDir, out var photosError))
        {
            row.Message = $"照片目录无效：{photosError}";
            return;
        }

        if (screenshotsDir.Length > 0 && !TryEnsureDirectory(screenshotsDir, out var screenshotsError))
        {
            row.Message = $"截图目录无效：{screenshotsError}";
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
            row.Message = $"保存失败：{ex.Message}";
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
            ? $"目录已保存（{DateTime.Now:HH:mm:ss}）"
            : $"已移除单独目录配置（{DateTime.Now:HH:mm:ss}）";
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
                error = "请使用完整的绝对路径。";
                return false;
            }

            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                error = $"磁盘或根目录不存在：{root}";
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
    private string _windowsAppText = "电脑客户端：等待检查可供下载的安装包";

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
                _windowsAppText = windowsRelease is { Release: var pc }
                    ? $"电脑客户端：提供版本 {pc.VersionCode}，其他电脑可从下载页下载，已安装的会自动提示更新"
                    : $"电脑客户端：没有可供下载的安装包（Build.cmd 生成到 {_host.Paths.WindowsDirectory}）";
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
            addressParts.Add($"内网：{string.Join("，", lanHosts)}");
        if (status.PublicHost is { Length: > 0 } publicHost)
            addressParts.Add($"外网：{publicHost}");
        EndpointText = !status.ServerEnabled
            ? "网络服务端口已手动关闭（本地浏览照片仍可正常使用）"
            : status.Listening
                ? $"HTTPS 端口 {status.Port}（运行中）" + (addressParts.Count > 0 ? $"{Environment.NewLine}{string.Join(" · ", addressParts)}" : "")
                : $"HTTPS 端口 {status.Port} 未运行：{status.ListenError}";
        if (!_loadingServerEnabled && !ServerToggleBusy && ServerEnabled != status.ServerEnabled)
        {
            _loadingServerEnabled = true;
            ServerEnabled = status.ServerEnabled;
            _loadingServerEnabled = false;
        }
        FingerprintText = Server.CertificateFingerprint;
        LibraryText = $"照片 {status.PhotoCount:N0} 张，视频 {status.VideoCount:N0} 个，目录 {status.FolderCount:N0} 个";
        ScanText = status.Scanning
            ? $"正在扫描：已读取 {status.ScanInspected:N0} / {status.ScanToInspect:N0}"
            : status.LastScanError is { Length: > 0 } error
                ? $"扫描出错：{error}"
                : status.LastScanFinished is { } finished ? $"索引已是最新（{finished:MM-dd HH:mm:ss} 扫描完成）" : "等待扫描";
        AppText = status.OfferedAppVersion is { } version
            ? $"手机 App：已缓存版本 {version}，手机扫码安装与已配对手机更新均直接从本机获取"
            : _host.Updater.CompanionApk.IsSyncing
                ? "手机 App：正在自动下载最新手机端安装包到本机…"
                : $"手机 App：尚未缓存安装包（将自动下载到 {_host.Paths.AndroidDirectory}）";
        var activity = status.GenerationPaused ? "已手动暂停" : _host.Governor.Describe();
        var backgroundPaused = status.GenerationPaused || _host.Governor.AllowedParallelism(1) == 0;
        AppText += Environment.NewLine + _windowsAppText;
        if (backgroundPaused)
        {
            LibraryText += "（后台已暂停，统计将在恢复后更新）";
            if (status.LastScanFinished is null)
                ScanText = $"等待扫描：{activity}";
        }
        ImagesText = status.ImagesPending > 0
            ? $"缩略图：待生成 {status.ImagesPending:N0}，本次已生成 {status.ImagesGenerated:N0}，失败 {status.ImagesFailed:N0}，{status.ImageWorkers} 个线程（{activity}）"
            : backgroundPaused ? $"缩略图：{activity}（保留上次统计）"
            : $"缩略图：全部生成完毕（本次生成 {status.ImagesGenerated:N0}，失败 {status.ImagesFailed:N0}）";
        ContentText = !status.ContentAvailable
            ? "画面识别：未安装模型"
            : status.ContentPending > 0
                ? $"画面识别：待识别 {status.ContentPending:N0}，已识别 {status.ContentIndexed:N0}（{(status.ContentDevice is { Length: > 0 } device ? device : "等待")}，{activity}）"
                : backgroundPaused ? $"画面识别：{activity}（保留上次统计）"
                : $"画面识别：全部识别完毕（{status.ContentIndexed:N0} 项可按内容搜索）";
        PeopleText = !status.PeopleAvailable
            ? "人物：未安装模型"
            : $"人物：{(status.FacesPending > 0 ? $"待识别 {status.FacesPending:N0} 张照片（{(status.FaceDevice is { Length: > 0 } faceDevice ? faceDevice : "等待")}，{activity}），" : "")}" +
              $"{status.FaceCount:N0} 张脸，已命名 {status.PeopleCount:N0} 人，未命名 {status.FaceGroupCount:N0} 组{(status.FacesGrouping ? "，正在分组" : "")}";
        var models = _host.Models;
        var missing = !status.ContentAvailable || !status.PeopleAvailable;
        ModelsVisible = missing || models.Running || models.Message.Length > 0;
        ModelsButtonVisible = missing || models.Running;
        ModelsButtonText = models.Running ? "取消" : "安装模型";
        ModelsText = models.Running || models.Message.Length > 0
            ? models.Message
            : "自动下载缺少的模型（画面识别约 2 GB），不需要事先安装 Python。";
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
        try
        {
            settings.DefaultOrganizeDirectory = JeekPhoto.Core.Library.PhotoOrganizeRules.NormalizeDefaultDirectory(DefaultOrganizeDirectory);
        }
        catch (ArgumentException ex)
        {
            SettingsMessage = $"默认整理目录无效：{ex.Message}";
            return;
        }

        if (!TryParsePort(Port, out var port) || !TryParsePort(PublicPort, out var publicPort))
        {
            SettingsMessage = "端口必须是 1～65535 之间的数字，留空表示默认值。";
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
            SettingsMessage = $"照片目录不存在：{settings.PhotoRoot}";
            return;
        }

        try
        {
            await Task.Run(() => _host.ApplySettingsAsync(settings));
            LoadSettings(Server.Settings);
            await RefreshStatusAsync();
            SettingsMessage = $"已保存（{DateTime.Now:HH:mm:ss}）";
        }
        catch (Exception ex)
        {
            SettingsMessage = $"保存失败：{ex.Message}";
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
    private string _effectivePhotosText = "未设置";

    [ObservableProperty]
    private string _effectiveScreenshotsText = "未设置";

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

    public string EditButtonText => IsEditing ? "收起" : (IsConfigured ? "修改目录" : "配置目录");

    public string DirectoryPlaceholderText => HasDefaultSyncRoot ? "留空则沿用默认同步根目录" : "留空表示不同步此项";

    public string ClearConfigButtonText => HasDefaultSyncRoot ? "恢复使用默认根目录" : "移除目录配置";

    [ObservableProperty]
    private string _stateBadgeText = "未配置";

    [ObservableProperty]
    private bool _isBadgeSuccess;

    [ObservableProperty]
    private bool _isBadgeInfo;

    [ObservableProperty]
    private bool _isBadgeError;

    [ObservableProperty]
    private string _statusText = "尚未同步";

    [ObservableProperty]
    private bool _statusIsError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    private string _message = "";

    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);
}
