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

    /// <summary>Total size of the cached files.</summary>
    public long Size()
    {
        long total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(_directory).EnumerateFiles())
            {
                if (file.Name.EndsWith(".tmp", StringComparison.Ordinal))
                    continue;
                try
                {
                    total += file.Length;
                }
                catch (IOException)
                {
                }
            }
        }
        catch (IOException)
        {
        }

        return total;
    }

    public void Clear()
    {
        try
        {
            foreach (var file in new DirectoryInfo(_directory).EnumerateFiles())
                TryDelete(file.FullName);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Deletes the least recently used files until the cache fits its limit, and leftover temporary files.</summary>
    public void Trim()
    {
        if (Interlocked.Exchange(ref _trimming, 1) == 1)
            return;
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-1);
            var cached = new List<(string Path, long Length, DateTime LastAccess)>();
            long total = 0;
            foreach (var file in new DirectoryInfo(_directory).EnumerateFiles())
            {
                try
                {
                    if (file.Name.EndsWith(".tmp", StringComparison.Ordinal))
                    {
                        if (file.LastWriteTimeUtc < cutoff)
                            TryDelete(file.FullName);
                        continue;
                    }

                    var len = file.Length;
                    total += len;
                    cached.Add((file.FullName, len, file.LastAccessTimeUtc));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            var limit = _limit();
            foreach (var entry in cached.OrderBy(f => f.LastAccess))
            {
                if (total <= limit)
                    break;
                total -= entry.Length;
                TryDelete(entry.Path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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
