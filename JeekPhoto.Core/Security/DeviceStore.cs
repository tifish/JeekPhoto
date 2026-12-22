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

    /// <summary>Last metadata update timestamp (UTC Unix ms) for conflict-free mesh propagation.</summary>
    public long UpdatedAtMs { get; set; }

    /// <summary>In-memory test/debug device; never persisted to Devices.json or propagated via mesh.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEphemeral { get; set; }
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
    private readonly List<PairedDevice> _ephemeralDevices = [];
    private readonly ConcurrentDictionary<string, PairedDevice> _byHash = new(StringComparer.Ordinal);
    private DateTimeOffset _lastPersist = DateTimeOffset.MinValue;

    public DeviceStore(string path)
    {
        _path = path;
        _devices = Load(path);
        foreach (var device in _devices)
        {
            if (device.UpdatedAtMs <= 0 && device.CreatedAt > DateTimeOffset.MinValue)
                device.UpdatedAtMs = device.CreatedAt.ToUnixTimeMilliseconds();
            if (!string.IsNullOrEmpty(device.TokenHash))
                _byHash[device.TokenHash] = device;
        }
    }

    public event Action? Changed;

    public IReadOnlyList<PairedDevice> List()
    {
        lock (_gate)
            return _devices.Concat(_ephemeralDevices).Select(Copy).ToList();
    }

    public bool IsEphemeralDevice(string id)
    {
        if (string.Equals(id, "ephemeral", StringComparison.Ordinal))
            return true;
        lock (_gate)
            return _ephemeralDevices.Any(d => string.Equals(d.Id, id, StringComparison.Ordinal));
    }

    /// <summary>
    /// Creates or re-authorizes a device (preserving a valid requested ID) and returns a fresh 256-bit token.
    /// When <paramref name="ephemeral"/> is true, the device lives in memory only and is never written to disk.
    /// </summary>
    public (PairedDevice Device, string Token) AddOrAuthorize(
        string? requestedDeviceId,
        string name,
        string source = "direct",
        string role = "phone",
        string introducedBy = "",
        bool ephemeral = false)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var tokenHash = Hash(token);
        var cleanName = string.IsNullOrWhiteSpace(name) ? "设备" : name.Trim()[..Math.Min(name.Trim().Length, 60)];
        var cleanRole = role is "server" or "phone" or "viewer" ? role : "phone";
        var cleanSource = source == "mesh" ? "mesh" : "direct";
        var cleanIntroducer = (introducedBy ?? "").Trim();
        if (cleanIntroducer.Length > 100) cleanIntroducer = cleanIntroducer[..100];

        var normalizedId = MeshTrust.IsValidDeviceId(requestedDeviceId) ? requestedDeviceId!.Trim() : null;
        var now = DateTimeOffset.Now;
        var nowMs = now.ToUnixTimeMilliseconds();
        PairedDevice result;
        lock (_gate)
        {
            if (ephemeral)
            {
                var ephemeralId = ResolveEphemeralIdLocked(normalizedId);
                var existingEphemeral = _ephemeralDevices.FirstOrDefault(d => string.Equals(d.Id, ephemeralId, StringComparison.Ordinal));
                if (existingEphemeral is not null)
                {
                    if (!string.IsNullOrEmpty(existingEphemeral.TokenHash))
                        _byHash.TryRemove(existingEphemeral.TokenHash, out _);
                    existingEphemeral.Name = cleanName;
                    existingEphemeral.Role = cleanRole;
                    existingEphemeral.TokenHash = tokenHash;
                    existingEphemeral.LastSeenAt = now;
                    existingEphemeral.UpdatedAtMs = Math.Max(existingEphemeral.UpdatedAtMs, nowMs);
                    _byHash[tokenHash] = existingEphemeral;
                    result = Copy(existingEphemeral);
                }
                else
                {
                    var device = new PairedDevice
                    {
                        Id = ephemeralId,
                        Name = cleanName,
                        TokenHash = tokenHash,
                        CreatedAt = now,
                        Source = cleanSource,
                        Role = cleanRole,
                        IntroducedBy = cleanIntroducer,
                        UpdatedAtMs = nowMs,
                        IsEphemeral = true,
                    };
                    _ephemeralDevices.Add(device);
                    _byHash[device.TokenHash] = device;
                    result = Copy(device);
                }
            }
            else
            {
                if (normalizedId is not null)
                {
                    var staleEphemeral = _ephemeralDevices.FirstOrDefault(d => string.Equals(d.Id, normalizedId, StringComparison.Ordinal));
                    if (staleEphemeral is not null)
                    {
                        _ephemeralDevices.Remove(staleEphemeral);
                        if (!string.IsNullOrEmpty(staleEphemeral.TokenHash))
                            _byHash.TryRemove(staleEphemeral.TokenHash, out _);
                    }
                }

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
                    existing.LastSeenAt = now;
                    existing.UpdatedAtMs = Math.Max(existing.UpdatedAtMs, nowMs);
                    if (cleanSource == "direct")
                    {
                        existing.Source = "direct";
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
                        CreatedAt = now,
                        Source = cleanSource,
                        Role = cleanRole,
                        IntroducedBy = cleanIntroducer,
                        UpdatedAtMs = nowMs,
                    };
                    _devices.Add(device);
                    _byHash[device.TokenHash] = device;
                    Save();
                    result = Copy(device);
                }
            }
        }

        Changed?.Invoke();
        return (result, token);
    }

    private string ResolveEphemeralIdLocked(string? normalizedId)
    {
        if (normalizedId is null)
            return "ephemeral-" + Base64Url(RandomNumberGenerator.GetBytes(6));

        var collidesWithPersistent = _devices.Any(d => string.Equals(d.Id, normalizedId, StringComparison.Ordinal));
        if (!collidesWithPersistent)
            return normalizedId;

        const string prefix = "ephemeral-";
        var suffixLen = Math.Min(normalizedId.Length, 64 - prefix.Length);
        return prefix + normalizedId[..suffixLen];
    }

    /// <summary>
    /// Idempotently merges a trusted phone or viewer device inherited from another desktop peer in the mesh.
    /// Does not mint a token (the client obtains its own independent token via MeshTrust challenge-response).
    /// </summary>
    public bool UpsertMeshDevice(
        string deviceId,
        string name,
        string role,
        string introducedBy,
        long updatedAtMs)
    {
        if (!MeshTrust.IsValidDeviceId(deviceId))
            return false;
        var cleanRole = role is "phone" or "viewer" ? role : null;
        if (cleanRole is null)
            return false;

        var id = deviceId.Trim();
        var cleanName = string.IsNullOrWhiteSpace(name) ? "设备" : name.Trim()[..Math.Min(name.Trim().Length, 60)];
        var cleanIntroducer = (introducedBy ?? "").Trim();
        if (cleanIntroducer.Length > 100) cleanIntroducer = cleanIntroducer[..100];
        var effectiveTs = updatedAtMs > 0 ? updatedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var changed = false;
        lock (_gate)
        {
            var existing = _devices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));
            if (existing is null)
            {
                _devices.Add(new PairedDevice
                {
                    Id = id,
                    Name = cleanName,
                    TokenHash = "",
                    CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(effectiveTs).ToLocalTime(),
                    Source = "mesh",
                    Role = cleanRole,
                    IntroducedBy = cleanIntroducer,
                    UpdatedAtMs = effectiveTs,
                });
                changed = true;
            }
            else
            {
                if (effectiveTs > existing.UpdatedAtMs)
                {
                    if (!string.Equals(existing.Name, cleanName, StringComparison.Ordinal))
                    {
                        existing.Name = cleanName;
                        changed = true;
                    }
                    if (!string.Equals(existing.Role, cleanRole, StringComparison.Ordinal))
                    {
                        existing.Role = cleanRole;
                        changed = true;
                    }
                    existing.UpdatedAtMs = effectiveTs;
                }

                if (string.IsNullOrEmpty(existing.IntroducedBy)
                    && existing.Source == "mesh"
                    && cleanIntroducer.Length > 0)
                {
                    existing.IntroducedBy = cleanIntroducer;
                    changed = true;
                }
            }

            if (changed)
                Save();
        }

        if (changed)
            Changed?.Invoke();
        return changed;
    }

    /// <summary>A token valid only for this process (Debug MCP); never written to disk.</summary>
    public string AddEphemeral(string name)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        _byHash[Hash(token)] = new PairedDevice { Id = "ephemeral", Name = name, CreatedAt = DateTimeOffset.Now, IsEphemeral = true };
        return token;
    }

    public bool Revoke(string id)
    {
        lock (_gate)
        {
            var ephemeral = _ephemeralDevices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));
            if (ephemeral is not null)
            {
                _ephemeralDevices.Remove(ephemeral);
                if (!string.IsNullOrEmpty(ephemeral.TokenHash))
                    _byHash.TryRemove(ephemeral.TokenHash, out _);
            }
            else
            {
                var device = _devices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));
                if (device is null)
                    return false;
                _devices.Remove(device);
                if (!string.IsNullOrEmpty(device.TokenHash))
                    _byHash.TryRemove(device.TokenHash, out _);
                Save();
            }
        }

        Changed?.Invoke();
        return true;
    }

    public bool Rename(string id, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        var trimmed = name.Trim();
        var cleanName = trimmed[..Math.Min(trimmed.Length, 60)];
        lock (_gate)
        {
            var ephemeral = _ephemeralDevices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));
            if (ephemeral is not null)
            {
                ephemeral.Name = cleanName;
                ephemeral.UpdatedAtMs = Math.Max(ephemeral.UpdatedAtMs + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
            else
            {
                var device = _devices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));
                if (device is null)
                    return false;
                device.Name = cleanName;
                device.UpdatedAtMs = Math.Max(device.UpdatedAtMs + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                Save();
            }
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
        lock (_gate)
        {
            device.LastSeenAt = now;
            device.LastAddress = address;
            if (!device.IsEphemeral && device.Id != "ephemeral" && now - _lastPersist > SeenPersistInterval)
            {
                _lastPersist = now;
                Save();
            }

            return Copy(device);
        }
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
        UpdatedAtMs = d.UpdatedAtMs,
        IsEphemeral = d.IsEphemeral,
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
