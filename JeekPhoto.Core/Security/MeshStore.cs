using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JeekPhoto.Core.Api;
using JeekTools;
using JeekTools.Sync;

namespace JeekPhoto.Core.Security;

public sealed class MeshPeerRecord
{
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Platform { get; set; } = "windows";
    public string Role { get; set; } = "server";
    public string Fingerprint { get; set; } = "";
    public List<string> LanHosts { get; set; } = [];
    public string PublicHost { get; set; } = "";
    public string LastHost { get; set; } = "";
    public string Source { get; set; } = "direct";
    public string IntroducedBy { get; set; } = "";
    public bool SyncEnabled { get; set; }
    public string ProtectedToken { get; set; } = "";
    public long UpdatedAtMs { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public string LastSyncSummary { get; set; } = "";
    public string? LastError { get; set; }

    [JsonIgnore]
    public bool HasToken => !string.IsNullOrEmpty(ProtectedToken);
}

internal sealed class MeshStoreData
{
    public string DeviceId { get; set; } = "";
    public string MeshId { get; set; } = "";
    public string ProtectedMeshKey { get; set; } = "";
    public List<string> ProtectedAcceptedKeys { get; set; } = [];
    public List<MeshPeerRecord> Peers { get; set; } = [];
    public List<MeshPeerDto> Directory { get; set; } = [];
    public List<MeshRevocationDto> Revoked { get; set; } = [];
}

/// <summary>
/// Persisted decentralized mesh identity, DPAPI-protected shared mesh keys, peer directory,
/// revocation tombstones, and per-peer sync toggles (Data/Mesh.json).
/// </summary>
public sealed class MeshStore
{
    private const string DpapiPrefix = "dpapi:";
    private static readonly byte[] Entropy = "JeekPhoto.MeshStore.v1"u8.ToArray();

    private readonly string _path;
    private readonly object _gate = new();
    private readonly MeshStoreData _data;

    public MeshStore(string path)
    {
        _path = path;
        _data = Load(path);
        if (EnsureInitializedLocked())
            SaveLocked();
    }

    public event Action? Changed;

    public string DeviceId
    {
        get { lock (_gate) return _data.DeviceId; }
    }

    public string MeshId
    {
        get { lock (_gate) return _data.MeshId; }
    }

    public (string DeviceId, string MeshId, string MeshKey, IReadOnlyList<string> AcceptedKeys) GetIdentity()
    {
        lock (_gate)
        {
            var primary = UnprotectSecret(_data.ProtectedMeshKey);
            var keys = new List<string>();
            if (MeshTrust.IsValidHex64(primary))
                keys.Add(primary.ToLowerInvariant());
            foreach (var raw in _data.ProtectedAcceptedKeys)
            {
                var un = UnprotectSecret(raw);
                if (MeshTrust.IsValidHex64(un))
                {
                    var norm = un.ToLowerInvariant();
                    if (!keys.Contains(norm, StringComparer.Ordinal))
                        keys.Add(norm);
                }
            }
            return (_data.DeviceId, _data.MeshId, primary.ToLowerInvariant(), keys);
        }
    }

    public IReadOnlyList<MeshPeerRecord> ListPeers()
    {
        lock (_gate)
            return _data.Peers.Select(CopyPeer).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public MeshPeerRecord? GetPeer(string deviceId)
    {
        lock (_gate)
        {
            var p = _data.Peers.FirstOrDefault(x => string.Equals(x.DeviceId, deviceId, StringComparison.Ordinal));
            return p is null ? null : CopyPeer(p);
        }
    }

    public string GetPeerToken(string deviceId)
    {
        lock (_gate)
        {
            var p = _data.Peers.FirstOrDefault(x => string.Equals(x.DeviceId, deviceId, StringComparison.Ordinal));
            return p is null ? "" : UnprotectSecret(p.ProtectedToken);
        }
    }

    public bool IsRevoked(string deviceId)
    {
        if (!MeshTrust.IsValidDeviceId(deviceId)) return false;
        lock (_gate)
            return _data.Revoked.Any(r => string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal) && r.RevokedAtMs > 0);
    }

    public void RecordRevocation(string deviceId, long? timestampMs = null)
    {
        if (!MeshTrust.IsValidDeviceId(deviceId)) return;
        var ts = timestampMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var changed = false;
        lock (_gate)
        {
            if (string.Equals(deviceId, _data.DeviceId, StringComparison.Ordinal))
                return;
            var existing = _data.Revoked.FirstOrDefault(r => string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal));
            if (existing is null || ts > existing.RevokedAtMs)
            {
                _data.Revoked.RemoveAll(r => string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal));
                _data.Revoked.Add(new MeshRevocationDto(deviceId, ts));
                TrimRevokedLocked();
                changed = true;
            }
            changed |= _data.Directory.RemoveAll(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal)) > 0;
            changed |= _data.Peers.RemoveAll(p => string.Equals(p.DeviceId, deviceId, StringComparison.Ordinal)) > 0;
            if (changed)
                SaveLocked();
        }
        if (changed)
            Changed?.Invoke();
    }

    public void ClearRevocation(string deviceId)
    {
        if (!MeshTrust.IsValidDeviceId(deviceId)) return;
        var changed = false;
        lock (_gate)
        {
            changed = _data.Revoked.RemoveAll(r => string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal)) > 0;
            if (changed) SaveLocked();
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>
    /// Adopts a remote mesh's key (when pairing outbound) or records a remote peer's key as accepted
    /// (when a remote server pairs inbound) so existing devices on both sides stay authorized.
    /// </summary>
    public void MergeMeshKey(string? remoteMeshId, string? remoteMeshKey, bool adoptAsPrimary)
    {
        var normId = MeshTrust.NormalizeHex32(remoteMeshId);
        var normKey = MeshTrust.NormalizeHex64(remoteMeshKey);
        if (normKey.Length == 0)
            return;

        var changed = false;
        lock (_gate)
        {
            var currentPrimary = MeshTrust.NormalizeHex64(UnprotectSecret(_data.ProtectedMeshKey));
            var accepted = _data.ProtectedAcceptedKeys
                .Select(UnprotectSecret)
                .Select(MeshTrust.NormalizeHex64)
                .Where(k => k.Length == 64)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (adoptAsPrimary)
            {
                if (normId.Length == 32 && !string.Equals(_data.MeshId, normId, StringComparison.Ordinal))
                {
                    _data.MeshId = normId;
                    changed = true;
                }
                if (currentPrimary != normKey)
                {
                    if (currentPrimary.Length == 64 && !accepted.Contains(currentPrimary, StringComparer.Ordinal))
                        accepted.Insert(0, currentPrimary);
                    accepted.RemoveAll(k => k == normKey);
                    _data.ProtectedMeshKey = ProtectSecret(normKey);
                    _data.ProtectedAcceptedKeys = accepted
                        .Take(MeshTrust.MaxAcceptedKeys)
                        .Select(ProtectSecret)
                        .ToList();
                    changed = true;
                }
            }
            else if (normKey != currentPrimary && !accepted.Contains(normKey, StringComparer.Ordinal))
            {
                accepted.Insert(0, normKey);
                _data.ProtectedAcceptedKeys = accepted
                    .Take(MeshTrust.MaxAcceptedKeys)
                    .Select(ProtectSecret)
                    .ToList();
                changed = true;
            }

            if (changed)
                SaveLocked();
        }

        if (changed)
            Changed?.Invoke();
    }

    public IReadOnlyList<MeshPeerDto> GetDirectorySnapshot(MeshPeerDto selfEntry)
    {
        lock (_gate)
        {
            var list = new List<MeshPeerDto>(_data.Directory.Count + 1) { selfEntry };
            foreach (var item in _data.Directory)
            {
                if (!string.Equals(item.DeviceId, _data.DeviceId, StringComparison.Ordinal))
                    list.Add(item);
            }
            return list;
        }
    }

    public IReadOnlyList<MeshRevocationDto> GetRevokedSnapshot()
    {
        lock (_gate)
            return _data.Revoked.ToList();
    }

    public void UpsertDirectoryEntry(MeshPeerDto entry)
    {
        if (!MeshTrust.IsValidDeviceId(entry.DeviceId))
            return;
        var sanitized = ToDto(MeshTrust.SanitizeTypedEntry(ToNodeEntry(entry)));
        lock (_gate)
        {
            if (string.Equals(sanitized.DeviceId, _data.DeviceId, StringComparison.Ordinal))
                return;
            _data.Directory.RemoveAll(d => string.Equals(d.DeviceId, sanitized.DeviceId, StringComparison.Ordinal));
            _data.Directory.Add(sanitized);
            if (_data.Directory.Count > MeshTrust.MaxDirectoryEntries)
            {
                _data.Directory.Sort((a, b) => b.UpdatedAtMs.CompareTo(a.UpdatedAtMs));
                _data.Directory.RemoveRange(MeshTrust.MaxDirectoryEntries, _data.Directory.Count - MeshTrust.MaxDirectoryEntries);
            }
            SaveLocked();
        }
    }

    public void UpsertDirectPeer(
        MeshPeerDto peer,
        string? token = null,
        string? lastHost = null,
        bool defaultSyncEnabled = true)
    {
        if (!MeshTrust.IsValidDeviceId(peer.DeviceId))
            return;
        var sanitized = MeshTrust.SanitizeTypedEntry(ToNodeEntry(peer));
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            if (string.Equals(sanitized.DeviceId, _data.DeviceId, StringComparison.Ordinal))
                return;
            _data.Revoked.RemoveAll(r => string.Equals(r.DeviceId, sanitized.DeviceId, StringComparison.Ordinal));
            var existing = _data.Peers.FirstOrDefault(p => string.Equals(p.DeviceId, sanitized.DeviceId, StringComparison.Ordinal));
            if (existing is null)
            {
                existing = new MeshPeerRecord
                {
                    DeviceId = sanitized.DeviceId,
                    Name = sanitized.Name,
                    Platform = sanitized.Platform,
                    Role = sanitized.Role,
                    Fingerprint = sanitized.Pin.ToUpperInvariant(),
                    LanHosts = sanitized.LanHosts.ToList(),
                    PublicHost = sanitized.PublicHost,
                    LastHost = lastHost?.Trim() ?? "",
                    Source = "direct",
                    IntroducedBy = "",
                    SyncEnabled = defaultSyncEnabled,
                    ProtectedToken = string.IsNullOrEmpty(token) ? "" : ProtectSecret(token),
                    UpdatedAtMs = Math.Max(sanitized.UpdatedAt, nowMs),
                };
                _data.Peers.Add(existing);
            }
            else
            {
                existing.Name = sanitized.Name;
                existing.Platform = sanitized.Platform;
                existing.Role = sanitized.Role;
                if (sanitized.Pin.Length == 64)
                    existing.Fingerprint = sanitized.Pin.ToUpperInvariant();
                if (sanitized.LanHosts.Count > 0)
                    existing.LanHosts = sanitized.LanHosts.ToList();
                if (sanitized.PublicHost.Length > 0)
                    existing.PublicHost = sanitized.PublicHost;
                if (!string.IsNullOrWhiteSpace(lastHost))
                    existing.LastHost = lastHost.Trim();
                existing.Source = "direct";
                if (defaultSyncEnabled)
                    existing.SyncEnabled = true;
                if (!string.IsNullOrEmpty(token))
                    existing.ProtectedToken = ProtectSecret(token);
                existing.UpdatedAtMs = Math.Max(existing.UpdatedAtMs, Math.Max(sanitized.UpdatedAt, nowMs));
                existing.LastError = null;
            }

            var dto = ToDto(sanitized with { UpdatedAt = existing.UpdatedAtMs });
            _data.Directory.RemoveAll(d => string.Equals(d.DeviceId, dto.DeviceId, StringComparison.Ordinal));
            _data.Directory.Add(dto);
            SaveLocked();
        }

        Changed?.Invoke();
    }

    public (IReadOnlyList<MeshPeerDto> DiscoveredConnectable, IReadOnlyList<string> NewlyRevoked) MergeGossip(
        IEnumerable<MeshPeerDto>? remoteDirectory,
        IEnumerable<MeshRevocationDto>? remoteRevoked,
        string introducerName)
    {
        MeshTypedMergeResult merged;
        lock (_gate)
        {
            var localDir = _data.Directory
                .Where(d => MeshTrust.IsValidDeviceId(d.DeviceId))
                .GroupBy(d => d.DeviceId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => ToNodeEntry(g.First()), StringComparer.Ordinal);
            var localRevoked = _data.Revoked
                .Where(r => MeshTrust.IsValidDeviceId(r.DeviceId) && r.RevokedAtMs > 0)
                .GroupBy(r => r.DeviceId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Max(x => x.RevokedAtMs), StringComparer.Ordinal);
            var incomingDir = remoteDirectory?.Select(ToNodeEntry);
            var incomingRevoked = remoteRevoked?
                .Where(r => MeshTrust.IsValidDeviceId(r.DeviceId) && r.RevokedAtMs > 0)
                .GroupBy(r => r.DeviceId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Max(x => x.RevokedAtMs), StringComparer.Ordinal);

            merged = MeshTrust.MergeTypedDirectory(
                localDir,
                localRevoked,
                incomingDir,
                incomingRevoked,
                _data.DeviceId,
                introducerName);

            var prevJson = JsonSerializer.Serialize(_data, CoreJsonContext.Default.MeshStoreData);

            _data.Directory = merged.Directory.Values
                .Where(e => !string.Equals(e.DeviceId, _data.DeviceId, StringComparison.Ordinal))
                .Select(ToDto)
                .ToList();
            _data.Revoked = merged.Revoked
                .Select(kv => new MeshRevocationDto(kv.Key, kv.Value))
                .ToList();

            foreach (var revokedId in merged.NewlyRevokedDeviceIds)
                _data.Peers.RemoveAll(p => string.Equals(p.DeviceId, revokedId, StringComparison.Ordinal));

            // Materialize newly discovered connectable server peers as mesh-authorized peers with SyncEnabled=false.
            foreach (var node in merged.DiscoveredConnectablePeers)
            {
                if (string.Equals(node.DeviceId, _data.DeviceId, StringComparison.Ordinal))
                    continue;
                if (node.Role != "server")
                    continue;

                var existing = _data.Peers.FirstOrDefault(p => string.Equals(p.DeviceId, node.DeviceId, StringComparison.Ordinal));
                if (existing is null)
                {
                    _data.Peers.Add(new MeshPeerRecord
                    {
                        DeviceId = node.DeviceId,
                        Name = node.Name,
                        Platform = node.Platform,
                        Role = node.Role,
                        Fingerprint = node.Pin.ToUpperInvariant(),
                        LanHosts = node.LanHosts.ToList(),
                        PublicHost = node.PublicHost,
                        Source = "mesh",
                        IntroducedBy = node.IntroducedBy,
                        SyncEnabled = false,
                        UpdatedAtMs = node.UpdatedAt,
                    });
                }
                else
                {
                    existing.Name = node.Name;
                    existing.Platform = node.Platform;
                    if (node.Pin.Length == 64 && node.UpdatedAt >= existing.UpdatedAtMs)
                        existing.Fingerprint = node.Pin.ToUpperInvariant();
                    if (node.LanHosts.Count > 0)
                        existing.LanHosts = node.LanHosts.ToList();
                    if (node.PublicHost.Length > 0)
                        existing.PublicHost = node.PublicHost;
                    if (string.IsNullOrEmpty(existing.IntroducedBy) && node.IntroducedBy.Length > 0)
                        existing.IntroducedBy = node.IntroducedBy;
                    existing.UpdatedAtMs = Math.Max(existing.UpdatedAtMs, node.UpdatedAt);
                }
            }

            var nextJson = JsonSerializer.Serialize(_data, CoreJsonContext.Default.MeshStoreData);
            if (!string.Equals(prevJson, nextJson, StringComparison.Ordinal))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                SharedDataFile.WriteAllTextAtomic(_path, nextJson);
            }
        }

        if (merged.DiscoveredConnectablePeers.Count > 0 || merged.NewlyRevokedDeviceIds.Count > 0)
            Changed?.Invoke();

        return (
            merged.DiscoveredConnectablePeers.Select(ToDto).ToList(),
            merged.NewlyRevokedDeviceIds);
    }

    public bool SetPeerSyncEnabled(string deviceId, bool enabled)
    {
        lock (_gate)
        {
            var peer = _data.Peers.FirstOrDefault(p => string.Equals(p.DeviceId, deviceId, StringComparison.Ordinal));
            if (peer is null)
                return false;
            if (peer.SyncEnabled == enabled)
                return true;
            peer.SyncEnabled = enabled;
            SaveLocked();
        }

        Changed?.Invoke();
        return true;
    }

    public void UpdatePeerToken(string deviceId, string token, string? lastHost = null)
    {
        lock (_gate)
        {
            var peer = _data.Peers.FirstOrDefault(p => string.Equals(p.DeviceId, deviceId, StringComparison.Ordinal));
            if (peer is null) return;
            peer.ProtectedToken = string.IsNullOrEmpty(token) ? "" : ProtectSecret(token);
            if (!string.IsNullOrWhiteSpace(lastHost))
                peer.LastHost = lastHost.Trim();
            peer.LastError = null;
            SaveLocked();
        }

        Changed?.Invoke();
    }

    public void UpdatePeerSyncResult(string deviceId, DateTimeOffset? syncedAt, string summary, string? error)
    {
        lock (_gate)
        {
            var peer = _data.Peers.FirstOrDefault(p => string.Equals(p.DeviceId, deviceId, StringComparison.Ordinal));
            if (peer is null) return;
            if (syncedAt is not null)
                peer.LastSyncedAt = syncedAt;
            peer.LastSyncSummary = summary;
            peer.LastError = error;
            SaveLocked();
        }

        Changed?.Invoke();
    }

    private bool EnsureInitializedLocked()
    {
        var changed = false;
        if (!MeshTrust.IsValidDeviceId(_data.DeviceId))
        {
            _data.DeviceId = MeshTrust.GenerateIdHex();
            changed = true;
        }
        if (!MeshTrust.IsValidHex32(_data.MeshId))
        {
            _data.MeshId = MeshTrust.GenerateIdHex();
            changed = true;
        }
        var currentKey = UnprotectSecret(_data.ProtectedMeshKey);
        if (!MeshTrust.IsValidHex64(currentKey))
        {
            _data.ProtectedMeshKey = ProtectSecret(MeshTrust.GenerateKeyHex());
            changed = true;
        }
        else if (!_data.ProtectedMeshKey.StartsWith(DpapiPrefix, StringComparison.Ordinal) && OperatingSystem.IsWindows())
        {
            _data.ProtectedMeshKey = ProtectSecret(currentKey);
            changed = true;
        }
        _data.ProtectedAcceptedKeys ??= [];
        _data.Peers ??= [];
        _data.Directory ??= [];
        _data.Revoked ??= [];
        return changed;
    }

    private void TrimRevokedLocked()
    {
        if (_data.Revoked.Count <= MeshTrust.MaxRevokedEntries) return;
        _data.Revoked = _data.Revoked
            .OrderByDescending(r => r.RevokedAtMs)
            .Take(MeshTrust.MaxRevokedEntries)
            .ToList();
    }

    private static MeshPeerRecord CopyPeer(MeshPeerRecord p) => new()
    {
        DeviceId = p.DeviceId,
        Name = p.Name,
        Platform = p.Platform,
        Role = p.Role,
        Fingerprint = p.Fingerprint,
        LanHosts = [.. p.LanHosts],
        PublicHost = p.PublicHost,
        LastHost = p.LastHost,
        Source = p.Source,
        IntroducedBy = p.IntroducedBy,
        SyncEnabled = p.SyncEnabled,
        ProtectedToken = p.ProtectedToken,
        UpdatedAtMs = p.UpdatedAtMs,
        LastSyncedAt = p.LastSyncedAt,
        LastSyncSummary = p.LastSyncSummary,
        LastError = p.LastError,
    };

    private static MeshNodeEntry ToNodeEntry(MeshPeerDto dto) => new(
        DeviceId: dto.DeviceId ?? "",
        Name: dto.Name ?? "",
        Platform: dto.Platform ?? "windows",
        Role: dto.Role ?? "server",
        Pin: dto.Fingerprint ?? "",
        LanHosts: dto.LanHosts ?? [],
        PublicHost: dto.PublicHost ?? "",
        UpdatedAt: dto.UpdatedAtMs,
        IntroducedBy: dto.IntroducedBy ?? "");

    private static MeshPeerDto ToDto(MeshNodeEntry entry) => new(
        DeviceId: entry.DeviceId,
        Name: entry.Name,
        Platform: entry.Platform,
        Role: entry.Role,
        Fingerprint: entry.Pin.ToUpperInvariant(),
        LanHosts: entry.LanHosts,
        PublicHost: string.IsNullOrEmpty(entry.PublicHost) ? null : entry.PublicHost,
        UpdatedAtMs: entry.UpdatedAt,
        IntroducedBy: string.IsNullOrEmpty(entry.IntroducedBy) ? null : entry.IntroducedBy);

    private static string ProtectSecret(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        if (OperatingSystem.IsWindows())
            return DpapiPrefix + Convert.ToBase64String(ProtectWindows(Encoding.UTF8.GetBytes(plain)));
        return plain;
    }

    private static string UnprotectSecret(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows()) return "";
            try
            {
                var raw = Convert.FromBase64String(stored[DpapiPrefix.Length..]);
                return Encoding.UTF8.GetString(UnprotectWindows(raw));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                return "";
            }
        }
        return stored;
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectWindows(byte[] plain) => DpapiTransform(plain, Entropy, protect: true);

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectWindows(byte[] cipher) => DpapiTransform(cipher, Entropy, protect: false);

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public nint Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        ref DataBlob optionalEntropy,
        nint reserved,
        nint promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        nint descriptionOut,
        ref DataBlob optionalEntropy,
        nint reserved,
        nint promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);

    [SupportedOSPlatform("windows")]
    private static byte[] DpapiTransform(byte[] input, byte[] entropy, bool protect)
    {
        var inPtr = Marshal.AllocHGlobal(input.Length);
        var entPtr = Marshal.AllocHGlobal(entropy.Length);
        var outBlob = default(DataBlob);
        try
        {
            Marshal.Copy(input, 0, inPtr, input.Length);
            Marshal.Copy(entropy, 0, entPtr, entropy.Length);
            var inBlob = new DataBlob { Size = input.Length, Data = inPtr };
            var entBlob = new DataBlob { Size = entropy.Length, Data = entPtr };
            const int cryptProtectUiForbidden = 0x1;
            var ok = protect
                ? CryptProtectData(ref inBlob, null, ref entBlob, 0, 0, cryptProtectUiForbidden, out outBlob)
                : CryptUnprotectData(ref inBlob, 0, ref entBlob, 0, 0, cryptProtectUiForbidden, out outBlob);
            if (!ok || outBlob.Data == 0)
                throw new CryptographicException($"Windows DPAPI {(protect ? "protect" : "unprotect")} failed (0x{Marshal.GetLastWin32Error():X8}).");
            var output = new byte[outBlob.Size];
            Marshal.Copy(outBlob.Data, output, 0, outBlob.Size);
            return output;
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
            Marshal.FreeHGlobal(entPtr);
            if (outBlob.Data != 0)
                LocalFree(outBlob.Data);
        }
    }

    private void SaveLocked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        SharedDataFile.WriteAllTextAtomic(
            _path,
            JsonSerializer.Serialize(_data, CoreJsonContext.Default.MeshStoreData));
    }

    private static MeshStoreData Load(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllText(path), CoreJsonContext.Default.MeshStoreData) ?? new MeshStoreData()
                : new MeshStoreData();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new MeshStoreData();
        }
    }
}
