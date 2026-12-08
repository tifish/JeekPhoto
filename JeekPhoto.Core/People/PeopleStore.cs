using System.Text.Json;
using System.Text.Json.Serialization;

namespace JeekPhoto.Core.People;

/// <summary>A face by where it is: the photo's path relative to the root and its box relative to the picture (0..1).</summary>
public sealed record FaceRef(string Path, float X, float Y, float W, float H)
{
    /// <summary>Overlap of two boxes in the same picture: intersection over union.</summary>
    public float Iou(float x, float y, float w, float h)
    {
        var iw = Math.Max(0, Math.Min(X + W, x + w) - Math.Max(X, x));
        var ih = Math.Max(0, Math.Min(Y + H, y + h) - Math.Max(Y, y));
        var intersection = iw * ih;
        var union = W * H + w * h - intersection;
        return union > 0 ? intersection / union : 0;
    }
}

public sealed class PersonRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>Faces the family said are this person (naming a group records all of its faces).</summary>
    public List<FaceRef> Faces { get; set; } = [];

    /// <summary>Faces the family said are not this person; never given to them.</summary>
    public List<FaceRef> NotFaces { get; set; } = [];
}

/// <summary>
/// Named people, shared by every paired phone (Data/People.json). Faces are kept by path and box,
/// not by id or group: the index can be rebuilt and groups change with every clustering.
/// </summary>
public sealed class PeopleStore(string file)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Lock _lock = new();
    private List<PersonRecord>? _people;

    public event Action? Changed;

    /// <summary>A copy of everyone, safe to read while the store changes.</summary>
    public List<PersonRecord> Snapshot()
    {
        lock (_lock)
        {
            return Load().Select(p => new PersonRecord { Id = p.Id, Name = p.Name, Faces = [.. p.Faces], NotFaces = [.. p.NotFaces] }).ToList();
        }
    }

    /// <summary>Changes the people under the store's lock and saves them.</summary>
    public T Update<T>(Func<List<PersonRecord>, T> change)
    {
        T result;
        lock (_lock)
        {
            var people = Load();
            result = change(people);
            Save(people);
        }
        Changed?.Invoke();
        return result;
    }

    /// <summary>Updates face references after media files or folders were renamed or moved.</summary>
    public bool RenamePaths(IReadOnlyDictionary<string, string> renames)
    {
        if (renames.Count == 0)
            return false;
        lock (_lock)
        {
            var people = Load();
            var changed = false;
            foreach (var person in people)
            {
                changed |= RewriteRefs(person.Faces, renames);
                changed |= RewriteRefs(person.NotFaces, renames);
            }

            if (changed)
                Save(people);
            return changed;
        }
    }

    /// <summary>Drops face references for deleted media paths.</summary>
    public bool RemovePaths(IReadOnlySet<string> removed)
    {
        if (removed.Count == 0)
            return false;
        lock (_lock)
        {
            var people = Load();
            var changed = false;
            foreach (var person in people)
            {
                if (person.Faces.RemoveAll(f => removed.Contains(f.Path)) > 0)
                    changed = true;
                if (person.NotFaces.RemoveAll(f => removed.Contains(f.Path)) > 0)
                    changed = true;
            }

            if (changed)
                Save(people);
            return changed;
        }
    }

    private static bool RewriteRefs(List<FaceRef> refs, IReadOnlyDictionary<string, string> renames)
    {
        var changed = false;
        for (var i = 0; i < refs.Count; i++)
        {
            if (renames.TryGetValue(refs[i].Path, out var updated))
            {
                refs[i] = refs[i] with { Path = updated };
                changed = true;
            }
        }

        return changed;
    }

    private List<PersonRecord> Load()
    {
        if (_people is not null)
            return _people;
        try
        {
            _people = File.Exists(file)
                ? JsonSerializer.Deserialize(File.ReadAllText(file), CoreJsonContext.Default.ListPersonRecord) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // Keep the unreadable file: the next save would overwrite it.
            if (ex is JsonException)
                File.Copy(file, file + ".bad", overwrite: true);
            _people = [];
        }

        return _people;
    }

    private void Save(List<PersonRecord> people)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp";
        var relaxedContext = new CoreJsonContext(new JsonSerializerOptions(CoreJsonContext.Default.Options)
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        File.WriteAllText(temp, JsonSerializer.Serialize(people, relaxedContext.ListPersonRecord));
        File.Move(temp, file, overwrite: true);
    }
}
