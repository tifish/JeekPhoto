using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using JeekTools;
using JeekTools.Sync;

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

    /// <summary>"direct" when paired via one-time QR/code, "mesh" when auto-authorized via mesh proof.</summary>
    public string Source { get; set; } = "direct";

    /// <summary>"phone", "viewer", or "server".</summary>
    public string Role { get; set; } = "phone";

    /// <summary>Name of the peer that introduced this device, if any.</summary>
    public string IntroducedBy { get; set; } = "";

    /// <summary>Whether folder/metadata sync is enabled for this device on this PC.</summary>
    public bool SyncEnabled { get; set; } = true;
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
    public (PairedDevice Device, string Token) Add(string name) =>
        AddOrAuthorize(requestedDeviceId: null, name: name, source: "direct", role: "phone", introducedBy: "", defaultSyncEnabled: true);

    /// <summary>
    /// Creates or re-authorizes a device (preserving a valid requested ID for mesh peers) and returns a fresh 256-bit token.
    /// </summary>
    public (PairedDevice Device, string Token) AddOrAuthorize(
        string? requestedDeviceId,
        string name,
        string source = "direct",
        string role = "phone",
        string introducedBy = "",
        bool defaultSyncEnabled = true)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var tokenHash = Hash(token);
        var cleanName = string.IsNullOrWhiteSpace(name) ? "设备" : name.Trim()[..Math.Min(name.Trim().Length, 60)];
        var cleanRole = role is "server" or "phone" or "viewer" ? role : "phone";
        var cleanSource = source == "mesh" ? "mesh" : "direct";
        var cleanIntroducer = (introducedBy ?? "").Trim();
        if (cleanIntroducer.Length > 100) cleanIntroducer = cleanIntroducer[..100];

        var normalizedId = MeshTrust.IsValidDeviceId(requestedDeviceId) ? requestedDeviceId!.Trim() : null;
        PairedDevice result;
        lock (_gate)
        {
            var existing = normalizedId is not null
                ? _devices.FirstOrDefault(d => string.Equals(d.Id, normalizedId, StringComparison.Ordinal))
                : null;
            if (existing is not null)
            {
                if (!string.IsNullOrEmpty(existing.TokenHash))
                    _byHash.TryRemove(existing.TokenHash, out _);
                existing.Name = cleanName;
                existing.Role = cleanRole;
                existing.TokenHash = tokenHash;
                existing.LastSeenAt = DateTimeOffset.Now;
                if (cleanSource == "direct")
                {
                    existing.Source = "direct";
                    existing.SyncEnabled = true;
                }
                else if (string.IsNullOrEmpty(existing.IntroducedBy) && cleanIntroducer.Length > 0)
                {
                    existing.IntroducedBy = cleanIntroducer;
                }
                _byHash[tokenHash] = existing;
                Save();
                result = Copy(existing);
            }
            else
            {
                var device = new PairedDevice
                {
                    Id = normalizedId ?? Base64Url(RandomNumberGenerator.GetBytes(6)),
                    Name = cleanName,
                    TokenHash = tokenHash,
                    CreatedAt = DateTimeOffset.Now,
                    Source = cleanSource,
                    Role = cleanRole,
                    IntroducedBy = cleanIntroducer,
                    SyncEnabled = defaultSyncEnabled,
                };
                _devices.Add(device);
                _byHash[device.TokenHash] = device;
                Save();
                result = Copy(device);
            }
        }

        Changed?.Invoke();
        return (result, token);
    }

    public bool SetSyncEnabled(string id, bool enabled)
    {
        lock (_gate)
        {
            var device = _devices.FirstOrDefault(d => d.Id == id);
            if (device is null)
                return false;
            if (device.SyncEnabled == enabled)
                return true;
            device.SyncEnabled = enabled;
            Save();
        }

        Changed?.Invoke();
        return true;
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
        Source = string.IsNullOrEmpty(d.Source) ? "direct" : d.Source,
        Role = string.IsNullOrEmpty(d.Role) ? "phone" : d.Role,
        IntroducedBy = d.IntroducedBy ?? "",
        SyncEnabled = d.SyncEnabled,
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
