using System.Collections.ObjectModel;
using System.Reflection;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Models;
using JeekPhoto.Client.ViewModels;
using JeekTools.Sync;
using JeekTools.Update;

namespace JeekPhoto.Client.Remote;

public sealed record MeshServerRow(string DeviceId, string Name, string HostsText, string SourceText, bool IsCurrent);

/// <summary>Settings of the remote browser: the server and its addresses, the manual address, the cache, language, pairing again.</summary>
public sealed partial class RemoteSettingsViewModel : ObservableObject
{
    private readonly RemotePhotoSource _source;
    private readonly BrowserViewModel _browser;
    private bool _updatingLanguage;
    private bool _updatingTheme;
    private bool _updatingAutoDownload;

    public RemoteSettingsViewModel(RemotePhotoSource source, BrowserViewModel browser)
    {
        _source = source;
        _browser = browser;
        _manualHost = source.Config.ManualHost;
        _cacheLimitGb = source.Config.CacheLimitGb.ToString("0.#");
        _languageOptions = AppLocalization.BuildLanguageOptions();
        _selectedLanguageIndex = AppLocalization.LanguageCodeToIndex(source.Config.Language);
        _themeOptions = AppTheme.BuildThemeOptions();
        _selectedThemeIndex = AppTheme.ThemeCodeToIndex(source.Config.Theme);
        _autoDownloadUpdates = source.Config.AutoDownloadUpdates;
        _source.StatusChanged += () => Dispatcher.UIThread.Post(Refresh);
        Refresh();
    }

    internal void OnLanguageChanged()
    {
        _updatingLanguage = true;
        try
        {
            LanguageOptions = AppLocalization.BuildLanguageOptions();
            SelectedLanguageIndex = AppLocalization.LanguageCodeToIndex(_source.Config.Language);
        }
        finally
        {
            _updatingLanguage = false;
        }
        _updatingTheme = true;
        try
        {
            ThemeOptions = AppTheme.BuildThemeOptions();
            SelectedThemeIndex = AppTheme.ThemeCodeToIndex(_source.Config.Theme);
        }
        finally
        {
            _updatingTheme = false;
        }
        OnPropertyChanged(nameof(PairedHosts));
        OnPropertyChanged(nameof(VersionText));
        Refresh();
    }

    [ObservableProperty]
    private IReadOnlyList<string> _themeOptions;

    [ObservableProperty]
    private int _selectedThemeIndex;

    partial void OnSelectedThemeIndexChanged(int value)
    {
        if (_updatingTheme || value < 0)
            return;
        var code = AppTheme.ThemeIndexToCode(value);
        if (string.Equals(_source.Config.Theme, code, StringComparison.OrdinalIgnoreCase))
            return;
        _source.Config.Theme = code;
        _source.SaveConfig();
        AppTheme.ApplyTheme(code);
    }

    [ObservableProperty]
    private IReadOnlyList<string> _languageOptions;

    [ObservableProperty]
    private int _selectedLanguageIndex;

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        if (_updatingLanguage || value < 0)
            return;
        var code = AppLocalization.LanguageIndexToCode(value);
        if (string.Equals(_source.Config.Language, code, StringComparison.OrdinalIgnoreCase))
            return;
        _source.Config.Language = code;
        _source.SaveConfig();
        AppLocalization.ApplyLanguage(code);
    }

    [ObservableProperty]
    private bool _autoDownloadUpdates = true;

    partial void OnAutoDownloadUpdatesChanged(bool value)
    {
        if (_updatingAutoDownload)
            return;
        _source.SetAutoDownloadUpdates(value);
    }

    public string ServerName => _source.Name;

    public string PairedHosts => string.Join(AppLocalization.ListSeparator, _source.Config.Hosts);

    public string Fingerprint => _source.Config.Fingerprint;

    public ObservableCollection<MeshServerRow> MeshServers { get; } = [];

    public bool HasOtherMeshServers => MeshServers.Any(s => !s.IsCurrent);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitchServer))]
    private bool _switchingServer;

    public bool CanSwitchServer => !SwitchingServer;

    private static readonly string RawVersion = UpdateVersion.FormatVersionDisplay(
        UpdateVersion.ReadEntryAssemblyMajor(),
        UpdateVersion.ReadBuildTime(Assembly.GetEntryAssembly()));

    public string VersionText => Localizer.Get(LocKeys.RemoteSettings_CurrentVersion, RawVersion);

    [ObservableProperty]
    private string _connectionText = "";

    [ObservableProperty]
    private string _manualHost;

    [ObservableProperty]
    private string _cacheLimitGb;

    [ObservableProperty]
    private string _cacheText = "";

    [ObservableProperty]
    private string? _connectionDiagnostics;

    [ObservableProperty]
    private string? _message;

    private void Refresh()
    {
        _updatingAutoDownload = true;
        try
        {
            AutoDownloadUpdates = _source.Config.AutoDownloadUpdates;
        }
        finally
        {
            _updatingAutoDownload = false;
        }
        ConnectionText = _source.Status switch
        {
            ConnectionStatus.Connected => Localizer.Get(LocKeys.RemoteSettings_Connected, _source.Connection.Host),
            ConnectionStatus.Connecting => Localizer.Get(LocKeys.Browser_Connecting),
            _ => Localizer.Get(LocKeys.RemoteSettings_Disconnected),
        };
        ConnectionDiagnostics = _source.Status == ConnectionStatus.Offline
            ? _source.Connection.LastDiagnostics
            : null;
        MeshServers.Clear();
        foreach (var s in _source.Config.MeshServers.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var isCurrent = string.Equals(s.Fingerprint, _source.Config.Fingerprint, StringComparison.OrdinalIgnoreCase);
            var sourceLabel = s.Source == "direct"
                ? Localizer.Get(LocKeys.RemoteSettings_DirectPair)
                : string.IsNullOrEmpty(s.IntroducedBy)
                    ? Localizer.Get(LocKeys.RemoteSettings_MeshAuto)
                    : Localizer.Get(LocKeys.RemoteSettings_MeshIntroduced, s.IntroducedBy);
            MeshServers.Add(new MeshServerRow(s.DeviceId, s.Name, string.Join(AppLocalization.ListSeparator, s.AllHosts), sourceLabel, isCurrent));
        }
        OnPropertyChanged(nameof(HasOtherMeshServers));
        _ = Task.Run(() =>
        {
            var size = _source.CacheSize();
            Dispatcher.UIThread.Post(() => CacheText = Localizer.Get(LocKeys.RemoteSettings_CacheUsed, Format.Bytes(size), _source.CacheDirectory));
        });
    }

    [RelayCommand]
    private void Save()
    {
        var host = ManualHost.Trim();
        if (host.Length > 0 && !host.Contains(':'))
        {
            Message = Localizer.Get(LocKeys.RemoteSettings_ManualHostNeedsPort);
            return;
        }

        if (!double.TryParse(CacheLimitGb, out var limit) || !double.IsFinite(limit) || limit < 0.1 || limit > 10240)
        {
            Message = Localizer.Get(LocKeys.RemoteSettings_CacheLimitRange);
            return;
        }

        _source.Config.ManualHost = host;
        _source.Config.CacheLimitGb = limit;
        _source.SaveConfig();
        _source.TrimCache();
        _source.Reconnect();
        Message = Localizer.Get(LocKeys.RemoteSettings_Saved);
        Refresh();
    }

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        Message = Localizer.Get(LocKeys.RemoteSettings_ClearingCache);
        await Task.Run(_source.ClearCache);
        _browser.Session.Images.RetryFailed();
        Message = Localizer.Get(LocKeys.RemoteSettings_CacheCleared);
        Refresh();
    }

    [RelayCommand]
    private void Reconnect()
    {
        _source.Reconnect();
        Refresh();
    }

    public async Task SwitchToMeshServerAsync(string deviceId)
    {
        if (SwitchingServer) return;
        var target = _source.Config.MeshServers.FirstOrDefault(s => string.Equals(s.DeviceId, deviceId, StringComparison.Ordinal));
        if (target is null) return;
        SwitchingServer = true;
        Message = Localizer.Get(LocKeys.RemoteSettings_Switching, target.Name);
        try
        {
            if (!MeshTrust.IsValidHex64(_source.Config.MeshKey))
                await _source.Connection.RefreshMeshAsync();
            var next = await Pairing.MeshSwitchAsync(_source.Config, target, Environment.MachineName);
            _source.RequestSwitchServer(next);
        }
        catch (Exception ex)
        {
            Message = Localizer.Get(LocKeys.RemoteSettings_SwitchFailed, ex.Message);
        }
        finally
        {
            SwitchingServer = false;
        }
    }

    [RelayCommand]
    private void Unpair() => _source.RequestUnpair();
}
