using System.IO.Compression;
using System.Net;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Security.Cryptography.X509Certificates;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Content;
using JeekPhoto.Core.Hosting;
using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
using JeekPhoto.Core.People;
using JeekPhoto.Core.Security;
using JeekPhoto.Core.Sync;
using JeekTools;
using JeekTools.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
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
    private LanDiscoveryBeacon? _lanDiscovery;
    private WebApplication? _web;
    private CancellationTokenSource? _libraryCancellation;
    private Task _scanTask = Task.CompletedTask;
    private readonly Lock _scanGate = new();
    private readonly Lock _modelGate = new();
    private bool _modelsStarted;

    public PhotoServer(AppPaths paths, ServerSettings settings, int defaultPort)
    {
        _paths = paths;
        _defaultPort = defaultPort;
        Settings = settings;
        Directory.CreateDirectory(paths.DataDirectory);
        Certificate = ServerCertificate.LoadOrCreate(paths.CertificateFile);
        CertificateFingerprint = ServerCertificate.Fingerprint(Certificate);
        Ffmpeg = new FfmpegTools(paths.AppDirectory);
        Devices = new DeviceStore(paths.DevicesFile);
        Mesh = new MeshStore(paths.MeshFile);
        AppUpdates = new AppUpdates(paths.AndroidDirectory);
        WindowsClient = new WindowsClientUpdates(paths.WindowsDirectory);
        Pairing = new PairingService(Devices);
        LanPairing = new LanPairingService(session => PairingApi.AuthorizeLanDevice(this, session));
        DownloadLinks = new DownloadLinks(paths.DownloadLinksFile);
        Favorites = new FavoriteStore(paths.FavoritesFile);
        PeopleStore = new PeopleStore(paths.PeopleFile);
        Sync = new PhotoSyncService(() => Settings, paths.SyncStateFile, () => Library, paths.SyncIndexDirectory, isEphemeralDevice: Devices.IsEphemeralDevice);
        RootSync = new PhotoRootSyncService(() => Settings, paths.RootSyncIndexDirectory);
        SyncedPhones = CreateSyncedPhoneLibrary(CacheDirectory);
        Devices.Changed += OnDevicesChanged;
        MeshSync = new MeshSyncService(this, paths.MeshJournalFile, paths.MeshRootBaselinesFile, paths.MeshPhoneBaselinesFile);
        Api = new PhotoService(this);
    }

    /// <summary>Bidirectional phone-to-PC photo and screenshot sync.</summary>
    public PhotoSyncService Sync { get; }

    /// <summary>Desktop-to-desktop PhotoRoot sync with strict exclusion of nested phone sync directories.</summary>
    public PhotoRootSyncService RootSync { get; }

    /// <summary>Index and on-demand media serving for phone photos synced to this PC.</summary>
    public SyncedPhoneLibrary SyncedPhones { get; private set; }

    /// <summary>Raised when synced phone sources, status, or indexed items change.</summary>
    public event Action? PhonePhotosChanged;

    private SyncedPhoneLibrary CreateSyncedPhoneLibrary(string cacheDirectory)
    {
        var lib = new SyncedPhoneLibrary(
            cacheDirectory,
            () => Settings,
            Devices.List,
            Sync,
            () => Library,
            new MediaInspector(Ffmpeg),
            new ImageRenderer(Ffmpeg),
            getGovernor: () => Governor,
            peopleStore: PeopleStore)
        {
            Paused = GenerationPaused,
        };
        lib.Changed += OnSyncedPhonesChanged;
        return lib;
    }

    private void OnSyncedPhonesChanged() => PhonePhotosChanged?.Invoke();

    private void OnDevicesChanged()
    {
        Sync.ReloadWatchers(Devices.List());
        SyncedPhones.ReloadSources();
    }

    /// <summary>LAN 2-digit confirmation pairing sessions.</summary>
    public LanPairingService LanPairing { get; }

    /// <summary>Raised after settings are saved and applied.</summary>
    public event Action? SettingsChanged;

    /// <summary>Whether the zero-idle-traffic UDP LAN auto-discovery responder is listening.</summary>
    public bool IsLanDiscoveryListening => _lanDiscovery?.IsListening ?? false;

    /// <summary>UDP port used for LAN auto-discovery probes.</summary>
    public int LanDiscoveryPort => _lanDiscovery?.DiscoveryPort ?? LanDiscoveryBeacon.DefaultPort;

    /// <summary>Worktree-isolated secondary UDP discovery port (Debug builds only; 0 in Release).</summary>
    public int SecondaryLanDiscoveryPort => _lanDiscovery?.SecondaryDiscoveryPort ?? 0;

    private void StartLanDiscovery()
    {
        if (_lanDiscovery is { IsListening: true })
            return;
        _lanDiscovery?.Dispose();
#if DEBUG
        var secondaryPort = Port;
#else
        var secondaryPort = 0;
#endif
        _lanDiscovery = new LanDiscoveryBeacon(
            service: "jeekphoto",
            certificateFingerprint: CertificateFingerprint,
            getAdvertisement: () => (Mesh.GetIdentity().DeviceId, Settings.ServerName, Port, GetAddresses().LanHosts),
            secondaryDiscoveryPort: secondaryPort);
        _lanDiscovery.Start();
    }

    private void StopLanDiscovery()
    {
        _lanDiscovery?.Dispose();
        _lanDiscovery = null;
    }

    /// <summary>What the API answers, for the endpoints and for the PC browser in this process.</summary>
    public PhotoService Api { get; }

    /// <summary>Named people, shared by every phone; outlives the index.</summary>
    public PeopleStore PeopleStore { get; }

    public FavoriteStore Favorites { get; }

    /// <summary>Temporary links to the app download page for phones outside the home network.</summary>
    public DownloadLinks DownloadLinks { get; }

    /// <summary>Current LAN and public addresses advertised to paired phones.</summary>
    public ServerAddresses GetAddresses() => PairingService.GetAddresses(Settings, Port);

    /// <summary>
    /// A new download page link and the URLs to show: through the public host when one is set
    /// (works anywhere), and through this computer's LAN addresses (always open at home).
    /// </summary>
    public (DownloadLink Link, string? PublicUrl, IReadOnlyList<string> LanUrls) CreateDownloadLink()
    {
        var link = DownloadLinks.Create();
        var addresses = GetAddresses();
        var publicUrl = addresses.PublicHost is { Length: > 0 } pub
            ? $"https://{pub}{DownloadPageApi.LinkPath}/{link.Token}"
            : null;
        var lanUrls = addresses.LanHosts.Select(h => $"https://{h}{DownloadPageApi.LanPath}").ToList();
        return (link, publicUrl, lanUrls);
    }

    public DeviceStore Devices { get; }

    /// <summary>Decentralized peer-to-peer mesh identity, keys, directory, and revocations.</summary>
    public MeshStore Mesh { get; }

    /// <summary>Peer-to-peer mesh pairing, auto-authorization, gossip, and metadata sync.</summary>
    public MeshSyncService MeshSync { get; }

    /// <summary>Revokes a paired device locally and records a mesh-wide revocation tombstone for persisted devices.</summary>
    public bool RevokeDevice(string deviceId)
    {
        var wasEphemeral = Devices.IsEphemeralDevice(deviceId);
        var revokedLocal = Devices.Revoke(deviceId);
        Sync.RemoveDeviceStatus(deviceId);
        MeshSync.OnDeviceRevoked(deviceId);
        if (!wasEphemeral)
        {
            Mesh.RecordRevocation(deviceId);
            MeshSync.ScheduleBackgroundGossip();
        }

        return revokedLocal;
    }

    /// <summary>The Android app offered to phones for self-update.</summary>
    public AppUpdates AppUpdates { get; private set; }

    /// <summary>Optional bounded refresh callback invoked before serving /api/v1/app when using the default APK directory.</summary>
    public Func<CancellationToken, Task>? RefreshAppUpdateAsync { get; set; }

    internal bool UsesDefaultAppUpdatesDirectory =>
        string.Equals(AppUpdates.Directory, _paths.AndroidDirectory, StringComparison.OrdinalIgnoreCase);

#if DEBUG
    /// <summary>Swap only the Debug instance's update source; never overwrite deployed APKs.</summary>
    public void SetAppUpdateSourceForTesting(string? directory) =>
        AppUpdates = new AppUpdates(directory ?? _paths.AndroidDirectory);

    private string? _importRootOverride;
    private bool _photoRootTestActive;
    private string? _savedPhotoRootForTest;
    private string? _savedCacheDirectoryForTest;
    private string? _testCacheDirectory;

    /// <summary>Redirect phone photo imports to an isolated test directory so D:\Photo is untouched during tests.</summary>
    public void SetImportRootForTesting(string? directory) =>
        _importRootOverride = string.IsNullOrWhiteSpace(directory) ? null : Path.GetFullPath(directory);

    public bool IsImportRootOverridden => _importRootOverride is not null;

    public bool IsPhotoRootTestActive => _photoRootTestActive;

    /// <summary>
    /// Temporarily overrides PhotoRoot (with an isolated temp CacheDirectory so real Index.db and Settings.json
    /// are never touched) and restarts Library for Debug tests. Pass empty/null to simulate unconfigured PhotoRoot.
    /// </summary>
    public async Task SetPhotoRootForTestingAsync(string? directory)
    {
        var entering = !_photoRootTestActive;
        if (entering)
        {
            _savedPhotoRootForTest = Settings.PhotoRoot;
            _savedCacheDirectoryForTest = Settings.CacheDirectory;
            _testCacheDirectory = Path.Combine(Path.GetTempPath(), $"JeekPhotoRootTest_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_testCacheDirectory);
            _photoRootTestActive = true;
        }

        var next = Settings.Clone();
        next.PhotoRoot = directory?.Trim() ?? "";
        next.CacheDirectory = _testCacheDirectory!;
        await ApplySettingsCoreAsync(next);
        if (entering)
            await SyncedPhones.RefreshAsync();
    }

    /// <summary>Restores the real PhotoRoot and CacheDirectory after a Debug test without modifying Settings.json.</summary>
    public async Task ResetPhotoRootTestAsync()
    {
        if (!_photoRootTestActive)
            return;
        var restoreRoot = _savedPhotoRootForTest ?? "";
        var restoreCache = _savedCacheDirectoryForTest ?? "";
        var tempCache = _testCacheDirectory;
        var next = Settings.Clone();
        next.PhotoRoot = restoreRoot;
        next.CacheDirectory = restoreCache;
        try
        {
            await ApplySettingsCoreAsync(next);
        }
        finally
        {
            _photoRootTestActive = false;
            _savedPhotoRootForTest = null;
            _savedCacheDirectoryForTest = null;
            _testCacheDirectory = null;
            if (!string.IsNullOrWhiteSpace(tempCache) && Directory.Exists(tempCache))
            {
                try
                {
                    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                    Directory.Delete(tempCache, recursive: true);
                }
                catch { /* best-effort temp cleanup */ }
            }
        }
    }

    public string ResolveImportRoot() => _importRootOverride ?? Library?.Root ?? Settings.PhotoRoot;
#else
    public bool IsImportRootOverridden => false;

    public string ResolveImportRoot() => Library?.Root ?? Settings.PhotoRoot;
#endif

    /// <summary>True when a photo library directory is configured and currently exists on disk.</summary>
    public bool IsPhotoRootConfigured => Library?.HasValidRoot
        ?? Directory.Exists(ServerSettings.NormalizePhotoRoot(Settings.PhotoRoot));

    /// <summary>The standalone PC client offered for download and self-update.</summary>
    public WindowsClientUpdates WindowsClient { get; }

    public PairingService Pairing { get; }

    public AccessGuard Guard { get; } = new();

    private long _lastPhoneRequestTicks;
    private int _activeApiRequests;

    /// <summary>When a paired phone last made a request; drives the sleep guard.</summary>
    public DateTimeOffset? LastPhoneRequest =>
        Interlocked.Read(ref _lastPhoneRequestTicks) is var ticks and > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero).ToLocalTime() : null;

    /// <summary>Number of authenticated non-SSE client HTTP requests currently in flight.</summary>
    public int ActiveApiRequests => Volatile.Read(ref _activeApiRequests);

    internal void MarkPhoneRequest() => Interlocked.Exchange(ref _lastPhoneRequestTicks, DateTimeOffset.UtcNow.UtcTicks);

    internal void BeginApiRequest() => Interlocked.Increment(ref _activeApiRequests);

    internal void EndApiRequest() => Interlocked.Decrement(ref _activeApiRequests);

    /// <summary>
    /// A pairing QR code payload. <paramref name="hosts"/> overrides the advertised addresses
    /// (the Android emulator reaches the host as 10.0.2.2).
    /// </summary>
    public PairingOffer CreatePairingOffer(IReadOnlyList<string>? hosts = null, bool ephemeral = false)
    {
        if (hosts is not null)
            return Pairing.CreateOffer(Settings.ServerName, hosts, CertificateFingerprint, ephemeral: ephemeral);
        var addresses = GetAddresses();
        return Pairing.CreateOffer(Settings.ServerName, addresses.AllHosts, CertificateFingerprint, addresses.LanHosts, ephemeral: ephemeral);
    }

    public FfmpegTools Ffmpeg { get; }

    /// <summary>Index of the current photo root; replaced when the root or cache moves.</summary>
    public PhotoLibrary? Library { get; private set; }

    /// <summary>Generated images of the current library.</summary>
    public ImageService? Images { get; private set; }

    /// <summary>Conversion of videos phones cannot play.</summary>
    public VideoService? Videos { get; private set; }

    /// <summary>Lossless rotation of photos in the current library.</summary>
    public PhotoRotator? Rotator { get; private set; }

    /// <summary>Renaming, moving and deleting media and folders in the current library.</summary>
    public LibraryManager? Manager { get; private set; }

    /// <summary>Search by what photos show (CLIP); inactive without the model.</summary>
    public ContentSearch? Content { get; private set; }

    /// <summary>Faces and named people; inactive without the face models.</summary>
    public PeopleService? People { get; private set; }

    /// <summary>Throttles background generation by user activity; set by the host before StartAsync.</summary>
    public IWorkloadGovernor Governor { get; set; } = new FixedGovernor();

    private volatile bool _generationPaused;

    /// <summary>Pauses background generation (requests from phones are still served).</summary>
    public bool GenerationPaused
    {
        get => _generationPaused;
        set
        {
            _generationPaused = value;
            if (Images is { } images)
            {
                images.Paused = value;
                images.Wake();
            }

            if (Videos is { } videos)
            {
                videos.Paused = value;
                videos.Wake();
            }

            if (Content is { } content)
            {
                content.Paused = value;
                content.Wake();
            }

            if (People is { } people)
            {
                people.Paused = value;
                people.Wake();
            }

            SyncedPhones.Paused = value;
            SyncedPhones.WakeRender();
        }
    }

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
        Sync.ReloadWatchers(Devices.List());
        RootSync.Reload();
        SyncedPhones.StartBackgroundScan();
        if (Settings.ServerEnabled)
        {
            StartLanDiscovery();
            await StartWebAsync();
            MeshSync.StartBackgroundLoop();
        }
        else
        {
            ListenError = "";
        }
    }

    /// <summary>Applies new settings, restarting the parts they affect.</summary>
    public async Task ApplySettingsAsync(ServerSettings settings)
    {
        var next = settings.Clone();
        var rawRoot = (next.PhotoRoot ?? "").Trim();
        var root = ServerSettings.NormalizePhotoRoot(rawRoot);
        if (rawRoot.Length > 0 && root.Length == 0)
            throw new ArgumentException("照片根目录无效，请使用完整的绝对路径。", nameof(settings));
        var changed = !string.Equals(root, ServerSettings.NormalizePhotoRoot(Settings.PhotoRoot), StringComparison.OrdinalIgnoreCase);
        var missing = root.Length > 0 && !Directory.Exists(root);
        if (root.Length > 0 && (changed || missing))
        {
            // Validate the destination before replacing the saved settings or stopping the active index.
            Directory.CreateDirectory(root);
        }
        next.PhotoRoot = root;
#if DEBUG
        // A settings window opened before the override may still submit the real cache path.
        if (_photoRootTestActive)
            next.CacheDirectory = _testCacheDirectory!;
        else
#endif
            next.Save(_paths);
        await ApplySettingsCoreAsync(next, recreatedRoot: missing);
    }

    private async Task ApplySettingsCoreAsync(ServerSettings settings, bool recreatedRoot = false)
    {
        var wasEnabled = Settings.ServerEnabled;
        var nowEnabled = settings.ServerEnabled;
        var portChanged = settings.Port != Settings.Port;
        var cacheChanged = !string.Equals(settings.CacheDirectory, Settings.CacheDirectory, StringComparison.OrdinalIgnoreCase);
        var prevPhotoRootConfigured = IsPhotoRootConfigured;
        var prevExcluded = Settings.GetExcludedPhoneRelativeDirectories();
        var nextExcluded = settings.GetExcludedPhoneRelativeDirectories();
        var excludedChanged = !prevExcluded.SequenceEqual(nextExcluded, StringComparer.OrdinalIgnoreCase);
        var restartLibrary = recreatedRoot || cacheChanged
            || !string.Equals(settings.PhotoRoot, Settings.PhotoRoot, StringComparison.OrdinalIgnoreCase);
        Settings = settings;
        Sync.ReloadWatchers(Devices.List());
        RootSync.Reload();
        if (restartLibrary)
            await StopLibraryAsync();

        if (cacheChanged)
        {
            var oldSynced = SyncedPhones;
#if DEBUG
            var preservedTestDevices = oldSynced.GetTestDevicesForTesting();
#endif
            oldSynced.Changed -= OnSyncedPhonesChanged;
            SyncedPhones = CreateSyncedPhoneLibrary(CacheDirectory);
#if DEBUG
            if (preservedTestDevices is not null)
                SyncedPhones.SetTestDevicesForTesting(preservedTestDevices, triggerReload: false);
#endif
            oldSynced.Dispose();
        }

        if (restartLibrary)
            StartLibrary();
        else if (excludedChanged && Library is { HasValidRoot: true })
            _ = RescanAsync();

        if (cacheChanged)
        {
            SyncedPhones.StartBackgroundScan();
            PhonePhotosChanged?.Invoke();
        }
        else
        {
            SyncedPhones.ReloadSources();
            if (restartLibrary || prevPhotoRootConfigured != IsPhotoRootConfigured)
                PhonePhotosChanged?.Invoke();
        }

        if (!nowEnabled)
        {
            MeshSync.StopBackgroundLoop();
            StopLanDiscovery();
            await StopWebAsync();
            ListenError = "";
        }
        else if (!wasEnabled || !IsRunning || portChanged)
        {
            await StopWebAsync();
            if (portChanged)
                StopLanDiscovery();
            StartLanDiscovery();
            await StartWebAsync();
            MeshSync.StartBackgroundLoop();
        }

        SettingsChanged?.Invoke();
    }

    /// <summary>Starts a full reconcile unless one is already running.</summary>
    public Task RescanAsync()
    {
        lock (_scanGate)
        {
            if (Library is not { } library || _libraryCancellation is not { IsCancellationRequested: false } cts)
                return _scanTask;
            if (!_scanTask.IsCompleted)
                return _scanTask;
            var token = cts.Token;
            _scanTask = Task.Run(() => library.ScanAsync(token), token);
            return _scanTask;
        }
    }

    public ServerStatus GetStatus()
    {
        var allowRefresh = !GenerationPaused && Governor.AllowedParallelism(1) > 0;
        var counts = Library?.GetCounts(allowRefresh) ?? default;
        var scan = Library?.State;
        var addresses = GetAddresses();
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
            scan?.LastError,
            Images?.CountPending() ?? 0,
            Images?.GeneratedCount ?? 0,
            Images?.FailedCount ?? 0,
            Images?.RunningWorkers ?? 0,
            GenerationPaused,
            Videos?.CountPending() ?? 0,
            Content?.Available ?? false,
            Content?.CountPending() ?? 0,
            Content?.IndexedCount ?? 0,
            Content?.Device ?? "",
            People?.Available ?? false,
            People?.CountPending() ?? 0,
            People?.FaceCount ?? 0,
            People?.People.Count ?? 0,
            People?.Groups.Count ?? 0,
            People?.Grouping ?? false,
            People?.Device ?? "",
            OfferedAppVersion(),
            addresses.LanHosts,
            addresses.PublicHost,
            Settings.ServerEnabled,
            IsPhotoRootConfigured,
            Settings.PhoneSyncEnabled);
    }

    private string? OfferedAppVersion() => AppUpdates.Current()?.Release.VersionCode.ToString();

    private void StartLibrary()
    {
        var cacheDirectory = CacheDirectory;
        Directory.CreateDirectory(cacheDirectory);
        var database = new LibraryDatabase(Path.Combine(cacheDirectory, "Index.db"));
        var library = new PhotoLibrary(
            Settings.PhotoRoot,
            database,
            new MediaInspector(Ffmpeg),
            Favorites,
            () => Settings.GetExcludedPhoneRelativeDirectories())
        {
            BackgroundPaused = () => GenerationPaused || Governor.AllowedParallelism(1) == 0,
        };
        var images = new ImageService(cacheDirectory, library, new ImageRenderer(Ffmpeg), Governor, () => Settings.MaxParallelism)
        {
            Paused = GenerationPaused,
        };
        var videos = new VideoService(cacheDirectory, library, Ffmpeg, Governor) { Paused = GenerationPaused };
        var content = new ContentSearch(_paths.ContentModelDirectory, library, images, Governor, SyncedPhones) { Paused = GenerationPaused };
        var people = new PeopleService(_paths.FaceModelDirectory, PeopleStore, library, images, Governor, SyncedPhones) { Paused = GenerationPaused };
        people.FacesChanged += MeshSync.OnLocalFacesChanged;
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        lock (_scanGate)
        {
            _libraryCancellation = cts;
            Library = library;
            Images = images;
            Videos = videos;
            lock (_modelGate)
            {
                Content = content;
                People = people;
                _modelsStarted = false;
            }

            Rotator = new PhotoRotator(library, images);
            Manager = new LibraryManager(library, Favorites, PeopleStore, () => People);
            _scanTask = Task.Run(async () =>
            {
                await library.ScanAsync(token);
                if (token.IsCancellationRequested)
                    return;
                if (library.HasValidRoot)
                    library.StartWatching();
                images.Start();
                videos.Start();
                // Started through the properties: ReloadModels may have replaced them during the scan.
                lock (_modelGate)
                {
                    if (token.IsCancellationRequested || Library != library)
                        return;
                    Content?.Start();
                    People?.Start();
                    _modelsStarted = true;
                }
            }, token);
        }
    }

    /// <summary>
    /// Picks up models installed while the server runs: content search and people that have no
    /// model yet are created again, so the new model loads without restarting the library.
    /// </summary>
    public void ReloadModels()
    {
        lock (_modelGate)
        {
            if (Library is not { } library || Images is not { } images)
                return;
            if (Content is not { Available: true } && ClipModel.IsInstalled(_paths.ContentModelDirectory))
            {
                var old = Content;
                var content = new ContentSearch(_paths.ContentModelDirectory, library, images, Governor, SyncedPhones) { Paused = GenerationPaused };
                Content = content;
                old?.Dispose();
                if (_modelsStarted)
                    content.Start();
            }

            if (People is not { Available: true } && FaceModel.IsInstalled(_paths.FaceModelDirectory))
            {
                var old = People;
                if (old is not null)
                    old.FacesChanged -= MeshSync.OnLocalFacesChanged;
                var people = new PeopleService(_paths.FaceModelDirectory, PeopleStore, library, images, Governor, SyncedPhones) { Paused = GenerationPaused };
                people.FacesChanged += MeshSync.OnLocalFacesChanged;
                People = people;
                old?.Dispose();
                if (_modelsStarted)
                    people.Start();
            }
        }
    }

    private async Task StopLibraryAsync()
    {
        PhotoLibrary? library;
        CancellationTokenSource? cts;
        Task scanTask;
        lock (_scanGate)
        {
            library = Library;
            if (library is null)
                return;
            Library = null;
            cts = _libraryCancellation;
            _libraryCancellation = null;
            scanTask = _scanTask;
            _scanTask = Task.CompletedTask;
        }

        cts?.Cancel();
        try
        {
            await scanTask;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Initial library scan ended with an error during shutdown");
        }

        Rotator = null;
        Manager = null;
        lock (_modelGate)
        {
            Content?.Dispose();
            Content = null;
            if (People is { } people)
            {
                people.FacesChanged -= MeshSync.OnLocalFacesChanged;
                people.Dispose();
            }
            People = null;
            _modelsStarted = false;
        }

        Images?.Dispose();
        Images = null;
        Videos?.Dispose();
        Videos = null;
        library.Dispose();
        library.Database.Dispose();
        cts?.Dispose();
    }

    private async Task StartWebAsync()
    {
        var web = BuildWebApplication(kestrel => kestrel.ListenAnyIP(Port, listen =>
        {
            listen.Protocols = HttpProtocols.Http1AndHttp2;
            listen.Use(next => context => ProxyProtocolV2.HandleConnectionAsync(context, next));
            listen.UseHttps(https =>
            {
                https.ServerCertificate = Certificate;
                https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
            });
        }), exposeOpenApi: false);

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

    /// <summary>The request pipeline, shared by the HTTPS endpoint and the OpenAPI export.</summary>
    private WebApplication BuildWebApplication(Action<KestrelServerOptions> listen, bool exposeOpenApi)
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
            listen(kestrel);
        });
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, ApiJsonContext.Default);
            // Numbers are numbers: the web default also accepts strings, which turns every
            // number in the OpenAPI document into "integer or string".
            options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
            // A JSON API, never embedded in HTML: keep Chinese titles readable and compact.
            options.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        });
        builder.Services.AddResponseCompression(options =>
        {
            // Only list bodies are compressed; images and video are already compressed.
            options.EnableForHttps = true;
            options.MimeTypes = ["application/json"];
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
        });
        builder.Services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
        builder.Services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
        if (exposeOpenApi)
        {
            builder.Services.AddOpenApi("v1", options =>
            {
                // 3.0 rather than 3.1: openapi-generator's Kotlin client is most reliable with it.
                options.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_0;
                // Non-nullable properties are always present; mark them required so generated
                // clients get non-null fields.
                options.AddSchemaTransformer((schema, context, _) =>
                {
                    if (context.JsonTypeInfo.Kind == System.Text.Json.Serialization.Metadata.JsonTypeInfoKind.Object
                        && schema.Properties is { Count: > 0 } properties)
                    {
                        foreach (var property in context.JsonTypeInfo.Properties)
                        {
                            if (!property.IsGetNullable && properties.ContainsKey(property.Name))
                                (schema.Required ??= new HashSet<string>()).Add(property.Name);
                        }
                    }

                    return Task.CompletedTask;
                });
                options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "JeekPhoto API";
                document.Info.Version = "v1";
                document.Servers?.Clear();
                return Task.CompletedTask;
            });
            });
        }

        var web = builder.Build();
        PairingApi.UseTokenCheck(web, this, exposeOpenApi);
        web.UseResponseCompression();
        PairingApi.Map(web, this);
        MeshApi.Map(web, this);
        PhotoApi.Map(web, this);
        MediaFileApi.Map(web, this);
        PeopleApi.Map(web, this);
        ImportApi.Map(web, this);
        SyncApi.Map(web, this);
        PhonePhotosApi.Map(web, this);
        AppUpdateApi.Map(web, this);
        DownloadPageApi.Map(web, this);
        if (exposeOpenApi)
            web.MapOpenApi("/openapi/{documentName}.json");
        return web;
    }

    /// <summary>Writes the OpenAPI document of the API to a file (api/openapi.json).</summary>
    public async Task ExportOpenApiAsync(string outputPath)
    {
        var web = BuildWebApplication(kestrel => kestrel.Listen(IPAddress.Loopback, 0), exposeOpenApi: true);
        await web.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(web.Urls.First()) };
            var json = await client.GetStringAsync("/openapi/v1.json");
            var formatted = JsonNode.Parse(json)!.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            await File.WriteAllTextAsync(outputPath, formatted.ReplaceLineEndings("\n") + "\n");
        }
        finally
        {
            await web.StopAsync();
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
        Devices.Changed -= OnDevicesChanged;
        MeshSync.Dispose();
        StopLanDiscovery();
        await StopWebAsync();
        await StopLibraryAsync();
        SyncedPhones.Changed -= OnSyncedPhonesChanged;
        SyncedPhones.Dispose();
        RootSync.Dispose();
        Sync.Dispose();
        Certificate.Dispose();
    }
}
