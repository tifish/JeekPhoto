using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JeekPhoto.Client.Models;
using JeekPhoto.Client.ViewModels;
using JeekTools.Update;

namespace JeekPhoto.Client.Remote;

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
        Refresh();
    }

    public string ServerName => _source.Name;

    public string PairedHosts => string.Join("、", _source.Config.Hosts);

    public string Fingerprint => _source.Config.Fingerprint;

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

        if (!double.TryParse(CacheLimitGb, out var limit) || limit < 0.1)
        {
            Message = "缓存上限至少 0.1 GB。";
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
    private void ClearCache()
    {
        _source.ClearCache();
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

    [RelayCommand]
    private void Unpair() => _source.RequestUnpair();
}
