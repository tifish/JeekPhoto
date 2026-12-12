using System.Text.Json;
using JeekTools;

namespace JeekPhoto.Core.Library;

/// <summary>
/// Favorite photos and videos, shared by every paired phone. Kept in the data directory by path
/// relative to the photo root, not by id: the index in the cache can be rebuilt (new ids), the
/// favorites cannot. The index mirrors them in its favorites table for filtering.
/// </summary>
public sealed class FavoriteStore(string file)
{
    private static readonly CoreJsonContext RelaxedJson = new(new JsonSerializerOptions(CoreJsonContext.Default.Options)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    private readonly Lock _lock = new();
    private HashSet<string>? _paths;

    public event Action<string, bool>? FavoriteChanged;

    public IReadOnlyList<string> Paths()
    {
        lock (_lock)
            return Load().Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Adds or removes a path; true when that changed anything.</summary>
    public bool Set(string relPath, bool favorite)
    {
        lock (_lock)
        {
            var paths = Load();
            if (!(favorite ? paths.Add(relPath) : paths.Remove(relPath)))
                return false;
            Save(paths);
        }
        FavoriteChanged?.Invoke(relPath, favorite);
        return true;
    }

    /// <summary>Applies a batch of favorite updates in a single save; true when anything changed.</summary>
    public bool SetBatch(IEnumerable<(string RelPath, bool Favorite)> updates)
    {
        var applied = new List<(string RelPath, bool Favorite)>();
        lock (_lock)
        {
            var paths = Load();
            foreach (var (relPath, favorite) in updates)
            {
                if (favorite ? paths.Add(relPath) : paths.Remove(relPath))
                    applied.Add((relPath, favorite));
            }

            if (applied.Count > 0)
                Save(paths);
        }

        foreach (var (relPath, favorite) in applied)
            FavoriteChanged?.Invoke(relPath, favorite);
        return applied.Count > 0;
    }

    /// <summary>Updates stored paths after files or folders were renamed or moved.</summary>
    public bool RenamePaths(IReadOnlyDictionary<string, string> renames)
    {
        if (renames.Count == 0)
            return false;
        var applied = new List<(string OldPath, string NewPath)>();
        lock (_lock)
        {
            var paths = Load();
            foreach (var (oldPath, newPath) in renames)
            {
                if (paths.Remove(oldPath))
                {
                    paths.Add(newPath);
                    applied.Add((oldPath, newPath));
                }
            }

            if (applied.Count > 0)
                Save(paths);
        }

        foreach (var (oldPath, newPath) in applied)
        {
            FavoriteChanged?.Invoke(oldPath, false);
            FavoriteChanged?.Invoke(newPath, true);
        }

        return applied.Count > 0;
    }

    /// <summary>Removes stored paths after files or folders were deleted.</summary>
    public bool RemovePaths(IEnumerable<string> removed)
    {
        var applied = new List<string>();
        lock (_lock)
        {
            var paths = Load();
            foreach (var path in removed)
            {
                if (paths.Remove(path))
                    applied.Add(path);
            }

            if (applied.Count > 0)
                Save(paths);
        }

        foreach (var path in applied)
            FavoriteChanged?.Invoke(path, false);
        return applied.Count > 0;
    }

    private HashSet<string> Load()
    {
        if (_paths is not null)
            return _paths;
        try
        {
            _paths = File.Exists(file)
                ? new HashSet<string>(JsonSerializer.Deserialize(File.ReadAllText(file), CoreJsonContext.Default.ListString) ?? [], StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // Keep the unreadable file: the next save would overwrite it.
            if (ex is JsonException)
            {
                try
                {
                    File.Copy(file, file + ".bad", overwrite: true);
                }
                catch (IOException)
                {
                }
            }
            _paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return _paths;
    }

    private void Save(HashSet<string> paths) =>
        SharedDataFile.WriteAllTextAtomic(file, JsonSerializer.Serialize(
            paths.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            RelaxedJson.ListString));
}
