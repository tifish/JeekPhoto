using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JeekPhoto.Client.ViewModels;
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
    private readonly DiskCache _thumbs;
    private readonly DiskCache _images;
    private readonly DiskCache _lists;

    public RemotePhotoSource(RemoteConfig config, string dataDirectory)
    {
        Config = config;
        _configPath = Path.Combine(dataDirectory, "Pairing.json");
        CacheDirectory = Path.Combine(dataDirectory, "Cache");
        Connection = new ServerConnection(config, SaveConfig);
        Connection.StatusChanged += () => StatusChanged?.Invoke();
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
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        var key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(path)));
        try
        {
            using var response = await Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Get, host + path), cancellationToken: cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var value = JsonSerializer.Deserialize<T>(bytes, ApiJson.Options);
            (await _lists.StoreAsync(key, new MemoryStream(bytes), CancellationToken.None))?.Dispose();
            return value;
        }
        catch (Exception ex) when (IsUnreachable(ex, cancellationToken))
        {
            await using var copy = _lists.Open(key);
            if (copy is null)
                throw ex as PhotoSourceException ?? new PhotoSourceException($"无法连接服务器 {Name}", ex);
            return await JsonSerializer.DeserializeAsync<T>(copy, ApiJson.Options, cancellationToken);
        }
    }

    private static bool IsUnreachable(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or PhotoSourceException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    private async Task<TResult?> PostAsync<TBody, TResult>(string path, TBody body) where TResult : class
    {
        using var response = await Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Post, host + path)
        {
            Content = JsonContent.Create(body, options: ApiJson.Options),
        });
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new PhotoSourceException(await ReadErrorMessageAsync(response));
        return await response.Content.ReadFromJsonAsync<TResult>(ApiJson.Options);
    }

    private static async Task<string> ReadErrorMessageAsync(HttpResponseMessage response)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync();
            if (!string.IsNullOrWhiteSpace(text))
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("detail", out var detail) && detail.GetString() is { Length: > 0 } message)
                    return message;
            }
        }
        catch
        {
        }

        return response.StatusCode switch
        {
            HttpStatusCode.UnprocessableEntity => "这种格式不支持该操作",
            HttpStatusCode.Conflict => "文件刚刚变过或存在同名冲突，稍后再试",
            _ => $"服务器出错（HTTP {(int)response.StatusCode}）",
        };
    }

    private static string Favorites(bool favorites, char separator = '?') => favorites ? $"{separator}favorites=true" : "";

    public Task<FolderDetail?> GetFolderAsync(long id, bool favorites, CancellationToken cancellationToken = default) =>
        GetAsync<FolderDetail>($"/api/v1/folders/{id}{Favorites(favorites)}", cancellationToken);

    public async Task<IReadOnlyList<FolderOption>> GetAllFoldersAsync(CancellationToken cancellationToken = default) =>
        (await GetAsync<FolderListResponse>("/api/v1/folders/all", cancellationToken))?.Folders ?? [];

    public async Task<IReadOnlyList<MediaItem>?> GetFolderMediaAsync(long id, bool recursive, bool favorites, CancellationToken cancellationToken = default)
    {
        var query = string.Join("&", new[] { recursive ? "recursive=true" : null, favorites ? "favorites=true" : null }.Where(q => q is not null));
        return (await GetAsync<MediaListResponse>($"/api/v1/folders/{id}/media" + (query.Length > 0 ? "?" + query : ""), cancellationToken))?.Items;
    }

    public async Task<IReadOnlyList<DayBucket>> GetDaysAsync(bool favorites, CancellationToken cancellationToken = default) =>
        (await GetAsync<DayListResponse>($"/api/v1/timeline/days{Favorites(favorites)}", cancellationToken))?.Days ?? [];

    public async Task<IReadOnlyList<MediaItem>> GetMonthMediaAsync(string month, bool favorites, CancellationToken cancellationToken = default) =>
        (await GetAsync<MediaListResponse>($"/api/v1/timeline/months/{month}{Favorites(favorites)}", cancellationToken))?.Items ?? [];

    public Task<MediaDetail?> GetMediaDetailAsync(long id, CancellationToken cancellationToken = default) =>
        GetAsync<MediaDetail>($"/api/v1/media/{id}", cancellationToken);

    public async Task<IReadOnlyList<MediaItem>> LookupMediaAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default) =>
        (await PostAsync<MediaLookupRequest, MediaListResponse>("/api/v1/media/lookup", new MediaLookupRequest(ids)))?.Items ?? [];

    public async Task<SearchResult> SearchAsync(string query, CancellationToken cancellationToken = default) =>
        await GetAsync<SearchResult>($"/api/v1/search?q={Uri.EscapeDataString(query)}", cancellationToken) ?? new SearchResult([], [], 0);

    public async Task<PeopleOverview> GetPeopleAsync(CancellationToken cancellationToken = default) =>
        await GetAsync<PeopleOverview>("/api/v1/people", cancellationToken) ?? new PeopleOverview(false, 0, false, [], []);

    public async Task<IReadOnlyList<MediaItem>?> GetPersonMediaAsync(string id, CancellationToken cancellationToken = default) =>
        (await GetAsync<MediaListResponse>($"/api/v1/people/{Uri.EscapeDataString(id)}/media", cancellationToken))?.Items;

    public async Task<IReadOnlyList<MediaItem>?> GetGroupMediaAsync(long id, CancellationToken cancellationToken = default) =>
        (await GetAsync<MediaListResponse>($"/api/v1/people/groups/{id}/media", cancellationToken))?.Items;

    public Task<PersonSummary?> NameGroupAsync(long id, string name) =>
        PostAsync<NameRequest, PersonSummary>($"/api/v1/people/groups/{id}/name", new NameRequest(name));

    public Task<PersonSummary?> RenamePersonAsync(string id, string name) =>
        PostAsync<NameRequest, PersonSummary>($"/api/v1/people/{Uri.EscapeDataString(id)}/rename", new NameRequest(name));

    public Task<PersonSummary?> RemoveFromPersonAsync(string id, IReadOnlyList<long> mediaIds) =>
        PostAsync<RemoveFacesRequest, PersonSummary>($"/api/v1/people/{Uri.EscapeDataString(id)}/remove", new RemoveFacesRequest(mediaIds));

    public async Task<bool> ForgetPersonAsync(string id)
    {
        using var response = await Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Delete, $"{host}/api/v1/people/{Uri.EscapeDataString(id)}"));
        return response.IsSuccessStatusCode;
    }

    public Task<MediaItem?> RotateAsync(long id, int clockwiseDegrees) =>
        PostAsync<RotateRequest, MediaItem>($"/api/v1/media/{id}/rotate", new RotateRequest(clockwiseDegrees));

    public Task<MediaItem?> SetFavoriteAsync(long id, bool favorite) =>
        PostAsync<FavoriteRequest, MediaItem>($"/api/v1/media/{id}/favorite", new FavoriteRequest(favorite));

    public Task<RenameMediaResponse?> RenameMediaAsync(long id, string newName) =>
        PostAsync<RenameMediaRequest, RenameMediaResponse>($"/api/v1/media/{id}/rename", new RenameMediaRequest(newName));

    public Task<MoveMediaResponse?> MoveMediaAsync(IReadOnlyList<long> ids, long? targetFolderId, string? targetRelativePath) =>
        PostAsync<MoveMediaRequest, MoveMediaResponse>("/api/v1/media/move", new MoveMediaRequest(ids, targetFolderId, targetRelativePath));

    public async Task<DeleteMediaResponse> DeleteMediaAsync(IReadOnlyList<long> ids) =>
        await PostAsync<DeleteMediaRequest, DeleteMediaResponse>("/api/v1/media/delete", new DeleteMediaRequest(ids))
        ?? new DeleteMediaResponse([]);

    public Task<FolderSummary?> RenameFolderAsync(long id, string newName) =>
        PostAsync<RenameFolderRequest, FolderSummary>($"/api/v1/folders/{id}/rename", new RenameFolderRequest(newName));

    public Task<FolderSummary?> MoveFolderAsync(long id, long? targetParentFolderId, string? targetParentPath) =>
        PostAsync<MoveFolderRequest, FolderSummary>($"/api/v1/folders/{id}/move", new MoveFolderRequest(targetParentFolderId, targetParentPath));

    public async Task<DeleteFolderResponse?> DeleteFolderAsync(long id)
    {
        using var response = await Connection.SendAsync(host => new HttpRequestMessage(HttpMethod.Delete, $"{host}/api/v1/folders/{id}"));
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new PhotoSourceException(await ReadErrorMessageAsync(response));
        return await response.Content.ReadFromJsonAsync<DeleteFolderResponse>(ApiJson.Options);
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

    private static string CacheKey(ImageRequest request) => $"{request.Kind}-{request.Id}-{request.Version}-{request.ImageRev}";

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
            return new PendingVideo(await response.Content.ReadFromJsonAsync<VideoState>(ApiJson.Options, cancellationToken) ?? new VideoState("converting", 0));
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

    public void Dispose() => Connection.Dispose();
}
