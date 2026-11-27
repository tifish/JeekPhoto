using System.Security.Cryptography;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;

namespace JeekPhoto.Tests;

public class PhotoImporterTests
{
    [Theory]
    [InlineData("2026")]
    [InlineData("1999")]
    [InlineData("2100")]
    public void Accepts_valid_years(string year) =>
        Assert.Equal(year, PhotoImporter.ValidateYear(year));

    [Theory]
    [InlineData("")]
    [InlineData("26")]
    [InlineData("20261")]
    [InlineData("1899")]
    [InlineData("2101")]
    [InlineData("../2026")]
    public void Rejects_invalid_years(string year) =>
        Assert.Throws<ArgumentException>(() => PhotoImporter.ValidateYear(year));

    [Theory]
    [InlineData("0807.成都.博物馆")]
    [InlineData("0812.成都")]
    [InlineData("0808~0812.川西.贡嘎")]
    [InlineData("1121")]
    public void Accepts_valid_folder_names(string name) =>
        Assert.Equal(name, PhotoImporter.ValidateFolderName(name));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("0807:成都")]
    [InlineData("0807*成都")]
    [InlineData(".hidden")]
    [InlineData("$recycle")]
    [InlineData("@eaDir")]
    [InlineData("0807.成都.")]
    [InlineData("CON")]
    [InlineData("NUL.txt")]
    public void Rejects_invalid_folder_names(string name) =>
        Assert.Throws<ArgumentException>(() => PhotoImporter.ValidateFolderName(name));

    [Fact]
    public async Task Saves_deduplicates_and_renames_colliding_files()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var bytesA = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4 };
            var hashA = Convert.ToHexString(SHA256.HashData(bytesA));
            var bytesB = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 9, 8, 7, 6 };
            var hashB = Convert.ToHexString(SHA256.HashData(bytesB));
            var mtimeMs = new DateTimeOffset(2026, 8, 7, 10, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

            // First upload saves the file and preserves timestamp.
            var saved = await PhotoImporter.SavePhotoAsync(
                root.FullName, "2026", "0807.成都.博物馆", "IMG_001.jpg",
                new MemoryStream(bytesA), hashA, mtimeMs, CancellationToken.None);
            Assert.Equal(ImportPhotoStatus.Saved, saved.Status);
            Assert.Equal("2026/0807.成都.博物馆/IMG_001.jpg", saved.RelativePath);
            Assert.Equal(hashA, saved.Sha256);
            var diskPath = Path.Combine(root.FullName, "2026", "0807.成都.博物馆", "IMG_001.jpg");
            Assert.Equal(bytesA, await File.ReadAllBytesAsync(diskPath));
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(mtimeMs).UtcDateTime, File.GetLastWriteTimeUtc(diskPath));

            // Re-uploading the exact same bytes is idempotent (Duplicate, no extra file created).
            var duplicate = await PhotoImporter.SavePhotoAsync(
                root.FullName, "2026", "0807.成都.博物馆", "IMG_001.jpg",
                new MemoryStream(bytesA), hashA, mtimeMs, CancellationToken.None);
            Assert.Equal(ImportPhotoStatus.Duplicate, duplicate.Status);
            Assert.Equal("IMG_001.jpg", duplicate.FileName);

            // Different content with the same filename never overwrites; it gets renamed.
            var renamed = await PhotoImporter.SavePhotoAsync(
                root.FullName, "2026", "0807.成都.博物馆", "IMG_001.jpg",
                new MemoryStream(bytesB), hashB, mtimeMs, CancellationToken.None);
            Assert.Equal(ImportPhotoStatus.Renamed, renamed.Status);
            Assert.Equal("IMG_001_2.jpg", renamed.FileName);
            Assert.Equal(bytesA, await File.ReadAllBytesAsync(diskPath));
            Assert.Equal(bytesB, await File.ReadAllBytesAsync(Path.Combine(root.FullName, "2026", "0807.成都.博物馆", "IMG_001_2.jpg")));

            // Re-uploading bytesB under original filename detects it already exists at IMG_001_2.jpg.
            var duplicateRenamed = await PhotoImporter.SavePhotoAsync(
                root.FullName, "2026", "0807.成都.博物馆", "IMG_001.jpg",
                new MemoryStream(bytesB), hashB, mtimeMs, CancellationToken.None);
            Assert.Equal(ImportPhotoStatus.Duplicate, duplicateRenamed.Status);
            Assert.Equal("IMG_001_2.jpg", duplicateRenamed.FileName);

            // Lists existing folders with date prefix filter.
            Directory.CreateDirectory(Path.Combine(root.FullName, "2026", "0808.川西"));
            Directory.CreateDirectory(Path.Combine(root.FullName, "2026", ".hidden"));
            var listed = PhotoImporter.ListExistingFolders(root.FullName, "2026", "0807");
            Assert.Equal(["0807.成都.博物馆"], listed.ExistingFolders);

            // No stray temp files left behind.
            Assert.Empty(Directory.GetFiles(Path.Combine(root.FullName, "2026", "0807.成都.博物馆"), ".*.tmp"));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void Lists_existing_folders_matching_date_across_naming_formats()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var yearDir = Path.Combine(root.FullName, "2026");
            foreach (var name in new[]
                     {
                         "0807.成都.博物馆",
                         "0807~0809.川西",
                         "2026.08.07.庙湾",
                         "2026-08-07 聚餐",
                         "20260807.活动",
                         "0808.川西",
                         "2026.08.生活",
                         "08071234.其他",
                         ".hidden",
                     })
                Directory.CreateDirectory(Path.Combine(yearDir, name));

            var listed = PhotoImporter.ListExistingFolders(root.FullName, "2026", "0807");
            Assert.Equal(
                ["0807.成都.博物馆", "0807~0809.川西", "2026-08-07 聚餐", "2026.08.07.庙湾", "20260807.活动"],
                listed.ExistingFolders);

            var all = PhotoImporter.ListExistingFolders(root.FullName, "2026", null);
            Assert.Equal(8, all.ExistingFolders.Count);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task Rejects_sha256_mismatch_and_unsupported_extension()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 };
            await Assert.ThrowsAsync<InvalidDataException>(() => PhotoImporter.SavePhotoAsync(
                root.FullName, "2026", "0807.成都", "IMG_001.jpg",
                new MemoryStream(bytes), new string('0', 64), null, CancellationToken.None));
            Assert.False(File.Exists(Path.Combine(root.FullName, "2026", "0807.成都", "IMG_001.jpg")));

            await Assert.ThrowsAsync<NotSupportedException>(() => PhotoImporter.SavePhotoAsync(
                root.FullName, "2026", "0807.成都", "malware.exe",
                new MemoryStream(bytes), null, null, CancellationToken.None));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task Immediate_reconcile_indexes_imported_folder_even_while_background_paused()
    {
        var root = Directory.CreateTempSubdirectory();
        var cache = Directory.CreateTempSubdirectory();
        try
        {
            // Minimal valid 1x1 PNG so MediaInspector reads dimensions.
            var png = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            await PhotoImporter.SavePhotoAsync(
                root.FullName, "2026", "0807.成都.博物馆", "shot.png",
                new MemoryStream(png), null, null, CancellationToken.None);

            using var db = new LibraryDatabase(Path.Combine(cache.FullName, "Index.db"));
            using var library = new PhotoLibrary(root.FullName, db, new MediaInspector(new FfmpegTools(cache.FullName)))
            {
                BackgroundPaused = () => true,
            };

            await library.ReconcileAsync([@"2026\0807.成都.博物馆"], CancellationToken.None, honorPause: false);

            var folderId = library.FindFolderId(@"2026\0807.成都.博物馆");
            Assert.NotNull(folderId);
            var folder = library.GetFolder(folderId.Value);
            Assert.NotNull(folder);
            Assert.Equal("0807.成都.博物馆", folder.Folder.Name);
            Assert.Equal("2026-08-07", folder.Folder.Date);
            Assert.Equal(1, folder.Folder.MediaCount);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(true);
            cache.Delete(true);
        }
    }
}
