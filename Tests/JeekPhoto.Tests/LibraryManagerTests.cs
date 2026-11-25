using JeekPhoto.Core;
using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;
using JeekPhoto.Core.People;
using Microsoft.Data.Sqlite;
using Xunit;

namespace JeekPhoto.Tests;

public sealed class LibraryManagerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "JeekPhotoTests_" + Guid.NewGuid().ToString("N"));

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

    private async Task<(PhotoLibrary Library, FavoriteStore Favorites, PeopleStore People, LibraryManager Manager, List<string> Recycled)> CreateFixtureAsync()
    {
        var root = Path.Combine(_dir, "Photo");
        var cache = Path.Combine(_dir, "Cache");
        var data = Path.Combine(_dir, "Data");
        Directory.CreateDirectory(Path.Combine(root, "2026", "0808.川西"));
        Directory.CreateDirectory(Path.Combine(root, "2025", "1001.青岛"));

        File.WriteAllBytes(Path.Combine(root, "2026", "0808.川西", "IMG_001.jpg"), MinimalJpeg);
        File.WriteAllBytes(Path.Combine(root, "2026", "0808.川西", "IMG_001.pef"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(root, "2026", "0808.川西", "IMG_002.jpg"), MinimalJpeg);

        var favorites = new FavoriteStore(Path.Combine(data, "Favorites.json"));
        favorites.Set(@"2026\0808.川西\IMG_001.jpg", true);
        var people = new PeopleStore(Path.Combine(data, "People.json"));
        people.Update(list =>
        {
            list.Add(new PersonRecord
            {
                Id = "p1",
                Name = "测试人物",
                Faces = [new FaceRef(@"2026\0808.川西\IMG_001.jpg", 0.1f, 0.1f, 0.2f, 0.2f)],
            });
            return true;
        });

        var db = new LibraryDatabase(Path.Combine(cache, "Index.db"));
        var library = new PhotoLibrary(root, db, new MediaInspector(new FfmpegTools(_dir)), favorites);
        await library.ScanAsync();

        var recycled = new List<string>();
        var manager = new LibraryManager(library, favorites, people, sendToRecycleBin: path =>
        {
            recycled.Add(path);
            if (File.Exists(path))
                File.Delete(path);
            else if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        });

        return (library, favorites, people, manager, recycled);
    }

    [Fact]
    public async Task RenameMedia_PreservesExtensionCompanionFavoritesAndPeople()
    {
        var (library, favorites, people, manager, _) = await CreateFixtureAsync();
        using (library)
        using (library.Database)
        {
            var folderId = library.FindFolderId(@"2026\0808.川西")!.Value;
            var items = library.GetFolderMedia(folderId)!;
            var img1 = items.First(i => library.GetMediaDetail(i.Id)!.FileName == "IMG_001.jpg");

            var renamed = await manager.RenameMediaAsync(img1.Id, "贡嘎雪山");
            Assert.NotNull(renamed);
            Assert.Equal("贡嘎雪山.jpg", renamed!.Detail.FileName);
            Assert.Equal(@"2026\0808.川西\贡嘎雪山.jpg", renamed.Detail.Path);
            Assert.Equal("贡嘎雪山.pef", renamed.Detail.RawFile);
            Assert.True(renamed.Item.Favorite);
            Assert.True(File.Exists(Path.Combine(library.Root, @"2026\0808.川西\贡嘎雪山.jpg")));
            Assert.True(File.Exists(Path.Combine(library.Root, @"2026\0808.川西\贡嘎雪山.pef")));
            Assert.Contains(@"2026\0808.川西\贡嘎雪山.jpg", favorites.Paths());
            Assert.Contains(people.Snapshot()[0].Faces, f => f.Path == @"2026\0808.川西\贡嘎雪山.jpg");

            // Changing extension to a different media format is rejected.
            await Assert.ThrowsAsync<ArgumentException>(() => manager.RenameMediaAsync(img1.Id, "贡嘎雪山.mp4"));
        }
    }

    [Fact]
    public async Task MoveMedia_UpdatesFolderFavoritesAndPeopleAndCreatesTargetPath()
    {
        var (library, favorites, people, manager, _) = await CreateFixtureAsync();
        using (library)
        using (library.Database)
        {
            var folderId = library.FindFolderId(@"2026\0808.川西")!.Value;
            var items = library.GetFolderMedia(folderId)!;
            var img1 = items.First(i => library.GetMediaDetail(i.Id)!.FileName == "IMG_001.jpg");

            var moved = await manager.MoveMediaAsync([img1.Id], null, "2026/0809.新都桥");
            Assert.NotNull(moved);
            Assert.Equal("2026/0809.新都桥", moved!.TargetPath);
            Assert.Single(moved.Moved);
            Assert.True(File.Exists(Path.Combine(library.Root, @"2026\0809.新都桥\IMG_001.jpg")));
            Assert.True(File.Exists(Path.Combine(library.Root, @"2026\0809.新都桥\IMG_001.pef")));
            Assert.Contains(@"2026\0809.新都桥\IMG_001.jpg", favorites.Paths());
            Assert.Contains(people.Snapshot()[0].Faces, f => f.Path == @"2026\0809.新都桥\IMG_001.jpg");
        }
    }

    [Fact]
    public async Task DeleteMedia_SendsFileAndCompanionToRecycleBinAndCleansIndex()
    {
        var (library, favorites, people, manager, recycled) = await CreateFixtureAsync();
        using (library)
        using (library.Database)
        {
            var folderId = library.FindFolderId(@"2026\0808.川西")!.Value;
            var items = library.GetFolderMedia(folderId)!;
            var img1 = items.First(i => library.GetMediaDetail(i.Id)!.FileName == "IMG_001.jpg");

            var deleted = await manager.DeleteMediaAsync([img1.Id]);
            Assert.Equal([img1.Id], deleted.DeletedIds);
            Assert.Equal(2, recycled.Count);
            Assert.Null(library.GetMediaDetail(img1.Id));
            Assert.DoesNotContain(@"2026\0808.川西\IMG_001.jpg", favorites.Paths());
            Assert.Empty(people.Snapshot()[0].Faces);
        }
    }

    [Fact]
    public async Task RenameMoveAndDeleteFolder_UpdatesPathsAndPreventsMovingIntoSelf()
    {
        var (library, favorites, people, manager, recycled) = await CreateFixtureAsync();
        using (library)
        using (library.Database)
        {
            var folderId = library.FindFolderId(@"2026\0808.川西")!.Value;
            var renamed = await manager.RenameFolderAsync(folderId, "0808.川西环线");
            Assert.NotNull(renamed);
            Assert.Equal("0808.川西环线", renamed!.Name);
            Assert.Contains(@"2026\0808.川西环线\IMG_001.jpg", favorites.Paths());
            Assert.Contains(people.Snapshot()[0].Faces, f => f.Path == @"2026\0808.川西环线\IMG_001.jpg");

            // Cannot move folder into itself.
            await Assert.ThrowsAsync<ArgumentException>(() => manager.MoveFolderAsync(folderId, folderId, null));

            var y2025 = library.FindFolderId("2025")!.Value;
            var moved = await manager.MoveFolderAsync(folderId, y2025, null);
            Assert.NotNull(moved);
            Assert.Equal("2025-08-08", moved!.Date);
            Assert.Contains(@"2025\0808.川西环线\IMG_001.jpg", favorites.Paths());

            var deleted = await manager.DeleteFolderAsync(folderId);
            Assert.NotNull(deleted);
            Assert.Equal(2, deleted!.DeletedMediaCount);
            Assert.Single(recycled);
            Assert.Null(library.GetFolder(folderId));
            Assert.Empty(favorites.Paths());
        }
    }
}
