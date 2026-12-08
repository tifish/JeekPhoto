using System.Text.Json;

namespace JeekPhoto.Core.Library;

/// <summary>
/// Favorite photos and videos, shared by every paired phone. Kept in the data directory by path
/// relative to the photo root, not by id: the index in the cache can be rebuilt (new ids), the
/// favorites cannot. The index mirrors them in its favorites table for filtering.
/// </summary>
public sealed class FavoriteStore(string file)
{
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

    /// <summary>Updates stored paths after files or folders were renamed or moved.</summary>
    public bool RenamePaths(IReadOnlyDictionary<string, string> renames)
    {
        if (renames.Count == 0)
            return false;
        lock (_lock)
        {
            var paths = Load();
            var changed = false;
            foreach (var (oldPath, newPath) in renames)
            {
                if (paths.Remove(oldPath))
                {
                    paths.Add(newPath);
                    changed = true;
                }
            }

            if (changed)
                Save(paths);
            return changed;
        }
    }

    /// <summary>Removes stored paths after files or folders were deleted.</summary>
    public bool RemovePaths(IEnumerable<string> removed)
    {
        lock (_lock)
        {
            var paths = Load();
            var changed = false;
            foreach (var path in removed)
                changed |= paths.Remove(path);
            if (changed)
                Save(paths);
            return changed;
        }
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
                File.Copy(file, file + ".bad", overwrite: true);
            _paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return _paths;
    }

    private void Save(HashSet<string> paths)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp";
        var relaxedContext = new CoreJsonContext(new JsonSerializerOptions(CoreJsonContext.Default.Options)
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        File.WriteAllText(temp, JsonSerializer.Serialize(
            paths.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            relaxedContext.ListString));
        File.Move(temp, file, overwrite: true);
    }
}
