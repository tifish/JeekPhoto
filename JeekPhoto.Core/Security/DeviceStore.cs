using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using JeekTools;

namespace JeekPhoto.Core.Security;

public sealed class PairedDevice
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>SHA-256 of the token; the token itself is never stored.</summary>
    public string TokenHash { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastSeenAt { get; set; }

    public string? LastAddress { get; set; }
}

/// <summary>
/// Phones paired with this server. Everyone shares the same library, but each phone holds its own
/// 256-bit token so a lost phone can be revoked alone. Only token hashes are persisted.
/// </summary>
public sealed class DeviceStore
{
    private static readonly TimeSpan SeenPersistInterval = TimeSpan.FromMinutes(5);

    private readonly string _path;
    private readonly object _gate = new();
    private readonly List<PairedDevice> _devices;
    private readonly ConcurrentDictionary<string, PairedDevice> _byHash = new(StringComparer.Ordinal);
    private DateTimeOffset _lastPersist = DateTimeOffset.MinValue;

    public DeviceStore(string path)
    {
        _path = path;
        _devices = Load(path);
        foreach (var device in _devices)
            _byHash[device.TokenHash] = device;
    }

    public event Action? Changed;

    public IReadOnlyList<PairedDevice> List()
    {
        lock (_gate)
            return _devices.Select(Copy).ToList();
    }

    /// <summary>Creates a device and returns its token, the only time the token exists in clear.</summary>
    public (PairedDevice Device, string Token) Add(string name)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var device = new PairedDevice
        {
            Id = Base64Url(RandomNumberGenerator.GetBytes(6)),
            Name = string.IsNullOrWhiteSpace(name) ? "手机" : name.Trim()[..Math.Min(name.Trim().Length, 60)],
            TokenHash = Hash(token),
            CreatedAt = DateTimeOffset.Now,
        };
        lock (_gate)
        {
            _devices.Add(device);
            _byHash[device.TokenHash] = device;
            Save();
        }

        Changed?.Invoke();
        return (Copy(device), token);
    }

    /// <summary>A token valid only for this process (Debug MCP); never written to disk.</summary>
    public string AddEphemeral(string name)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        _byHash[Hash(token)] = new PairedDevice { Id = "ephemeral", Name = name, CreatedAt = DateTimeOffset.Now };
        return token;
    }

    public bool Revoke(string id)
    {
        lock (_gate)
        {
            var device = _devices.FirstOrDefault(d => d.Id == id);
            if (device is null)
                return false;
            _devices.Remove(device);
            _byHash.TryRemove(device.TokenHash, out _);
            Save();
        }

        Changed?.Invoke();
        return true;
    }

    public bool Rename(string id, string name)
    {
        lock (_gate)
        {
            var device = _devices.FirstOrDefault(d => d.Id == id);
            if (device is null || string.IsNullOrWhiteSpace(name))
                return false;
            device.Name = name.Trim();
            Save();
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>Validates a token and records when and from where the device was last seen.</summary>
    public PairedDevice? Authenticate(string token, string? address)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100 || !_byHash.TryGetValue(Hash(token), out var device))
            return null;

        var now = DateTimeOffset.Now;
        device.LastSeenAt = now;
        device.LastAddress = address;
        if (device.Id != "ephemeral" && now - _lastPersist > SeenPersistInterval)
        {
            lock (_gate)
            {
                _lastPersist = now;
                Save();
            }
        }

        return device;
    }

    internal static string Hash(string token) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    internal static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static PairedDevice Copy(PairedDevice d) => new()
    {
        Id = d.Id,
        Name = d.Name,
        TokenHash = d.TokenHash,
        CreatedAt = d.CreatedAt,
        LastSeenAt = d.LastSeenAt,
        LastAddress = d.LastAddress,
    };

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        SharedDataFile.WriteAllTextAtomic(_path, JsonSerializer.Serialize(_devices, CoreJsonContext.Default.ListPairedDevice));
    }

    private static List<PairedDevice> Load(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllText(path), CoreJsonContext.Default.ListPairedDevice) ?? []
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
