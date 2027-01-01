using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Media;

namespace JeekPhoto.Client.Remote;

/// <summary>
/// The browser's source on another computer: the server's HTTPS API, like the phones. Images
/// are kept in two disk caches (thumbnails apart, so viewing many photos never pushes the grid's
/// thumbnails out), lists in a third: when the server cannot be reached, the copy of the last
/// answer is shown.
/// </summary>
public sealed class RemotePhotoSource : IPhotoSource, IBrowserSettingsProvider
{
    private const long ApiCacheBytes = 64L << 20;

    private readonly string _configPath;
    private readonly string _serverCacheTag;
    private readonly DiskCache _thumbs;
    private readonly DiskCache _images;
    private readonly DiskCache _lists;

    public RemotePhotoSource(RemoteConfig config, string dataDirectory, bool manualPinnedForCurrentNetwork = false)
    {
        Config = config;
        _configPath = Path.Combine(dataDirectory, "Pairing.json");
        _serverCacheTag = config.Fingerprint.Trim().ToLowerInvariant() is { Length: >= 8 } fp ? fp[..8] : "";
        CacheDirectory = Path.Combine(dataDirectory, "Cache");
        Connection = new ServerConnection(config, SaveConfig, manualPinnedForCurrentNetwork);
        Connection.StatusChanged += () => StatusChanged?.Invoke();
        Connection.AutoSwitchRequested += next => SwitchServerRequested?.Invoke(next, false);
        _thumbs = new DiskCache(Path.Combine(CacheDirectory, "Thumbs"), () => (long)(CacheLimitBytes * 0.4));
        _images = new DiskCache(Path.Combine(CacheDirectory, "Images"), () => (long)(CacheLimitBytes * 0.6));
        _lists = new DiskCache(Path.Combine(CacheDirectory, "Lists"), () => ApiCacheBytes);
        Offline = new OfflineStore(Path.Combine(dataDirectory, "Offline"), Connection,
            request => (request.Kind == ImageKind.Thumb ? _thumbs : _images).FileOf(CacheKey(request)));
    }

    /// <summary>Folders, days and selections kept on this computer.</summary>
    public OfflineStore Offline { get; }

    /// <summary>Where a pairing is kept in a data directory.</summary>
    public static string ConfigPath(string dataDirectory) => Path.Combine(dataDirectory, "Pairing.json");

    public RemoteConfig Config { get; }

    public ServerConnection Connection { get; }

    public string CacheDirectory { get; }

    private long CacheLimitBytes => (long)(Math.Max(0.1, Config.CacheLimitGb) * (1L << 30));

    /// <summary>The user chose to pair again in the settings; the host shows its pairing window.</summary>
    public event Action? UnpairRequested;

    /// <summary>Switched to another server in the same mesh without re-pairing (<c>isManual</c> pins for current network).</summary>
    public event Action<RemoteConfig, bool>? SwitchServerRequested;

    public void RequestSwitchServer(RemoteConfig nextConfig) => SwitchServerRequested?.Invoke(nextConfig, true);

    /// <summary>Raised when the user toggles automatic update downloads in remote settings.</summary>
    public event Action<bool>? AutoDownloadUpdatesChanged;

    public void SetAutoDownloadUpdates(bool enabled)
    {
        if (Config.AutoDownloadUpdates == enabled)
            return;
        Config.AutoDownloadUpdates = enabled;
        SaveConfig();
        AutoDownloadUpdatesChanged?.Invoke(enabled);
    }

    public void SaveConfig() => Config.Save(_configPath);

    public string Name => Config.ServerName.Length > 0 ? Config.ServerName : "JeekPhoto";

    public bool IsLocal => false;

    public ConnectionStatus Status => Connection.Status;

    public event Action? StatusChanged;

    public void Reconnect() => Connection.Reconnect();

    /// <summary>
    /// A list answer: from the server, keeping a copy; from the copy when the server cannot be
    /// reached. Null for 404.
    /// </summary>
    private async Task<T?> GetAsync<T>(
        string path,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken) where T : class
    {
        var key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{_serverCacheTag}:{path}")));
        try
        {
            using var response = await Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Get, host + path), cancellationToken: cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var value = JsonSerializer.Deserialize(bytes, typeInfo);
            try
            {
                using var copyStream = new MemoryStream(bytes, writable: false);
                (await _lists.StoreAsync(key, copyStream, CancellationToken.None))?.Dispose();
            }
            catch (IOException)
            {
            }
            return value;
        }
        catch (Exception ex) when (IsUnreachable(ex, cancellationToken))
        {
            await using var copy = _lists.Open(key);
            if (copy is null)
                throw ex as PhotoSourceException ?? new PhotoSourceException(ErrorDiagnostics.Format(
                    summary: Localizer.Get(LocKeys.Remote_Unreachable, Name),
                    operation: $"拉取远端数据 (GET {path})",
                    error: ex,
                    target: Name,
                    host: Connection.Host), ex);
            return await JsonSerializer.DeserializeAsync(copy, typeInfo, cancellationToken);
        }
    }

    private static bool IsUnreachable(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or PhotoSourceException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    private async Task<TResult?> PostAsync<TBody, TResult>(
        string path,
        TBody body,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TBody> bodyTypeInfo,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> resultTypeInfo,
        CancellationToken cancellationToken = default) where TResult : class
    {
        using var response = await Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Post, host + path)
        {
            Content = JsonContent.Create(body, bodyTypeInfo),
        }, cancellationToken: cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new PhotoSourceException(await ReadErrorMessageAsync(response, "POST", path));
        return await response.Content.ReadFromJsonAsync(resultTypeInfo, cancellationToken);
    }

    private async Task<string> ReadErrorMessageAsync(HttpResponseMessage response, string? method = null, string? path = null)
    {
        string? rawBody = null;
        string? parsedDetail = null;
        try
        {
            rawBody = await response.Content.ReadAsStringAsync();
            if (!string.IsNullOrWhiteSpace(rawBody))
            {
                using var doc = JsonDocument.Parse(rawBody);
                if (doc.RootElement.TryGetProperty("detail", out var detail) && detail.GetString() is { Length: > 0 } message)
                    parsedDetail = message;
            }
        }
        catch
        {
        }

        var summary = parsedDetail ?? response.StatusCode switch
        {
            HttpStatusCode.UnprocessableEntity => Localizer.Get(LocKeys.Remote_UnsupportedOp),
            HttpStatusCode.Conflict => Localizer.Get(LocKeys.Remote_Conflict),
            _ => Localizer.Get(LocKeys.Remote_ServerError, (int)response.StatusCode),
        };
        var reqMethod = method ?? response.RequestMessage?.Method.Method ?? "HTTP";
        var reqPath = path ?? response.RequestMessage?.RequestUri?.AbsolutePath ?? "";
        var snippet = parsedDetail ?? ErrorDiagnostics.ExtractHttpErrorDetail(rawBody);
        return ErrorDiagnostics.Format(
            summary: summary,
            operation: $"远端请求 ({reqMethod} {reqPath})".Trim(),
            target: Name,
            host: Connection.Host,
            extra: [("响应", snippet is { Length: > 0 } ? $"HTTP {(int)response.StatusCode} · {snippet}" : $"HTTP {(int)response.StatusCode}")]);
    }

    private static string Favorites(bool favorites, char separator = '?') => favorites ? $"{separator}favorites=true" : "";

    public Task<FolderDetail?> GetFolderAsync(long id, bool favorites, CancellationToken cancellationToken = default) =>
        GetAsync($"/api/v1/folders/{id}{Favorites(favorites)}", ApiJsonContext.Default.FolderDetail, cancellationToken);

    public async Task<IReadOnlyList<FolderOption>> GetAllFoldersAsync(CancellationToken cancellationToken = default) =>
        (await GetAsync("/api/v1/folders/all", ApiJsonContext.Default.FolderListResponse, cancellationToken))?.Folders ?? [];

    public async Task<IReadOnlyList<MediaItem>?> GetFolderMediaAsync(long id, bool recursive, bool favorites, CancellationToken cancellationToken = default)
    {
        var query = string.Join("&", new[] { recursive ? "recursive=true" : null, favorites ? "favorites=true" : null }.Where(q => q is not null));
        return (await GetAsync($"/api/v1/folders/{id}/media" + (query.Length > 0 ? "?" + query : ""), ApiJsonContext.Default.MediaListResponse, cancellationToken))?.Items;
    }

    public async Task<IReadOnlyList<DayBucket>> GetDaysAsync(bool favorites, CancellationToken cancellationToken = default) =>
        (await GetAsync($"/api/v1/timeline/days{Favorites(favorites)}", ApiJsonContext.Default.DayListResponse, cancellationToken))?.Days ?? [];

    public async Task<IReadOnlyList<MediaItem>> GetMonthMediaAsync(string month, bool favorites, CancellationToken cancellationToken = default) =>
        (await GetAsync($"/api/v1/timeline/months/{month}{Favorites(favorites)}", ApiJsonContext.Default.MediaListResponse, cancellationToken))?.Items ?? [];

    public async Task<PhonePhotoSourcesResponse> GetPhonePhotoSourcesAsync(CancellationToken cancellationToken = default) =>
        await GetAsync("/api/v1/phone-photos", ApiJsonContext.Default.PhonePhotoSourcesResponse, cancellationToken)
        ?? new PhonePhotoSourcesResponse([]);

    public Task<PhonePhotoDaysResponse?> GetPhonePhotoDaysAsync(string deviceId, SyncCategory category, CancellationToken cancellationToken = default) =>
        GetAsync($"/api/v1/phone-photos/{Uri.EscapeDataString(deviceId)}/days?category={category}", ApiJsonContext.Default.PhonePhotoDaysResponse, cancellationToken);

    public async Task<IReadOnlyList<MediaItem>> GetPhonePhotoMonthMediaAsync(string deviceId, SyncCategory category, string month, CancellationToken cancellationToken = default) =>
        (await GetAsync($"/api/v1/phone-photos/{Uri.EscapeDataString(deviceId)}/media?category={category}&month={Uri.EscapeDataString(month)}", ApiJsonContext.Default.MediaListResponse, cancellationToken))?.Items ?? [];

    public async Task RefreshPhonePhotosAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await Connection.SendAsync(
                host => new HttpRequestMessage(HttpMethod.Post, $"{host}/api/v1/phone-photos/refresh"),
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refresh is best-effort; callers follow up with GetPhonePhotoSourcesAsync.
        }
    }

    public async Task<ServerStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        using var response = await Connection.SendAsync(
            host => new HttpRequestMessage(HttpMethod.Get, host + "/api/v1/status"),
            cancellationToken: cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;
        return await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.ServerStatus, cancellationToken);
    }

    public async Task<ImportFoldersResponse> GetImportFoldersAsync(string year, string? prefix = null, CancellationToken cancellationToken = default)
    {
        var query = $"/api/v1/imports/folders?year={Uri.EscapeDataString(year)}" +
                    (string.IsNullOrWhiteSpace(prefix) ? "" : $"&prefix={Uri.EscapeDataString(prefix)}");
        using var response = await Connection.SendAsync(
            host => new HttpRequestMessage(HttpMethod.Get, host + query),
            cancellationToken: cancellationToken);
        if (!response.IsSuccessStatusCode)
            return new ImportFoldersResponse(year, []);
        return await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.ImportFoldersResponse, cancellationToken)
            ?? new ImportFoldersResponse(year, []);
    }

    public Task<OrganizePhonePhotosResponse?> OrganizePhonePhotosAsync(
        IReadOnlyList<long> ids,
        string? year = null,
        string? folderName = null,
        CancellationToken cancellationToken = default) =>
        PostAsync("/api/v1/phone-photos/organize", new OrganizePhonePhotosRequest(ids, year, folderName), ApiJsonContext.Default.OrganizePhonePhotosRequest, ApiJsonContext.Default.OrganizePhonePhotosResponse, cancellationToken);

    public Task<MediaDetail?> GetMediaDetailAsync(long id, CancellationToken cancellationToken = default) =>
        GetAsync($"/api/v1/media/{id}", ApiJsonContext.Default.MediaDetail, cancellationToken);

    public async Task<IReadOnlyList<MediaItem>> LookupMediaAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default) =>
        (await PostAsync("/api/v1/media/lookup", new MediaLookupRequest(ids), ApiJsonContext.Default.MediaLookupRequest, ApiJsonContext.Default.MediaListResponse, cancellationToken))?.Items ?? [];

    public async Task<SearchResult> SearchAsync(string query, CancellationToken cancellationToken = default) =>
        await GetAsync($"/api/v1/search?q={Uri.EscapeDataString(query)}", ApiJsonContext.Default.SearchResult, cancellationToken) ?? new SearchResult([], [], 0);

    public async Task<PeopleOverview> GetPeopleAsync(CancellationToken cancellationToken = default) =>
        await GetAsync("/api/v1/people", ApiJsonContext.Default.PeopleOverview, cancellationToken) ?? new PeopleOverview(false, 0, false, [], []);

    public async Task<IReadOnlyList<MediaItem>?> GetPersonMediaAsync(string id, CancellationToken cancellationToken = default) =>
        (await GetAsync($"/api/v1/people/{Uri.EscapeDataString(id)}/media", ApiJsonContext.Default.MediaListResponse, cancellationToken))?.Items;

    public async Task<IReadOnlyList<MediaItem>?> GetGroupMediaAsync(long id, CancellationToken cancellationToken = default) =>
        (await GetAsync($"/api/v1/people/groups/{id}/media", ApiJsonContext.Default.MediaListResponse, cancellationToken))?.Items;

    public Task<PersonSummary?> NameGroupAsync(long id, string name) =>
        PostAsync($"/api/v1/people/groups/{id}/name", new NameRequest(name), ApiJsonContext.Default.NameRequest, ApiJsonContext.Default.PersonSummary);

    public Task<PersonSummary?> RenamePersonAsync(string id, string name) =>
        PostAsync($"/api/v1/people/{Uri.EscapeDataString(id)}/rename", new NameRequest(name), ApiJsonContext.Default.NameRequest, ApiJsonContext.Default.PersonSummary);

    public Task<PersonSummary?> RemoveFromPersonAsync(string id, IReadOnlyList<long> mediaIds) =>
        PostAsync($"/api/v1/people/{Uri.EscapeDataString(id)}/remove", new RemoveFacesRequest(mediaIds), ApiJsonContext.Default.RemoveFacesRequest, ApiJsonContext.Default.PersonSummary);

    public async Task<bool> ForgetPersonAsync(string id)
    {
        using var response = await Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Delete, $"{host}/api/v1/people/{Uri.EscapeDataString(id)}"));
        return response.IsSuccessStatusCode;
    }

    public Task<MediaItem?> RotateAsync(long id, int clockwiseDegrees) =>
        PostAsync($"/api/v1/media/{id}/rotate", new RotateRequest(clockwiseDegrees), ApiJsonContext.Default.RotateRequest, ApiJsonContext.Default.MediaItem);

    public Task<MediaItem?> SetFavoriteAsync(long id, bool favorite) =>
        PostAsync($"/api/v1/media/{id}/favorite", new FavoriteRequest(favorite), ApiJsonContext.Default.FavoriteRequest, ApiJsonContext.Default.MediaItem);

    public Task<RenameMediaResponse?> RenameMediaAsync(long id, string newName) =>
        PostAsync($"/api/v1/media/{id}/rename", new RenameMediaRequest(newName), ApiJsonContext.Default.RenameMediaRequest, ApiJsonContext.Default.RenameMediaResponse);

    public Task<MoveMediaResponse?> MoveMediaAsync(IReadOnlyList<long> ids, long? targetFolderId, string? targetRelativePath) =>
        PostAsync("/api/v1/media/move", new MoveMediaRequest(ids, targetFolderId, targetRelativePath), ApiJsonContext.Default.MoveMediaRequest, ApiJsonContext.Default.MoveMediaResponse);

    public async Task<DeleteMediaResponse> DeleteMediaAsync(IReadOnlyList<long> ids) =>
        await PostAsync("/api/v1/media/delete", new DeleteMediaRequest(ids), ApiJsonContext.Default.DeleteMediaRequest, ApiJsonContext.Default.DeleteMediaResponse)
        ?? new DeleteMediaResponse([]);

    public Task<FolderSummary?> RenameFolderAsync(long id, string newName) =>
        PostAsync($"/api/v1/folders/{id}/rename", new RenameFolderRequest(newName), ApiJsonContext.Default.RenameFolderRequest, ApiJsonContext.Default.FolderSummary);

    public Task<FolderSummary?> MoveFolderAsync(long id, long? targetParentFolderId, string? targetParentPath) =>
        PostAsync($"/api/v1/folders/{id}/move", new MoveFolderRequest(targetParentFolderId, targetParentPath), ApiJsonContext.Default.MoveFolderRequest, ApiJsonContext.Default.FolderSummary);

    public async Task<DeleteFolderResponse?> DeleteFolderAsync(long id)
    {
        using var response = await Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Delete, $"{host}/api/v1/folders/{id}"));
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new PhotoSourceException(await ReadErrorMessageAsync(response));
        return await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.DeleteFolderResponse);
    }

    /// <summary>The image's path on the server; the version (and render count) make it cacheable forever.</summary>
    internal static string ImagePath(ImageRequest request)
    {
        var rev = request.ImageRev > 0 ? $"&r={request.ImageRev}" : "";
        return request.Kind switch
        {
            ImageKind.Thumb => $"/api/v1/media/{request.Id}/thumb?v={request.Version}{rev}",
            ImageKind.Preview => $"/api/v1/media/{request.Id}/preview?v={request.Version}{rev}",
            // HEIC comes as JPEG: Avalonia cannot decode it.
            ImageKind.Original => $"/api/v1/media/{request.Id}/original?v={request.Version}&jpeg=true",
            _ => $"/api/v1/faces/{request.Id}/thumb?v={request.Version}",
        };
    }

    private string CacheKey(ImageRequest request) =>
        string.IsNullOrEmpty(_serverCacheTag)
            ? $"{request.Kind}-{request.Id}-{request.Version}-{request.ImageRev}"
            : $"{_serverCacheTag}-{request.Kind}-{request.Id}-{request.Version}-{request.ImageRev}";

    public async Task<Stream?> OpenImageAsync(ImageRequest request, CancellationToken cancellationToken = default)
    {
        if (Offline.FileFor(request) is { } offline)
            return new FileStream(offline, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.Asynchronous);
        var cache = request.Kind == ImageKind.Thumb ? _thumbs : _images;
        var key = CacheKey(request);
        if (cache.Open(key) is { } cached)
            return cached;
        using var response = await Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Get, host + ImagePath(request)),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await cache.StoreAsync(key, content, cancellationToken);
    }

    public async Task<VideoSource?> GetVideoAsync(MediaItem item, CancellationToken cancellationToken = default)
    {
        if (Offline.VideoFileFor(item) is { } offline)
            return new LocalVideo(offline);
        var path = $"/api/v1/media/{item.Id}/video?v={item.Version}";
        using var response = await Connection.SendAsync(host =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, host + path);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            return request;
        }, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (response.StatusCode == HttpStatusCode.Accepted)
            return new PendingVideo(await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.VideoState, cancellationToken) ?? new VideoState("converting", 0));
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength ?? 0;
        if (length <= 0)
            return null;
        return new StreamedVideo(() => new HttpRangeStream(Connection, path, length), length);
    }

    public string? LocalPath(long id) => null;

    /// <summary>Space used by the image caches.</summary>
    public long CacheSize() => _thumbs.Size() + _images.Size();

    public void ClearCache()
    {
        _thumbs.Clear();
        _images.Clear();
    }

    /// <summary>Applies a changed cache limit at once.</summary>
    public void TrimCache()
    {
        _ = Task.Run(() =>
        {
            _thumbs.Trim();
            _images.Trim();
        });
    }

    public object CreateSettings(BrowserViewModel browser) => new RemoteSettingsViewModel(this, browser);

    internal void RequestUnpair() => UnpairRequested?.Invoke();

    public void Dispose()
    {
        Offline.Dispose();
        Connection.Dispose();
    }
}
