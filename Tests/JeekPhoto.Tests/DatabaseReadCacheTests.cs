using Dapper;
using JeekPhoto.Core.Library;
using Microsoft.Data.Sqlite;

namespace JeekPhoto.Tests;

public class DatabaseReadCacheTests
{
    [Fact]
    public void Paused_cache_miss_never_opens_database()
    {
        using var cache = new DatabaseReadCache(() => throw new Exception("Must not open while paused"));
        Assert.Equal(0, cache.Read("count", _ => 42, allowRefresh: false));
        Assert.Equal(0, cache.Refreshes);
    }

    [Fact]
    public void Disposed_cache_miss_throws_ObjectDisposedException()
    {
        var cache = new DatabaseReadCache(() => throw new Exception("Must not open"));
        cache.Dispose();
        Assert.Throws<ObjectDisposedException>(() => cache.Read("missing", _ => new List<int>()));
    }

    [Fact]
    public async Task Committed_changes_invalidate_results_but_paused_reads_keep_snapshot()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "index.db");
        // Disable pooling here to make file cleanup independent of other parallel tests.
        SqliteConnection Open()
        {
            var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            connection.Execute("PRAGMA journal_mode=WAL");
            return connection;
        }
        try
        {
            using var writer = Open();
            writer.Execute("CREATE TABLE items(value INTEGER); INSERT INTO items VALUES(1)");
            using var cache = new DatabaseReadCache(Open);
            int Count(SqliteConnection c) => c.ExecuteScalar<int>("SELECT COUNT(*) FROM items");
            Assert.Equal(1, cache.Read("count", Count));
            await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => Assert.Equal(1, cache.Read("count", Count)))));
            Assert.Equal(1, cache.Refreshes);
            writer.Execute("INSERT INTO items VALUES(2)");
            Assert.Equal(1, cache.Read("count", Count, allowRefresh: false));
            Assert.Equal(1, cache.Refreshes);
            Assert.Equal(2, cache.Read("count", Count));
            Assert.Equal(2, cache.Refreshes);
            using (var rollback = writer.BeginTransaction())
            {
                writer.Execute("INSERT INTO items VALUES(3)", transaction: rollback);
                rollback.Rollback();
            }
            Assert.Equal(2, cache.Read("count", Count));
            Assert.Equal(2, cache.Refreshes);
            cache.Invalidate();
            Assert.Equal(2, cache.Read("count", Count, allowRefresh: false));
            Assert.Equal(2, cache.Read("count", Count));
            Assert.Equal(3, cache.Refreshes);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Version_eleven_migration_keeps_vectors_and_adds_covering_index()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "index.db");
        try
        {
            using (var old = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                old.Open();
                old.Execute("CREATE TABLE content_vectors(media_id INTEGER PRIMARY KEY, thumb_stamp INTEGER, image_rev INTEGER, vector BLOB); INSERT INTO content_vectors VALUES(42, 5, 7, x'0102'); PRAGMA user_version=11;");
            }
            using var database = new LibraryDatabase(path);
            using var connection = database.Open();
            Assert.Equal(13, connection.ExecuteScalar<int>("PRAGMA user_version"));
            Assert.Equal(2, connection.ExecuteScalar<int>("SELECT length(vector) FROM content_vectors WHERE media_id=42"));
            Assert.Equal(1, connection.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='content_vectors_stamp'"));
            Assert.Equal(1, connection.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='mesh_face_records'"));
            Assert.Equal(1, connection.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='mesh_content_records'"));
            Assert.Equal(1, connection.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='mesh_media_meta'"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(true);
        }
    }
}
