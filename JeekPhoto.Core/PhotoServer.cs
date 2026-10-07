using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using JeekPhoto.Core.Hosting;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Security;
using JeekTools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core;

/// <summary>
/// The whole server behind the tray app: HTTPS endpoint, library index and background work.
/// Has no UI dependency; the Avalonia project drives it through this class only.
/// </summary>
public sealed class PhotoServer : IAsyncDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(PhotoServer));

    private readonly AppPaths _paths;
    private readonly int _defaultPort;
    private WebApplication? _web;
    private CancellationTokenSource? _libraryCancellation;
    private Task _scanTask = Task.CompletedTask;

    public PhotoServer(AppPaths paths, ServerSettings settings, int defaultPort)
    {
        _paths = paths;
        _defaultPort = defaultPort;
        Settings = settings;
        Directory.CreateDirectory(paths.DataDirectory);
        Certificate = ServerCertificate.LoadOrCreate(paths.CertificateFile);
        CertificateFingerprint = ServerCertificate.Fingerprint(Certificate);
        Ffmpeg = new FfmpegTools(paths.AppDirectory);
    }

    public FfmpegTools Ffmpeg { get; }

    /// <summary>Index of the current photo root; replaced when the root or cache moves.</summary>
    public PhotoLibrary? Library { get; private set; }

    public ServerSettings Settings { get; private set; }

    public X509Certificate2 Certificate { get; }

    public string CertificateFingerprint { get; }

    public int Port => Settings.Port > 0 ? Settings.Port : _defaultPort;

    public bool IsRunning => _web is not null;

    /// <summary>Why the HTTPS endpoint is not running, or "" when it is.</summary>
    public string ListenError { get; private set; } = "";

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;

    public string CacheDirectory => _paths.ResolveCacheDirectory(Settings);

    public async Task StartAsync()
    {
        StartLibrary();
        await StartWebAsync();
    }

    /// <summary>Applies new settings, restarting the parts they affect.</summary>
    public async Task ApplySettingsAsync(ServerSettings settings)
    {
        var restartWeb = settings.Port != Settings.Port;
        var restartLibrary = !string.Equals(settings.PhotoRoot, Settings.PhotoRoot, StringComparison.OrdinalIgnoreCase)
                             || !string.Equals(settings.CacheDirectory, Settings.CacheDirectory, StringComparison.OrdinalIgnoreCase);
        Settings = settings.Clone();
        Settings.Save(_paths);
        if (restartLibrary)
        {
            await StopLibraryAsync();
            StartLibrary();
        }

        if (restartWeb)
        {
            await StopWebAsync();
            await StartWebAsync();
        }
    }

    /// <summary>Starts a full reconcile unless one is already running.</summary>
    public Task RescanAsync()
    {
        if (Library is not { } library || !_scanTask.IsCompleted)
            return _scanTask;
        _scanTask = Task.Run(() => library.ScanAsync(_libraryCancellation!.Token));
        return _scanTask;
    }

    public ServerStatus GetStatus()
    {
        var counts = Library?.GetCounts() ?? default;
        var scan = Library?.State;
        return new ServerStatus(
            Settings.ServerName,
            AppVersion.Current,
            IsRunning,
            Port,
            ListenError,
            StartedAt,
            counts.Photos,
            counts.Videos,
            counts.Folders,
            scan?.IsScanning ?? false,
            scan?.InspectDone ?? 0,
            scan?.InspectTotal ?? 0,
            scan?.FinishedAt,
            scan?.LastError);
    }

    private void StartLibrary()
    {
        var cacheDirectory = CacheDirectory;
        Directory.CreateDirectory(cacheDirectory);
        var database = new LibraryDatabase(Path.Combine(cacheDirectory, "Index.db"));
        var library = new PhotoLibrary(Settings.PhotoRoot, database, new MediaInspector(Ffmpeg));
        _libraryCancellation = new CancellationTokenSource();
        var token = _libraryCancellation.Token;
        Library = library;
        _scanTask = Task.Run(async () =>
        {
            await library.ScanAsync(token);
            if (!token.IsCancellationRequested && Directory.Exists(library.Root))
                library.StartWatching();
        }, token);
    }

    private async Task StopLibraryAsync()
    {
        if (Library is not { } library)
            return;
        _libraryCancellation?.Cancel();
        library.Dispose();
        try
        {
            await _scanTask;
        }
        catch (OperationCanceledException)
        {
        }

        Library = null;
    }

    private async Task StartWebAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = "JeekPhoto",
            ContentRootPath = _paths.AppDirectory,
            Args = [],
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new LogManagerLoggerProvider());
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.ListenAnyIP(Port, listen =>
            {
                listen.Protocols = HttpProtocols.Http1AndHttp2;
                listen.UseHttps(https =>
                {
                    https.ServerCertificate = Certificate;
                    https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                });
            });
        });

        var web = builder.Build();
        web.MapGet("/api/v1/status", () => GetStatus());

        try
        {
            await web.StartAsync();
            _web = web;
            ListenError = "";
            Log.ZLogInformation($"HTTPS listening on port {Port}");
        }
        catch (Exception ex)
        {
            ListenError = ex.Message;
            Log.ZLogError(ex, $"Could not listen on port {Port}");
            await web.DisposeAsync();
        }
    }

    private async Task StopWebAsync()
    {
        if (_web is not { } web)
            return;
        _web = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await web.StopAsync(timeout.Token);
        }
        finally
        {
            await web.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopWebAsync();
        await StopLibraryAsync();
        Certificate.Dispose();
    }
}

public sealed record ServerStatus(
    string ServerName,
    string Version,
    bool Listening,
    int Port,
    string ListenError,
    DateTimeOffset StartedAt,
    int PhotoCount,
    int VideoCount,
    int FolderCount,
    bool Scanning,
    int ScanInspected,
    int ScanToInspect,
    DateTimeOffset? LastScanFinished,
    string? LastScanError);
