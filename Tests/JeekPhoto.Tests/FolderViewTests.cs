using JeekPhoto.Client;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
using Microsoft.Data.Sqlite;
using Xunit;

namespace JeekPhoto.Tests;

public sealed class FolderViewTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "JeekPhotoFolderViewTests_" + Guid.NewGuid().ToString("N"));

    private static readonly byte[] MinimalJpeg =
    [
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01,
        0x00, 0x01, 0x00, 0x00, 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x01, 0x00, 0x01, 0x01, 0x01, 0x11,
        0x00, 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0xD9,
    ];

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task GetFolderMedia_ReturnsOnlyDirectItemsUnlessRecursive()
    {
        var root = Path.Combine(_dir, "Photo");
        var cache = Path.Combine(_dir, "Cache");
        var data = Path.Combine(_dir, "Data");
        Directory.CreateDirectory(Path.Combine(root, "Parent", "Child", "GrandChild"));
        Directory.CreateDirectory(Path.Combine(root, "OnlySubfolders", "Sub"));

        File.WriteAllBytes(Path.Combine(root, "root.jpg"), MinimalJpeg);
        File.WriteAllBytes(Path.Combine(root, "Parent", "parent_direct.jpg"), MinimalJpeg);
        File.WriteAllBytes(Path.Combine(root, "Parent", "Child", "child_direct.jpg"), MinimalJpeg);
        File.WriteAllBytes(Path.Combine(root, "Parent", "Child", "GrandChild", "grandchild.jpg"), MinimalJpeg);
        File.WriteAllBytes(Path.Combine(root, "OnlySubfolders", "Sub", "sub.jpg"), MinimalJpeg);

        var favorites = new FavoriteStore(Path.Combine(data, "Favorites.json"));
        favorites.Set(@"Parent\parent_direct.jpg", true);
        favorites.Set(@"Parent\Child\child_direct.jpg", true);

        var db = new LibraryDatabase(Path.Combine(cache, "Index.db"));
        using var library = new PhotoLibrary(root, db, new MediaInspector(new FfmpegTools(_dir)), favorites);
        using (db)
        {
            await library.ScanAsync();

            var parentId = library.FindFolderId("Parent")!.Value;
            var childId = library.FindFolderId(@"Parent\Child")!.Value;
            var onlySubId = library.FindFolderId("OnlySubfolders")!.Value;

            // Direct media only (recursive = false)
            Assert.Equal(["root.jpg"], FileNames(library, library.GetFolderMedia(0, recursive: false)!));
            Assert.Equal(["parent_direct.jpg"], FileNames(library, library.GetFolderMedia(parentId, recursive: false)!));
            Assert.Equal(["child_direct.jpg"], FileNames(library, library.GetFolderMedia(childId, recursive: false)!));
            Assert.Empty(library.GetFolderMedia(onlySubId, recursive: false)!);

            // Favorites with recursive = false still exclude child favorites
            Assert.Equal(["parent_direct.jpg"], FileNames(library, library.GetFolderMedia(parentId, recursive: false, favoritesOnly: true)!));
            Assert.Empty(library.GetFolderMedia(0, recursive: false, favoritesOnly: true)!);

            // Recursive includes descendants (used by offline saving)
            Assert.Equal(5, library.GetFolderMedia(0, recursive: true)!.Count);
            Assert.Equal(
                ["child_direct.jpg", "grandchild.jpg", "parent_direct.jpg"],
                FileNames(library, library.GetFolderMedia(parentId, recursive: true)!).OrderBy(n => n).ToList());
            Assert.Equal(
                ["child_direct.jpg", "parent_direct.jpg"],
                FileNames(library, library.GetFolderMedia(parentId, recursive: true, favoritesOnly: true)!).OrderBy(n => n).ToList());
            Assert.Equal(["sub.jpg"], FileNames(library, library.GetFolderMedia(onlySubId, recursive: true)!));

            // Counts: MediaCount is direct, TotalCount is recursive
            var parentDetail = library.GetFolder(parentId, favoritesOnly: false)!;
            Assert.Equal(1, parentDetail.Folder.MediaCount);
            Assert.Equal(3, parentDetail.Folder.TotalCount);
            var childSummary = Assert.Single(parentDetail.Children);
            Assert.Equal("Child", childSummary.Name);
            Assert.Equal(1, childSummary.MediaCount);
            Assert.Equal(2, childSummary.TotalCount);

            var parentFavDetail = library.GetFolder(parentId, favoritesOnly: true)!;
            Assert.Equal(1, parentFavDetail.Folder.MediaCount);
            Assert.Equal(2, parentFavDetail.Folder.TotalCount);
            Assert.Equal(1, Assert.Single(parentFavDetail.Children).TotalCount);

            var onlySubDetail = library.GetFolder(onlySubId, favoritesOnly: false)!;
            Assert.Equal(0, onlySubDetail.Folder.MediaCount);
            Assert.Equal(1, onlySubDetail.Folder.TotalCount);
            Assert.Equal("Sub", Assert.Single(onlySubDetail.Children).Name);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FolderPageViewModel_RequestsNonRecursiveAndPreservesSubfolderNavigation(bool isLocal)
    {
        AppLocalization.Initialize("zh-CN");
        var parentDirect = new MediaItem { Id = 101, Kind = MediaKind.Photo, Width = 800, Height = 600, TakenAt = "2026-08-01T10:00:00", Version = 1 };
        var childItem = new MediaItem { Id = 201, Kind = MediaKind.Photo, Width = 800, Height = 600, TakenAt = "2026-08-02T10:00:00", Version = 1 };

        var childFolder = new FolderSummary { Id = 20, Name = "Sub", Title = "Sub", MediaCount = 1, TotalCount = 1 };
        var parentDetail = new FolderDetail(
            new FolderSummary { Id = 10, Name = "Parent", Title = "Parent", MediaCount = 1, TotalCount = 2 },
            [childFolder],
            [new FolderCrumb(1, "全部照片")]);
        var subfolderOnlyDetail = new FolderDetail(
            new FolderSummary { Id = 30, Name = "2026", Title = "2026", MediaCount = 0, TotalCount = 1 },
            [childFolder],
            [new FolderCrumb(1, "全部照片")]);

        var source = new RecordingPhotoSource(
            isLocal,
            new()
            {
                [10] = parentDetail,
                [30] = subfolderOnlyDetail,
            },
            new()
            {
                [(10, false)] = [parentDirect],
                [(10, true)] = [parentDirect, childItem],
                [(30, false)] = [],
                [(30, true)] = [childItem],
            });

        var settingsPath = Path.Combine(_dir, $"browser_{isLocal}.json");
        using var browser = new BrowserViewModel(new BrowserSession(source, settingsPath));

        // Mixed folder: shows child card with recursive count, grid shows only direct item
        var mixedPage = new FolderPageViewModel(browser, folderId: 10, favoritesOnly: false);
        await mixedPage.LoadAsync(silent: false);

        Assert.Contains((10L, false, false), source.MediaCalls);
        Assert.All(source.MediaCalls, call => Assert.False(call.Recursive));
        Assert.Equal("2 项", mixedPage.Subtitle);
        var card = Assert.Single(mixedPage.Cards);
        Assert.Equal("Sub", card.Title);
        Assert.Equal("1 项", card.Subtitle);
        Assert.Equal([101L], mixedPage.Items.Items.Select(i => i.Id).ToList());
        Assert.Equal(1, Assert.Single(mixedPage.Sections).Count);
        Assert.Equal("1 张照片和视频", mixedPage.MediaHeader);
        Assert.Null(mixedPage.EmptyText);

        // Subfolder-only folder: shows child card, empty grid, no MediaHeader or EmptyText
        source.MediaCalls.Clear();
        var subOnlyPage = new FolderPageViewModel(browser, folderId: 30, favoritesOnly: false);
        await subOnlyPage.LoadAsync(silent: false);

        Assert.Contains((30L, false, false), source.MediaCalls);
        Assert.All(source.MediaCalls, call => Assert.False(call.Recursive));
        Assert.Equal("1 项", subOnlyPage.Subtitle);
        Assert.Single(subOnlyPage.Cards);
        Assert.Empty(subOnlyPage.Items.Items);
        Assert.Empty(subOnlyPage.Sections);
        Assert.Null(subOnlyPage.MediaHeader);
        Assert.Null(subOnlyPage.EmptyText);

        // Favorites mode keeps recursive = false
        source.MediaCalls.Clear();
        var favPage = new FolderPageViewModel(browser, folderId: 10, favoritesOnly: true);
        await favPage.LoadAsync(silent: false);
        Assert.Contains((10L, false, true), source.MediaCalls);
        Assert.All(source.MediaCalls, call => Assert.False(call.Recursive));
        Assert.Equal([101L], favPage.Items.Items.Select(i => i.Id).ToList());

        // Offline save is the only path requesting recursive = true
        source.MediaCalls.Clear();
        await mixedPage.KeepOfflineAsync();
        Assert.Contains((10L, true, false), source.MediaCalls);
    }

    private static List<string> FileNames(PhotoLibrary library, IReadOnlyList<MediaItem> items) =>
        items.Select(i => library.GetMediaDetail(i.Id)!.FileName).ToList();

    private sealed class RecordingPhotoSource(
        bool isLocal,
        Dictionary<long, FolderDetail> details,
        Dictionary<(long Id, bool Recursive), IReadOnlyList<MediaItem>> media) : IPhotoSource
    {
        public List<(long Id, bool Recursive, bool Favorites)> MediaCalls { get; } = [];

        public string Name => "TestServer";
        public bool IsLocal => isLocal;
        public ConnectionStatus Status => ConnectionStatus.Connected;
        public event Action? StatusChanged { add { } remove { } }
        public void Reconnect() { }

        public Task<FolderDetail?> GetFolderAsync(long id, bool favorites, CancellationToken cancellationToken = default) =>
            Task.FromResult(details.TryGetValue(id, out var detail) ? detail : null);

        public Task<IReadOnlyList<FolderOption>> GetAllFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<FolderOption>>([]);

        public Task<IReadOnlyList<MediaItem>?> GetFolderMediaAsync(long id, bool recursive, bool favorites, CancellationToken cancellationToken = default)
        {
            MediaCalls.Add((id, recursive, favorites));
            return Task.FromResult<IReadOnlyList<MediaItem>?>(media.TryGetValue((id, recursive), out var items) ? items : []);
        }

        public Task<IReadOnlyList<DayBucket>> GetDaysAsync(bool favorites, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DayBucket>>([]);
        public Task<IReadOnlyList<MediaItem>> GetMonthMediaAsync(string month, bool favorites, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MediaItem>>([]);
        public Task<PhonePhotoSourcesResponse> GetPhonePhotoSourcesAsync(CancellationToken cancellationToken = default) => Task.FromResult(new PhonePhotoSourcesResponse([], false));
        public Task<PhonePhotoDaysResponse?> GetPhonePhotoDaysAsync(string deviceId, SyncCategory category, CancellationToken cancellationToken = default) => Task.FromResult<PhonePhotoDaysResponse?>(null);
        public Task<IReadOnlyList<MediaItem>> GetPhonePhotoMonthMediaAsync(string deviceId, SyncCategory category, string month, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MediaItem>>([]);
        public Task RefreshPhonePhotosAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ServerStatus?> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult<ServerStatus?>(null);
        public Task<ImportFoldersResponse> GetImportFoldersAsync(string year, string? prefix = null, CancellationToken cancellationToken = default) => Task.FromResult(new ImportFoldersResponse(year, []));
        public Task<OrganizePhonePhotosResponse?> OrganizePhonePhotosAsync(IReadOnlyList<long> ids, string? year = null, string? folderName = null, CancellationToken cancellationToken = default) => Task.FromResult<OrganizePhonePhotosResponse?>(null);
        public Task<MediaDetail?> GetMediaDetailAsync(long id, CancellationToken cancellationToken = default) => Task.FromResult<MediaDetail?>(null);
        public Task<IReadOnlyList<MediaItem>> LookupMediaAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MediaItem>>([]);
        public Task<SearchResult> SearchAsync(string query, CancellationToken cancellationToken = default) => Task.FromResult(new SearchResult([], [], 0));
        public Task<PeopleOverview> GetPeopleAsync(CancellationToken cancellationToken = default) => Task.FromResult(new PeopleOverview(false, 0, false, [], []));
        public Task<IReadOnlyList<MediaItem>?> GetPersonMediaAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MediaItem>?>([]);
        public Task<IReadOnlyList<MediaItem>?> GetGroupMediaAsync(long id, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MediaItem>?>([]);
        public Task<PersonSummary?> NameGroupAsync(long id, string name) => Task.FromResult<PersonSummary?>(null);
        public Task<PersonSummary?> RenamePersonAsync(string id, string name) => Task.FromResult<PersonSummary?>(null);
        public Task<PersonSummary?> RemoveFromPersonAsync(string id, IReadOnlyList<long> mediaIds) => Task.FromResult<PersonSummary?>(null);
        public Task<bool> ForgetPersonAsync(string id) => Task.FromResult(false);
        public Task<MediaItem?> RotateAsync(long id, int clockwiseDegrees) => Task.FromResult<MediaItem?>(null);
        public Task<MediaItem?> SetFavoriteAsync(long id, bool favorite) => Task.FromResult<MediaItem?>(null);
        public Task<RenameMediaResponse?> RenameMediaAsync(long id, string newName) => Task.FromResult<RenameMediaResponse?>(null);
        public Task<MoveMediaResponse?> MoveMediaAsync(IReadOnlyList<long> ids, long? targetFolderId, string? targetRelativePath) => Task.FromResult<MoveMediaResponse?>(null);
        public Task<DeleteMediaResponse> DeleteMediaAsync(IReadOnlyList<long> ids) => Task.FromResult(new DeleteMediaResponse([]));
        public Task<FolderSummary?> RenameFolderAsync(long id, string newName) => Task.FromResult<FolderSummary?>(null);
        public Task<FolderSummary?> MoveFolderAsync(long id, long? targetParentFolderId, string? targetParentPath) => Task.FromResult<FolderSummary?>(null);
        public Task<DeleteFolderResponse?> DeleteFolderAsync(long id) => Task.FromResult<DeleteFolderResponse?>(null);
        public Task<Stream?> OpenImageAsync(ImageRequest request, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);
        public Task<VideoSource?> GetVideoAsync(MediaItem item, CancellationToken cancellationToken = default) => Task.FromResult<VideoSource?>(null);
        public string? LocalPath(long id) => null;
        public void Dispose() { }
    }
}
