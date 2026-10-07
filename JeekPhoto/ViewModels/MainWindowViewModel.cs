using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JeekPhoto.Core;
using JeekPhoto.Services;

namespace JeekPhoto.ViewModels;

public partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly AppHost _host;
    private readonly DispatcherTimer _timer;

    public MainWindowViewModel(AppHost host)
    {
        _host = host;
        Title = DebugInstanceContext.DecorateTitle("JeekPhoto 照片服务");
        LoadSettings(host.Server.Settings);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => RefreshStatus();
        _timer.Start();
        RefreshStatus();
        RefreshDevices();
        host.Server.Devices.Changed += OnDevicesChanged;
    }

    public ObservableCollection<DeviceRow> Devices { get; } = [];

    private void OnDevicesChanged() => Dispatcher.UIThread.Post(RefreshDevices);

    public void RefreshDevices()
    {
        Devices.Clear();
        foreach (var device in Server.Devices.List().OrderByDescending(d => d.LastSeenAt ?? d.CreatedAt))
        {
            Devices.Add(new DeviceRow(
                device.Id,
                device.Name,
                $"配对于 {device.CreatedAt:yyyy-MM-dd HH:mm}",
                device.LastSeenAt is { } seen ? $"最近访问 {seen:yyyy-MM-dd HH:mm}，来自 {device.LastAddress}" : "尚未访问"));
        }
    }

    public string Title { get; }

    private PhotoServer Server => _host.Server;

    [ObservableProperty]
    private string _photoRoot = "";

    [ObservableProperty]
    private string _cacheDirectory = "";

    [ObservableProperty]
    private string _port = "";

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
    private string _settingsMessage = "";

    public string DefaultCacheDirectory => _host.Paths.DefaultCacheDirectory;

    private void LoadSettings(ServerSettings settings)
    {
        PhotoRoot = settings.PhotoRoot;
        CacheDirectory = settings.CacheDirectory;
        Port = settings.Port > 0 ? settings.Port.ToString() : "";
        PublicHost = settings.PublicHost;
        PublicPort = settings.PublicPort > 0 ? settings.PublicPort.ToString() : "";
        ServerName = settings.ServerName;
    }

    public void RefreshStatus()
    {
        var status = Server.GetStatus();
        EndpointText = status.Listening
            ? $"HTTPS 端口 {status.Port}（运行中）"
            : $"HTTPS 端口 {status.Port} 未运行：{status.ListenError}";
        FingerprintText = Server.CertificateFingerprint;
        LibraryText = $"照片 {status.PhotoCount:N0} 张，视频 {status.VideoCount:N0} 个，目录 {status.FolderCount:N0} 个";
        ScanText = status.Scanning
            ? $"正在扫描：已读取 {status.ScanInspected:N0} / {status.ScanToInspect:N0}"
            : status.LastScanError is { Length: > 0 } error
                ? $"扫描出错：{error}"
                : status.LastScanFinished is { } finished ? $"索引已是最新（{finished:MM-dd HH:mm:ss} 扫描完成）" : "等待扫描";
        var activity = status.GenerationPaused ? "已手动暂停" : _host.Governor.Describe();
        ImagesText = status.ImagesPending > 0
            ? $"缩略图：待生成 {status.ImagesPending:N0}，本次已生成 {status.ImagesGenerated:N0}，失败 {status.ImagesFailed:N0}，{status.ImageWorkers} 个线程（{activity}）"
            : $"缩略图：全部生成完毕（本次生成 {status.ImagesGenerated:N0}，失败 {status.ImagesFailed:N0}）";
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        var settings = Server.Settings.Clone();
        settings.PhotoRoot = PhotoRoot.Trim();
        settings.CacheDirectory = CacheDirectory.Trim();
        settings.PublicHost = PublicHost.Trim();
        settings.ServerName = ServerName.Trim();

        if (!TryParsePort(Port, out var port) || !TryParsePort(PublicPort, out var publicPort))
        {
            SettingsMessage = "端口必须是 1～65535 之间的数字，留空表示默认值。";
            return;
        }

        settings.Port = port;
        settings.PublicPort = publicPort;
        if (!Directory.Exists(settings.PhotoRoot))
        {
            SettingsMessage = $"照片目录不存在：{settings.PhotoRoot}";
            return;
        }

        await Server.ApplySettingsAsync(settings);
        LoadSettings(Server.Settings);
        RefreshStatus();
        SettingsMessage = $"已保存（{DateTime.Now:HH:mm:ss}）";
    }

    private static bool TryParsePort(string text, out int port)
    {
        port = 0;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        return int.TryParse(text.Trim(), out port) && port is > 0 and < 65536;
    }

    public void Dispose()
    {
        _timer.Stop();
        Server.Devices.Changed -= OnDevicesChanged;
    }
}

public sealed record DeviceRow(string Id, string Name, string PairedText, string SeenText);
