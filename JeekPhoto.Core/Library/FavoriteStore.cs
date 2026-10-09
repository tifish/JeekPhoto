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
            return true;
        }
    }

    private HashSet<string> Load()
    {
        if (_paths is not null)
            return _paths;
        try
        {
            _paths = File.Exists(file)
                ? new HashSet<string>(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(file)) ?? [], StringComparer.OrdinalIgnoreCase)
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
        File.WriteAllText(temp, JsonSerializer.Serialize(paths.Order(StringComparer.OrdinalIgnoreCase), new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
        File.Move(temp, file, overwrite: true);
    }
}
