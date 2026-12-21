using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Imaging;

namespace JeekPhoto.Services;

/// <summary>
/// The browser's source on the server computer: the same answers as the HTTPS API, read in
/// process through <see cref="PhotoService"/>. Images are the cache's files and the originals
/// the library's own, opened directly; videos play from the original file in any format.
/// </summary>
public sealed class LocalPhotoSource : IPhotoSource
{
    private readonly PhotoServer _server;
    private readonly Action _phonePhotosChangedHandler;

    public LocalPhotoSource(PhotoServer server)
    {
        _server = server;
        _phonePhotosChangedHandler = () => PhonePhotosChanged?.Invoke();
        _server.PhonePhotosChanged += _phonePhotosChangedHandler;
    }

    private PhotoService Api => _server.Api;

    public string Name => _server.Settings.ServerName;

    public bool IsLocal => true;

    public ConnectionStatus Status => ConnectionStatus.Connected;

    public event Action? StatusChanged
    {
        add { }
        remove { }
    }

    public event Action? PhonePhotosChanged;

    public void Reconnect()
    {
    }

    // Index queries run on the thread pool, off the UI thread.
    private static Task<T> Run<T>(Func<T> query, CancellationToken cancellationToken = default) => Task.Run(query, cancellationToken);

    public Task<FolderDetail?> GetFolderAsync(long id, bool favorites, CancellationToken cancellationToken = default) =>
        Run(() => Api.GetFolder(id, favorites), cancellationToken);

    public Task<IReadOnlyList<FolderOption>> GetAllFoldersAsync(CancellationToken cancellationToken = default) =>
        Run(Api.GetAllFolders, cancellationToken);

    public Task<IReadOnlyList<MediaItem>?> GetFolderMediaAsync(long id, bool recursive, bool favorites, CancellationToken cancellationToken = default) =>
        Run(() => Api.GetFolderMedia(id, recursive, favorites), cancellationToken);

    public Task<IReadOnlyList<DayBucket>> GetDaysAsync(bool favorites, CancellationToken cancellationToken = default) =>
        Run(() => Api.GetDays(favorites), cancellationToken);

    public Task<IReadOnlyList<MediaItem>> GetMonthMediaAsync(string month, bool favorites, CancellationToken cancellationToken = default) =>
        Run(() => Api.GetMonthMedia(month, favorites), cancellationToken);

    public Task<PhonePhotoSourcesResponse> GetPhonePhotoSourcesAsync(CancellationToken cancellationToken = default) =>
        Run(Api.GetPhonePhotoSources, cancellationToken);

    public Task<PhonePhotoDaysResponse?> GetPhonePhotoDaysAsync(string deviceId, SyncCategory category, CancellationToken cancellationToken = default) =>
        Run(() => Api.GetPhonePhotoDays(deviceId, category), cancellationToken);

    public Task<IReadOnlyList<MediaItem>> GetPhonePhotoMonthMediaAsync(string deviceId, SyncCategory category, string month, CancellationToken cancellationToken = default) =>
        Run(() => Api.GetPhonePhotoMonthMedia(deviceId, category, month) ?? [], cancellationToken);

    public Task RefreshPhonePhotosAsync(CancellationToken cancellationToken = default) =>
        Api.RefreshPhonePhotosAsync(cancellationToken);

    public Task<ServerStatus?> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Run<ServerStatus?>(Api.GetStatus, cancellationToken);

    public Task<ImportFoldersResponse> GetImportFoldersAsync(string year, string? prefix = null, CancellationToken cancellationToken = default) =>
        Run(() => Api.GetImportFolders(year, prefix), cancellationToken);

    public Task<OrganizePhonePhotosResponse?> OrganizePhonePhotosAsync(
        IReadOnlyList<long> ids,
        string? year = null,
        string? folderName = null,
        CancellationToken cancellationToken = default) =>
        RunMutation(() => Api.OrganizePhonePhotosAsync(ids, year, folderName, cancellationToken));

    public Task<MediaDetail?> GetMediaDetailAsync(long id, CancellationToken cancellationToken = default) =>
        Run(() => Api.GetMediaDetail(id), cancellationToken);

    public Task<IReadOnlyList<MediaItem>> LookupMediaAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default) =>
        Run(() => Api.LookupMedia(ids), cancellationToken);

    public Task<SearchResult> SearchAsync(string query, CancellationToken cancellationToken = default) =>
        Run(() => Api.Search(query), cancellationToken);

    public Task<PeopleOverview> GetPeopleAsync(CancellationToken cancellationToken = default) =>
        Run(Api.GetPeople, cancellationToken);

    public Task<IReadOnlyList<MediaItem>?> GetPersonMediaAsync(string id, CancellationToken cancellationToken = default) =>
        Run(() => Api.GetPersonMedia(id), cancellationToken);

    public Task<IReadOnlyList<MediaItem>?> GetGroupMediaAsync(long id, CancellationToken cancellationToken = default) =>
        Run(() => Api.GetGroupMedia(id), cancellationToken);

    public Task<PersonSummary?> NameGroupAsync(long id, string name) => Run(() => Api.NameGroup(id, name));

    public Task<PersonSummary?> RenamePersonAsync(string id, string name) => Run(() => Api.RenamePerson(id, name));

    public Task<PersonSummary?> RemoveFromPersonAsync(string id, IReadOnlyList<long> mediaIds) => Run(() => Api.RemoveFromPerson(id, mediaIds));

    public Task<bool> ForgetPersonAsync(string id) => Run(() => Api.ForgetPerson(id));

    public async Task<MediaItem?> RotateAsync(long id, int clockwiseDegrees)
    {
        try
        {
            return await Task.Run(() => Api.RotateAsync(id, clockwiseDegrees));
        }
        catch (NotSupportedException)
        {
            throw new PhotoSourceException(Localizer.Get(LocKeys.Local_CannotRotate));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new PhotoSourceException(Localizer.Get(LocKeys.Local_CannotModify, ex.Message), ex);
        }
    }

    public Task<MediaItem?> SetFavoriteAsync(long id, bool favorite) => Run(() => Api.SetFavorite(id, favorite));

    public Task<RenameMediaResponse?> RenameMediaAsync(long id, string newName) =>
        RunMutation(() => Api.RenameMediaAsync(id, newName));

    public Task<MoveMediaResponse?> MoveMediaAsync(IReadOnlyList<long> ids, long? targetFolderId, string? targetRelativePath) =>
        RunMutation(() => Api.MoveMediaAsync(ids, targetFolderId, targetRelativePath));

    public Task<DeleteMediaResponse> DeleteMediaAsync(IReadOnlyList<long> ids) =>
        RunMutation(() => Api.DeleteMediaAsync(ids));

    public Task<FolderSummary?> RenameFolderAsync(long id, string newName) =>
        RunMutation(() => Api.RenameFolderAsync(id, newName));

    public Task<FolderSummary?> MoveFolderAsync(long id, long? targetParentFolderId, string? targetParentPath) =>
        RunMutation(() => Api.MoveFolderAsync(id, targetParentFolderId, targetParentPath));

    public Task<DeleteFolderResponse?> DeleteFolderAsync(long id) =>
        RunMutation(() => Api.DeleteFolderAsync(id));

    private static async Task<T> RunMutation<T>(Func<Task<T>> action)
    {
        try
        {
            return await Task.Run(action);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new PhotoSourceException(ex.Message, ex);
        }
    }

    public async Task<Stream?> OpenImageAsync(ImageRequest request, CancellationToken cancellationToken = default)
    {
        switch (request.Kind)
        {
            case ImageKind.Face:
                return await Api.RenderFaceThumbAsync(request.Id, cancellationToken) is var (bytes, _) ? new MemoryStream(bytes) : null;
            case ImageKind.Original:
                return await Task.Run(() => Api.GetOriginalAsync(request.Id, jpeg: true), cancellationToken) is { } original ? Open(original.Path) : null;
            default:
                var variant = request.Kind == ImageKind.Preview ? ImageVariant.Preview : ImageVariant.Thumb;
                return await Api.GetImageAsync(request.Id, variant, cancellationToken) is { } image ? Open(image.Path) : null;
        }
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public Task<VideoSource?> GetVideoAsync(MediaItem item, CancellationToken cancellationToken = default) =>
        Run<VideoSource?>(() => Api.GetFullPath(item.Id) is { } path && File.Exists(path) ? new LocalVideo(path) : null, cancellationToken);

    public string? LocalPath(long id) => Api.GetFullPath(id);

    public void Dispose()
    {
        _server.PhonePhotosChanged -= _phonePhotosChangedHandler;
    }
}
