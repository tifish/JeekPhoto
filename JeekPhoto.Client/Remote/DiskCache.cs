namespace JeekPhoto.Client.Remote;

/// <summary>
/// Files kept by key up to a size limit; the least recently used go first. Keys carry the
/// item's version, so an entry never goes stale: a changed photo has a new key. Writes go to a
/// temporary file first, so a half-written image is never read.
/// </summary>
public sealed class DiskCache
{
    private readonly string _directory;
    private readonly Func<long> _limit;
    private int _writes;
    private int _trimming;

    public DiskCache(string directory, Func<long> limit)
    {
        _directory = directory;
        _limit = limit;
        Directory.CreateDirectory(directory);
        _ = Task.Run(Trim);
    }

    public string Root => _directory;

    private string PathOf(string key) => Path.Combine(_directory, key);

    /// <summary>The cached file opened for reading, or null; a hit counts as a use.</summary>
    public FileStream? Open(string key)
    {
        var path = PathOf(key);
        try
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.Asynchronous);
            try
            {
                File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
            }
            catch (IOException)
            {
            }

            return stream;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool Contains(string key) => File.Exists(PathOf(key));

    /// <summary>The cached file's path, or null.</summary>
    public string? FileOf(string key) => File.Exists(PathOf(key)) ? PathOf(key) : null;

    /// <summary>Copies the stream into the cache and returns the cached file opened for reading.</summary>
    public async Task<FileStream?> StoreAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                await content.CopyToAsync(file, cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }

        if (Interlocked.Increment(ref _writes) % 200 == 0)
            _ = Task.Run(Trim);
        return Open(key);
    }

    public void Delete(string key) => TryDelete(PathOf(key));

    /// <summary>Total size of the cached files.</summary>
    public long Size() => new DirectoryInfo(_directory).EnumerateFiles().Sum(f => f.Length);

    public void Clear()
    {
        foreach (var file in new DirectoryInfo(_directory).EnumerateFiles())
            TryDelete(file.FullName);
    }

    /// <summary>Deletes the least recently used files until the cache fits its limit, and leftover temporary files.</summary>
    public void Trim()
    {
        if (Interlocked.Exchange(ref _trimming, 1) == 1)
            return;
        try
        {
            var files = new DirectoryInfo(_directory).EnumerateFiles().ToList();
            foreach (var temp in files.Where(f => f.Name.EndsWith(".tmp", StringComparison.Ordinal) && f.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1)))
                TryDelete(temp.FullName);
            var total = files.Sum(f => f.Length);
            var limit = _limit();
            foreach (var file in files.OrderBy(f => f.LastAccessTimeUtc))
            {
                if (total <= limit)
                    break;
                total -= file.Length;
                TryDelete(file.FullName);
            }
        }
        catch (IOException)
        {
        }
        finally
        {
            Volatile.Write(ref _trimming, 0);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
