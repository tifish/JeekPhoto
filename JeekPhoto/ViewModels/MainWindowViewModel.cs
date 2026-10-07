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

    public void Dispose() => _timer.Stop();
}
