using Dapper;
using Microsoft.Data.Sqlite;

namespace JeekPhoto.Core.Library;

/// <summary>
/// SQLite index in the cache directory. Rebuildable from the photo library, so a schema change
/// simply drops and recreates the tables.
/// </summary>
public sealed class LibraryDatabase
{
    private const int SchemaVersion = 4;

    private readonly string _connectionString;

    public LibraryDatabase(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
        }.ToString();
        FilePath = path;
        Migrate();
    }

    public string FilePath { get; }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        connection.Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=OFF; PRAGMA busy_timeout=10000;");
        return connection;
    }

    private void Migrate()
    {
        using var connection = Open();
        var version = connection.ExecuteScalar<long>("PRAGMA user_version");
        if (version == SchemaVersion)
            return;

        if (version == 3)
        {
            // Codec columns for video playback; re-inspect only the videos (mtime 0 never
            // matches the file), keeping every generated thumbnail.
            using var upgrade = connection.BeginTransaction();
            connection.Execute("""
                ALTER TABLE media ADD COLUMN video_codec TEXT;
                ALTER TABLE media ADD COLUMN audio_codec TEXT;
                UPDATE media SET mtime = 0 WHERE kind = 1;
                PRAGMA user_version = 4;
                """, transaction: upgrade);
            upgrade.Commit();
            return;
        }

        using var transaction = connection.BeginTransaction();
        connection.Execute("""
            DROP TABLE IF EXISTS folders;
            DROP TABLE IF EXISTS media;
            CREATE TABLE folders(
                id INTEGER PRIMARY KEY,
                parent_id INTEGER,
                rel_path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                name TEXT NOT NULL,
                title TEXT NOT NULL,
                date TEXT NOT NULL DEFAULT '',
                media_count INTEGER NOT NULL DEFAULT 0,
                total_count INTEGER NOT NULL DEFAULT 0,
                cover_media_id INTEGER,
                first_taken TEXT,
                last_taken TEXT
            );
            CREATE INDEX folders_parent ON folders(parent_id);
            CREATE TABLE media(
                id INTEGER PRIMARY KEY,
                folder_id INTEGER NOT NULL,
                rel_path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                file_name TEXT NOT NULL,
                format INTEGER NOT NULL,
                kind INTEGER NOT NULL,
                size INTEGER NOT NULL,
                mtime INTEGER NOT NULL,
                width INTEGER NOT NULL,
                height INTEGER NOT NULL,
                orientation INTEGER NOT NULL DEFAULT 1,
                taken_at TEXT NOT NULL,
                taken_source INTEGER NOT NULL,
                duration_ms INTEGER NOT NULL DEFAULT 0,
                make TEXT,
                model TEXT,
                lens TEXT,
                f_number REAL,
                exposure_time TEXT,
                iso INTEGER,
                focal_length REAL,
                latitude REAL,
                longitude REAL,
                companion TEXT,
                video_codec TEXT,
                audio_codec TEXT,
                thumb_stamp INTEGER NOT NULL DEFAULT 0,
                thumb_error TEXT
            );
            CREATE INDEX media_folder ON media(folder_id, taken_at, id);
            CREATE INDEX media_taken ON media(taken_at DESC, id DESC);
            """, transaction: transaction);
        connection.Execute($"PRAGMA user_version={SchemaVersion}", transaction: transaction);
        transaction.Commit();
    }
}
