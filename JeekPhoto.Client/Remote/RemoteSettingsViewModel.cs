using System.Collections.ObjectModel;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JeekPhoto.Client.Models;
using JeekPhoto.Client.ViewModels;
using JeekTools.Update;

namespace JeekPhoto.Client.Remote;

public sealed record MeshServerRow(string DeviceId, string Name, string HostsText, string SourceText, bool IsCurrent);

/// <summary>Settings of the remote browser: the server and its addresses, the manual address, the cache, pairing again.</summary>
public sealed partial class RemoteSettingsViewModel : ObservableObject
{
    private readonly RemotePhotoSource _source;
    private readonly BrowserViewModel _browser;

    public RemoteSettingsViewModel(RemotePhotoSource source, BrowserViewModel browser)
    {
        _source = source;
        _browser = browser;
        _manualHost = source.Config.ManualHost;
        _cacheLimitGb = source.Config.CacheLimitGb.ToString("0.#");
        _source.StatusChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(Refresh);
        Refresh();
    }

    public string ServerName => _source.Name;

    public string PairedHosts => string.Join("、", _source.Config.Hosts);

    public string Fingerprint => _source.Config.Fingerprint;

    public ObservableCollection<MeshServerRow> MeshServers { get; } = [];

    public bool HasOtherMeshServers => MeshServers.Any(s => !s.IsCurrent);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitchServer))]
    private bool _switchingServer;

    public bool CanSwitchServer => !SwitchingServer;

    public string VersionText { get; } = $"当前版本：{UpdateVersion.FormatVersionDisplay(
        UpdateVersion.ReadEntryAssemblyMajor(),
        UpdateVersion.ReadBuildTime(Assembly.GetEntryAssembly()))}";

    [ObservableProperty]
    private string _connectionText = "";

    [ObservableProperty]
    private string _manualHost;

    [ObservableProperty]
    private string _cacheLimitGb;

    [ObservableProperty]
    private string _cacheText = "";

    [ObservableProperty]
    private string? _message;

    private void Refresh()
    {
        ConnectionText = _source.Status switch
        {
            ConnectionStatus.Connected => $"已连接：{_source.Connection.Host}",
            ConnectionStatus.Connecting => "正在连接…",
            _ => "无法连接",
        };
        MeshServers.Clear();
        foreach (var s in _source.Config.MeshServers.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var isCurrent = string.Equals(s.Fingerprint, _source.Config.Fingerprint, StringComparison.OrdinalIgnoreCase);
            var sourceLabel = s.Source == "direct"
                ? "直接配对"
                : string.IsNullOrEmpty(s.IntroducedBy) ? "网内自动授权" : $"网内自动授权（由 {s.IntroducedBy} 介绍）";
            MeshServers.Add(new MeshServerRow(s.DeviceId, s.Name, string.Join("、", s.AllHosts), sourceLabel, isCurrent));
        }
        OnPropertyChanged(nameof(HasOtherMeshServers));
        _ = Task.Run(() =>
        {
            var size = _source.CacheSize();
            Avalonia.Threading.Dispatcher.UIThread.Post(() => CacheText = $"已用 {Format.Bytes(size)}（{_source.CacheDirectory}）");
        });
    }

    [RelayCommand]
    private void Save()
    {
        var host = ManualHost.Trim();
        if (host.Length > 0 && !host.Contains(':'))
        {
            Message = "手动地址要带端口，例如 photo.example.com:52443。";
            return;
        }

        if (!double.TryParse(CacheLimitGb, out var limit) || !double.IsFinite(limit) || limit < 0.1 || limit > 10240)
        {
            Message = "缓存上限须在 0.1 到 10240 GB 之间。";
            return;
        }

        _source.Config.ManualHost = host;
        _source.Config.CacheLimitGb = limit;
        _source.SaveConfig();
        _source.TrimCache();
        _source.Reconnect();
        Message = "已保存。";
        Refresh();
    }

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        Message = "正在清空缓存…";
        await Task.Run(_source.ClearCache);
        _browser.Session.Images.RetryFailed();
        Message = "已清空缓存。";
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
        Message = $"正在通过网内自动授权连接 {target.Name}…";
        try
        {
            var next = await Pairing.MeshSwitchAsync(_source.Config, target, Environment.MachineName);
            _source.RequestSwitchServer(next);
        }
        catch (Exception ex)
        {
            Message = $"切换失败：{ex.Message}";
        }
        finally
        {
            SwitchingServer = false;
        }
    }

    [RelayCommand]
    private void Unpair() => _source.RequestUnpair();
}
