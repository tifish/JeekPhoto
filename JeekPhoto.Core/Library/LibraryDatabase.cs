using Dapper;
using Microsoft.Data.Sqlite;

namespace JeekPhoto.Core.Library;

/// <summary>
/// SQLite index in the cache directory. Rebuildable from the photo library, so a schema change
/// simply drops and recreates the tables.
/// </summary>
public sealed class LibraryDatabase : IDisposable
{
    private const int SchemaVersion = 13;

    private readonly string _connectionString;
    internal DatabaseReadCache Reads { get; }
    public long CachedQueryRefreshes => Reads.Refreshes;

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
        Reads = new DatabaseReadCache(Open);
        Migrate();
        EnsureAuxiliaryTables();
    }

    private void EnsureAuxiliaryTables()
    {
        // Not part of the schema version: favorites are copied in from the data directory on
        // every start (see FavoriteStore), so the table survives a rebuild of the others.
        using var connection = Open();
        connection.Execute("CREATE TABLE IF NOT EXISTS favorites(rel_path TEXT PRIMARY KEY COLLATE NOCASE) WITHOUT ROWID;");
        if (connection.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='face_scans'") > 0)
            connection.Execute("CREATE INDEX IF NOT EXISTS face_scans_stamp ON face_scans(media_id, thumb_stamp, image_rev);");
    }

    public void Dispose() => Reads.Dispose();

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        connection.Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=OFF; PRAGMA busy_timeout=10000;");
        return connection;
    }

    /// <summary>
    /// CLIP vector of each item's thumbnail (FP16, empty when the thumbnail could not be read),
    /// with the thumbnail version it was computed from. Tied to media ids, so a rebuild drops it.
    /// </summary>
    private const string ContentVectorsTable = """
        CREATE TABLE content_vectors(
            media_id INTEGER PRIMARY KEY,
            thumb_stamp INTEGER NOT NULL,
            image_rev INTEGER NOT NULL,
            vector BLOB NOT NULL
        );
        CREATE INDEX content_vectors_stamp ON content_vectors(media_id, thumb_stamp, image_rev);

        """;

    /// <summary>
    /// Detected faces: box relative to the preview, detection score, short side in preview pixels,
    /// ArcFace vector (FP16) and group (-2 not grouped yet, -1 none). face_scans records which
    /// preview version each photo was scanned at, also when it has no faces. Ids are never reused,
    /// so a face's thumbnail URL keeps meaning the same face.
    /// </summary>
    private const string FaceTables = """
        CREATE TABLE faces(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            media_id INTEGER NOT NULL,
            x REAL NOT NULL,
            y REAL NOT NULL,
            w REAL NOT NULL,
            h REAL NOT NULL,
            score REAL NOT NULL,
            size REAL NOT NULL,
            embedding BLOB NOT NULL,
            cluster INTEGER NOT NULL
        );
        CREATE INDEX faces_media ON faces(media_id);
        CREATE TABLE face_scans(
            media_id INTEGER PRIMARY KEY,
            thumb_stamp INTEGER NOT NULL,
            image_rev INTEGER NOT NULL,
            face_count INTEGER NOT NULL
        );
        CREATE INDEX face_scans_stamp ON face_scans(media_id, thumb_stamp, image_rev);

        """;

    private const string MeshSyncTables = """
        CREATE TABLE IF NOT EXISTS mesh_face_records(
            media_key TEXT PRIMARY KEY COLLATE NOCASE,
            size INTEGER NOT NULL,
            mtime INTEGER NOT NULL,
            face_count INTEGER NOT NULL,
            faces_json TEXT NOT NULL,
            updated_at_ms INTEGER NOT NULL,
            deleted INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS mesh_face_records_updated ON mesh_face_records(updated_at_ms);
        CREATE TABLE IF NOT EXISTS mesh_content_records(
            media_key TEXT PRIMARY KEY COLLATE NOCASE,
            size INTEGER NOT NULL,
            mtime INTEGER NOT NULL,
            vector BLOB NOT NULL,
            updated_at_ms INTEGER NOT NULL,
            deleted INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS mesh_content_records_updated ON mesh_content_records(updated_at_ms);
        CREATE TABLE IF NOT EXISTS mesh_media_meta(
            media_key TEXT PRIMARY KEY COLLATE NOCASE,
            taken_at TEXT,
            latitude REAL,
            longitude REAL,
            make TEXT,
            model TEXT,
            updated_at_ms INTEGER NOT NULL,
            deleted INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS mesh_media_meta_updated ON mesh_media_meta(updated_at_ms);

        """;

    private void Migrate()
    {
        using var connection = Open();
        var version = connection.ExecuteScalar<long>("PRAGMA user_version");
        if (version == SchemaVersion)
            return;

        // Incremental upgrades keep every generated thumbnail; mtime 0 never matches the file,
        // so the next reconcile re-inspects just the rows a new column needs.
        if (version == 3)
        {
            using var upgrade = connection.BeginTransaction();
            connection.Execute("""
                ALTER TABLE media ADD COLUMN video_codec TEXT;
                ALTER TABLE media ADD COLUMN audio_codec TEXT;
                UPDATE media SET mtime = 0 WHERE kind = 1;
                PRAGMA user_version = 4;
                """, transaction: upgrade);
            upgrade.Commit();
            version = 4;
        }

        if (version == 4)
        {
            // Ultra HDR flag; the format only exists since 2023 (Android 14).
            using var upgrade = connection.BeginTransaction();
            connection.Execute("""
                ALTER TABLE media ADD COLUMN hdr INTEGER NOT NULL DEFAULT 0;
                UPDATE media SET mtime = 0 WHERE format = 0 AND taken_at >= '2023';
                PRAGMA user_version = 5;
                """, transaction: upgrade);
            upgrade.Commit();
            version = 5;
        }

        if (version == 5)
        {
            // HDR photos get an Ultra HDR thumbnail too: render their images again.
            using var upgrade = connection.BeginTransaction();
            connection.Execute("""
                UPDATE media SET thumb_stamp = 0 WHERE hdr = 1;
                PRAGMA user_version = 6;
                """, transaction: upgrade);
            upgrade.Commit();
            version = 6;
        }

        if (version == 6)
        {
            // How often an item's images were rendered again; part of their URLs.
            using var upgrade = connection.BeginTransaction();
            connection.Execute("""
                ALTER TABLE media ADD COLUMN image_rev INTEGER NOT NULL DEFAULT 0;
                PRAGMA user_version = 7;
                """, transaction: upgrade);
            upgrade.Commit();
            version = 7;
        }

        if (version == 7)
        {
            // How often the file was rotated in place; part of its version, as its time stays.
            using var upgrade = connection.BeginTransaction();
            connection.Execute("""
                ALTER TABLE media ADD COLUMN edit_count INTEGER NOT NULL DEFAULT 0;
                PRAGMA user_version = 8;
                """, transaction: upgrade);
            upgrade.Commit();
            version = 8;
        }

        if (version == 8)
        {
            // HEIC orientation comes from irot, and its size was swapped a second time: inspect again.
            using var upgrade = connection.BeginTransaction();
            connection.Execute("""
                UPDATE media SET mtime = 0 WHERE format = 5;
                PRAGMA user_version = 9;
                """, transaction: upgrade);
            upgrade.Commit();
            version = 9;
        }

        if (version == 9)
        {
            using var upgrade = connection.BeginTransaction();
            connection.Execute(ContentVectorsTable + "PRAGMA user_version = 10;", transaction: upgrade);
            upgrade.Commit();
            version = 10;
        }

        if (version == 10)
        {
            using var upgrade = connection.BeginTransaction();
            connection.Execute(FaceTables + "PRAGMA user_version = 11;", transaction: upgrade);
            upgrade.Commit();
            version = 11;
        }

        if (version == 11)
        {
            using var upgrade = connection.BeginTransaction();
            connection.Execute("CREATE INDEX IF NOT EXISTS content_vectors_stamp ON content_vectors(media_id, thumb_stamp, image_rev); PRAGMA user_version = 12;", transaction: upgrade);
            upgrade.Commit();
            version = 12;
        }

        if (version == 12)
        {
            using var upgrade = connection.BeginTransaction();
            connection.Execute(MeshSyncTables + "PRAGMA user_version = 13;", transaction: upgrade);
            upgrade.Commit();
            return;
        }

        using var transaction = connection.BeginTransaction();
        connection.Execute("""
            DROP TABLE IF EXISTS folders;
            DROP TABLE IF EXISTS media;
            DROP TABLE IF EXISTS content_vectors;
            DROP TABLE IF EXISTS faces;
            DROP TABLE IF EXISTS face_scans;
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
                hdr INTEGER NOT NULL DEFAULT 0,
                thumb_stamp INTEGER NOT NULL DEFAULT 0,
                thumb_error TEXT,
                image_rev INTEGER NOT NULL DEFAULT 0,
                edit_count INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX media_folder ON media(folder_id, taken_at, id);
            CREATE INDEX media_taken ON media(taken_at DESC, id DESC);
            """ + ContentVectorsTable + FaceTables + MeshSyncTables, transaction: transaction);
        connection.Execute($"PRAGMA user_version={SchemaVersion}", transaction: transaction);
        transaction.Commit();
    }
}
