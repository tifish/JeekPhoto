using Dapper;
using Microsoft.Data.Sqlite;

namespace JeekPhoto.Core.Library;

/// <summary>
/// Keeps expensive background queries until another connection commits. data_version must be
/// read on the SAME connection each time; a pooled connection's version is not comparable.
/// Paused readers use the last snapshot without touching SQLite, even on a cache miss.
/// </summary>
internal sealed class DatabaseReadCache(Func<SqliteConnection> open) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (long Version, object? Value)> _values = [];
    private SqliteConnection? _connection;
    private bool _disposed;
    public long Refreshes { get; private set; }

    public T Read<T>(string key, Func<SqliteConnection, T> query, bool allowRefresh = true)
    {
        lock (_gate)
        {
            var found = _values.TryGetValue(key, out var cached);
            if (_disposed)
                return found ? (T)cached.Value! : throw new ObjectDisposedException(nameof(DatabaseReadCache));
            if (!allowRefresh)
                return found ? (T)cached.Value! : default!;
            _connection ??= open();
            var version = _connection.ExecuteScalar<long>("PRAGMA data_version");
            if (found && cached.Version == version)
                return (T)cached.Value!;
            var value = query(_connection);
            _values[key] = (version, value);
            Refreshes++;
            return value;
        }
    }

    // File-backed results (converted videos) can change without a SQLite write.
    public void Invalidate()
    {
        lock (_gate)
            foreach (var key in _values.Keys.ToArray())
                _values[key] = (-1, _values[key].Value);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _connection?.Dispose();
            _connection = null;
        }
    }
}
