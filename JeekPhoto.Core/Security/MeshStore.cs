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
    public List<string> AcceptedMeshIds { get; set; } = [];
    public string ProtectedMeshKey { get; set; } = "";
    public List<string> ProtectedAcceptedKeys { get; set; } = [];
    public List<MeshPeerRecord> Peers { get; set; } = [];
    public List<MeshPeerDto> Directory { get; set; } = [];
    public List<MeshRevocationDto> Revoked { get; set; } = [];
}

/// <summary>
/// Persisted decentralized mesh identity, DPAPI-protected shared mesh keys, peer directory,
/// and revocation tombstones (Data/Mesh.json).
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

    public bool IsAcceptedMeshId(string? meshId)
    {
        var norm = MeshTrust.NormalizeHex32(meshId?.Trim());
        if (norm.Length == 0)
            return false;
        lock (_gate)
        {
            if (string.Equals(_data.MeshId, norm, StringComparison.OrdinalIgnoreCase))
                return true;
            return _data.AcceptedMeshIds.Any(id => string.Equals(id, norm, StringComparison.OrdinalIgnoreCase));
        }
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
        {
            var revokedAt = _data.Revoked
                .Where(r => string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal) && r.RevokedAtMs > 0)
                .Select(r => r.RevokedAtMs)
                .DefaultIfEmpty(0L)
                .Max();
            if (revokedAt <= 0)
                return false;
            var dirEntry = _data.Directory.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            return dirEntry is null || dirEntry.UpdatedAtMs <= revokedAt;
        }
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

    public long ClearRevocation(string deviceId)
    {
        if (!MeshTrust.IsValidDeviceId(deviceId)) return 0L;
        var changed = false;
        var priorRevokedAt = 0L;
        lock (_gate)
        {
            priorRevokedAt = _data.Revoked
                .Where(r => string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal) && r.RevokedAtMs > 0)
                .Select(r => r.RevokedAtMs)
                .DefaultIfEmpty(0L)
                .Max();
            changed = _data.Revoked.RemoveAll(r => string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal)) > 0;
            if (changed) SaveLocked();
        }
        if (changed) Changed?.Invoke();
        return priorRevokedAt;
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

            var acceptedMeshIds = (_data.AcceptedMeshIds ?? [])
                .Select(MeshTrust.NormalizeHex32)
                .Where(id => id.Length == 32)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (adoptAsPrimary)
            {
                if (normId.Length == 32 && !string.Equals(_data.MeshId, normId, StringComparison.Ordinal))
                {
                    var oldMeshId = MeshTrust.NormalizeHex32(_data.MeshId);
                    if (oldMeshId.Length == 32 && !acceptedMeshIds.Contains(oldMeshId, StringComparer.Ordinal))
                        acceptedMeshIds.Insert(0, oldMeshId);
                    acceptedMeshIds.RemoveAll(id => id == normId);
                    _data.MeshId = normId;
                    _data.AcceptedMeshIds = acceptedMeshIds.Take(MeshTrust.MaxAcceptedKeys).ToList();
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
            else
            {
                if (normId.Length == 32
                    && !string.Equals(_data.MeshId, normId, StringComparison.Ordinal)
                    && !acceptedMeshIds.Contains(normId, StringComparer.Ordinal))
                {
                    acceptedMeshIds.Insert(0, normId);
                    _data.AcceptedMeshIds = acceptedMeshIds.Take(MeshTrust.MaxAcceptedKeys).ToList();
                    changed = true;
                }
                if (normKey != currentPrimary && !accepted.Contains(normKey, StringComparer.Ordinal))
                {
                    accepted.Insert(0, normKey);
                    _data.ProtectedAcceptedKeys = accepted
                        .Take(MeshTrust.MaxAcceptedKeys)
                        .Select(ProtectSecret)
                        .ToList();
                    changed = true;
                }
            }

            if (changed)
                SaveLocked();
        }

        if (changed)
            Changed?.Invoke();
    }

    public IReadOnlyList<MeshPeerDto> GetDirectorySnapshot(MeshPeerDto selfEntry, bool serversOnly = false)
    {
        lock (_gate)
        {
            var revokedIds = _data.Revoked
                .Where(r => r.RevokedAtMs > 0)
                .ToDictionary(r => r.DeviceId, r => r.RevokedAtMs, StringComparer.Ordinal);
            var list = new List<MeshPeerDto>(_data.Directory.Count + 1) { selfEntry };
            foreach (var item in _data.Directory)
            {
                if (string.Equals(item.DeviceId, _data.DeviceId, StringComparison.Ordinal))
                    continue;
                if (revokedIds.TryGetValue(item.DeviceId, out var revokedAt) && item.UpdatedAtMs <= revokedAt)
                    continue;
                if (serversOnly)
                {
                    if (!string.Equals(item.Role, "server", StringComparison.Ordinal) || !IsValidServerDto(item))
                        continue;
                }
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

    public bool UpsertDirectoryEntry(MeshPeerDto entry)
    {
        if (!IsValidIncomingEntry(entry))
            return false;
        var sanitized = ToDto(MeshTrust.SanitizeTypedEntry(ToNodeEntry(entry)));
        var changed = false;
        lock (_gate)
        {
            if (string.Equals(sanitized.DeviceId, _data.DeviceId, StringComparison.Ordinal))
                return false;
            var revokedAt = _data.Revoked.FirstOrDefault(r => string.Equals(r.DeviceId, sanitized.DeviceId, StringComparison.Ordinal))?.RevokedAtMs ?? 0L;
            if (revokedAt > 0 && sanitized.UpdatedAtMs <= revokedAt)
                return false;
            var existing = _data.Directory.FirstOrDefault(d => string.Equals(d.DeviceId, sanitized.DeviceId, StringComparison.Ordinal));
            if (existing is not null && !IsFingerprintCompatible(existing.Fingerprint, sanitized.Fingerprint))
                return false;
            if (existing is not null
                && existing.UpdatedAtMs >= sanitized.UpdatedAtMs
                && string.Equals(existing.Name, sanitized.Name, StringComparison.Ordinal)
                && string.Equals(existing.Role, sanitized.Role, StringComparison.Ordinal)
                && string.Equals(existing.Fingerprint, sanitized.Fingerprint, StringComparison.OrdinalIgnoreCase)
                && existing.LanHosts.SequenceEqual(sanitized.LanHosts, StringComparer.OrdinalIgnoreCase)
                && string.Equals(existing.PublicHost ?? "", sanitized.PublicHost ?? "", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            _data.Directory.RemoveAll(d => string.Equals(d.DeviceId, sanitized.DeviceId, StringComparison.Ordinal));
            _data.Directory.Add(sanitized);
            if (_data.Directory.Count > MeshTrust.MaxDirectoryEntries)
            {
                _data.Directory.Sort((a, b) => b.UpdatedAtMs.CompareTo(a.UpdatedAtMs));
                _data.Directory.RemoveRange(MeshTrust.MaxDirectoryEntries, _data.Directory.Count - MeshTrust.MaxDirectoryEntries);
            }
            SaveLocked();
            changed = true;
        }
        if (changed)
            Changed?.Invoke();
        return changed;
    }

    /// <summary>
    /// Ensures local non-revoked phone/viewer devices from <see cref="DeviceStore"/> are reflected
    /// in the mesh directory so desktop peers inherit existing paired phones and renames.
    /// </summary>
    public bool SyncLocalClientDevices(IEnumerable<PairedDevice> devices, string selfServerName)
    {
        var changed = false;
        lock (_gate)
        {
            var revoked = _data.Revoked
                .Where(r => r.RevokedAtMs > 0)
                .ToDictionary(r => r.DeviceId, r => r.RevokedAtMs, StringComparer.Ordinal);
            foreach (var d in devices)
            {
                if (d.IsEphemeral
                    || !MeshTrust.IsValidDeviceId(d.Id)
                    || string.Equals(d.Id, _data.DeviceId, StringComparison.Ordinal)
                    || string.Equals(d.Id, "ephemeral", StringComparison.Ordinal)
                    || d.Role is not ("phone" or "viewer"))
                {
                    continue;
                }

                var updatedAtMs = d.UpdatedAtMs > 0
                    ? d.UpdatedAtMs
                    : Math.Max(1L, d.CreatedAt.ToUnixTimeMilliseconds());
                if (revoked.TryGetValue(d.Id, out var revokedAt) && updatedAtMs <= revokedAt)
                    continue;

                var existing = _data.Directory.FirstOrDefault(x => string.Equals(x.DeviceId, d.Id, StringComparison.Ordinal));
                if (existing is not null
                    && existing.UpdatedAtMs >= updatedAtMs
                    && string.Equals(existing.Name, d.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                var introducer = !string.IsNullOrWhiteSpace(d.IntroducedBy)
                    ? d.IntroducedBy
                    : (d.Source == "direct" ? selfServerName : existing?.IntroducedBy ?? "");
                var dto = new MeshPeerDto(
                    DeviceId: d.Id,
                    Name: d.Name,
                    Platform: d.Role == "phone" ? "android" : "windows",
                    Role: d.Role,
                    Fingerprint: "",
                    LanHosts: [],
                    PublicHost: null,
                    UpdatedAtMs: existing is not null ? Math.Max(existing.UpdatedAtMs, updatedAtMs) : updatedAtMs,
                    IntroducedBy: string.IsNullOrWhiteSpace(introducer) ? null : introducer);
                var sanitized = ToDto(MeshTrust.SanitizeTypedEntry(ToNodeEntry(dto)));
                _data.Directory.RemoveAll(x => string.Equals(x.DeviceId, sanitized.DeviceId, StringComparison.Ordinal));
                _data.Directory.Add(sanitized);
                changed = true;
            }

            if (changed)
            {
                if (_data.Directory.Count > MeshTrust.MaxDirectoryEntries)
                {
                    _data.Directory.Sort((a, b) => b.UpdatedAtMs.CompareTo(a.UpdatedAtMs));
                    _data.Directory.RemoveRange(MeshTrust.MaxDirectoryEntries, _data.Directory.Count - MeshTrust.MaxDirectoryEntries);
                }
                SaveLocked();
            }
        }

        if (changed)
            Changed?.Invoke();
        return changed;
    }

    public void UpsertDirectPeer(
        MeshPeerDto peer,
        string? token = null,
        string? lastHost = null)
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

    public (IReadOnlyList<MeshPeerDto> DiscoveredConnectable, IReadOnlyList<MeshPeerDto> TrustedClientDevices, IReadOnlyList<string> NewlyRevoked, bool StoreChanged) MergeGossip(
        IEnumerable<MeshPeerDto>? remoteDirectory,
        IEnumerable<MeshRevocationDto>? remoteRevoked,
        string introducerName)
    {
        MeshTypedMergeResult merged;
        List<MeshPeerDto> trustedClients;
        var storeChanged = false;
        lock (_gate)
        {
            var localDir = _data.Directory
                .Where(d => MeshTrust.IsValidDeviceId(d.DeviceId))
                .GroupBy(d => d.DeviceId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => ToNodeEntry(g.First()), StringComparer.Ordinal);
            var pinnedByDeviceId = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in _data.Peers)
            {
                if (MeshTrust.IsValidDeviceId(p.DeviceId) && MeshTrust.IsValidHex64(p.Fingerprint))
                    pinnedByDeviceId[p.DeviceId] = p.Fingerprint;
            }
            foreach (var d in _data.Directory)
            {
                if (MeshTrust.IsValidDeviceId(d.DeviceId) && MeshTrust.IsValidHex64(d.Fingerprint) && !pinnedByDeviceId.ContainsKey(d.DeviceId))
                    pinnedByDeviceId[d.DeviceId] = d.Fingerprint;
            }

            var localRevoked = _data.Revoked
                .Where(r => MeshTrust.IsValidDeviceId(r.DeviceId) && r.RevokedAtMs > 0)
                .GroupBy(r => r.DeviceId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Max(x => x.RevokedAtMs), StringComparer.Ordinal);

            var incomingDir = remoteDirectory?
                .Where(d => IsValidIncomingEntry(d)
                    && (!pinnedByDeviceId.TryGetValue(d.DeviceId.Trim(), out var existingPin)
                        || IsFingerprintCompatible(existingPin, d.Fingerprint)))
                .Select(ToNodeEntry);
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

            var prevDirectory = _data.Directory.ToList();
            var prevRevoked = _data.Revoked.ToList();
            var prevPeers = _data.Peers.Select(ClonePeerMetadata).ToList();

            var nextDirectory = merged.Directory.Values
                .Where(e => !string.Equals(e.DeviceId, _data.DeviceId, StringComparison.Ordinal))
                .Select(ToDto)
                .ToList();
            var nextRevoked = merged.Revoked
                .Select(kv => new MeshRevocationDto(kv.Key, kv.Value))
                .ToList();

            // A device re-paired after an older revocation tombstone stays in merged.Directory (UpdatedAt > revokedAt);
            // do not treat the older tombstone from a peer as a live revocation.
            var effectiveNewlyRevoked = merged.NewlyRevokedDeviceIds
                .Where(id => !merged.Directory.ContainsKey(id))
                .ToList();

            var nextPeers = _data.Peers.Select(ClonePeerRecord).ToList();
            foreach (var revokedId in effectiveNewlyRevoked)
                nextPeers.RemoveAll(p => string.Equals(p.DeviceId, revokedId, StringComparison.Ordinal));
            nextPeers.RemoveAll(p => merged.Revoked.TryGetValue(p.DeviceId, out var rTs) && p.UpdatedAtMs <= rTs);

            // Materialize newly discovered connectable server peers as mesh-authorized peers.
            foreach (var node in merged.DiscoveredConnectablePeers)
            {
                if (string.Equals(node.DeviceId, _data.DeviceId, StringComparison.Ordinal))
                    continue;
                if (node.Role != "server")
                    continue;

                var existing = nextPeers.FirstOrDefault(p => string.Equals(p.DeviceId, node.DeviceId, StringComparison.Ordinal));
                if (existing is null)
                {
                    nextPeers.Add(new MeshPeerRecord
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
                        UpdatedAtMs = node.UpdatedAt,
                    });
                }
                else
                {
                    existing.Name = node.Name;
                    existing.Platform = node.Platform;
                    if (!MeshTrust.IsValidHex64(existing.Fingerprint) && node.Pin.Length == 64)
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

            trustedClients = merged.Directory.Values
                .Where(e => !string.Equals(e.DeviceId, _data.DeviceId, StringComparison.Ordinal)
                    && e.Role is "phone" or "viewer")
                .Select(ToDto)
                .ToList();

            // Ignore pure UpdatedAtMs bumps on already-identical live entries so peers do not
            // churn Mesh.json on disk or ping-pong gossip endlessly.
            var substantiveChange =
                !AreRevokedEquivalent(prevRevoked, nextRevoked)
                || !AreDirectoriesSemanticallyEquivalent(prevDirectory, nextDirectory)
                || !ArePeersSemanticallyEquivalent(prevPeers, nextPeers);

            if (substantiveChange)
            {
                _data.Directory = nextDirectory;
                _data.Revoked = nextRevoked;
                _data.Peers = nextPeers;
                var nextJson = JsonSerializer.Serialize(_data, CoreJsonContext.Default.MeshStoreData);
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                SharedDataFile.WriteAllTextAtomic(_path, nextJson);
                storeChanged = true;
            }
        }

        if (storeChanged)
            Changed?.Invoke();

        return (
            merged.DiscoveredConnectablePeers.Select(ToDto).ToList(),
            trustedClients,
            merged.NewlyRevokedDeviceIds.Where(id => !merged.Directory.ContainsKey(id)).ToList(),
            storeChanged);
    }

    private static bool IsValidServerDto(MeshPeerDto dto)
        => MeshTrust.IsValidDeviceId(dto.DeviceId)
            && MeshTrust.IsValidHex64(dto.Fingerprint)
            && ((dto.LanHosts is not null && dto.LanHosts.Any(MeshTrust.IsValidHostPort))
                || MeshTrust.IsValidHostPort(dto.PublicHost));

    private static bool IsValidIncomingEntry(MeshPeerDto? dto)
    {
        if (dto is null || !MeshTrust.IsValidDeviceId(dto.DeviceId))
            return false;
        var role = dto.Role?.Trim() ?? "";
        if (string.Equals(role, "server", StringComparison.Ordinal))
            return IsValidServerDto(dto);
        if (!string.IsNullOrWhiteSpace(dto.Fingerprint) && !MeshTrust.IsValidHex64(dto.Fingerprint))
            return false;
        return role is "phone" or "viewer";
    }

    private static bool IsFingerprintCompatible(string? existingPin, string? incomingPin)
    {
        if (!MeshTrust.IsValidHex64(existingPin))
            return true;
        return MeshTrust.IsValidHex64(incomingPin)
            && string.Equals(existingPin, incomingPin, StringComparison.OrdinalIgnoreCase);
    }

    private static MeshPeerRecord ClonePeerRecord(MeshPeerRecord peer) => new()
    {
        DeviceId = peer.DeviceId,
        Name = peer.Name,
        Platform = peer.Platform,
        Role = peer.Role,
        Fingerprint = peer.Fingerprint,
        LanHosts = peer.LanHosts.ToList(),
        PublicHost = peer.PublicHost,
        LastHost = peer.LastHost,
        Source = peer.Source,
        IntroducedBy = peer.IntroducedBy,
        ProtectedToken = peer.ProtectedToken,
        UpdatedAtMs = peer.UpdatedAtMs,
        LastSyncedAt = peer.LastSyncedAt,
        LastSyncSummary = peer.LastSyncSummary,
        LastError = peer.LastError,
    };

    private static MeshPeerRecord ClonePeerMetadata(MeshPeerRecord peer) => ClonePeerRecord(peer);

    private static bool AreRevokedEquivalent(IReadOnlyList<MeshRevocationDto> left, IReadOnlyList<MeshRevocationDto> right)
    {
        if (left.Count != right.Count)
            return false;
        var map = left.ToDictionary(r => r.DeviceId, r => r.RevokedAtMs, StringComparer.Ordinal);
        foreach (var item in right)
        {
            if (!map.TryGetValue(item.DeviceId, out var ts) || ts != item.RevokedAtMs)
                return false;
        }
        return true;
    }

    private static bool AreDirectoriesSemanticallyEquivalent(IReadOnlyList<MeshPeerDto> left, IReadOnlyList<MeshPeerDto> right)
    {
        if (left.Count != right.Count)
            return false;
        var map = left.ToDictionary(d => d.DeviceId, StringComparer.Ordinal);
        foreach (var item in right)
        {
            if (!map.TryGetValue(item.DeviceId, out var existing))
                return false;
            if (!string.Equals(existing.Name, item.Name, StringComparison.Ordinal)
                || !string.Equals(existing.Platform, item.Platform, StringComparison.Ordinal)
                || !string.Equals(existing.Role, item.Role, StringComparison.Ordinal)
                || !string.Equals(existing.Fingerprint, item.Fingerprint, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(existing.PublicHost ?? "", item.PublicHost ?? "", StringComparison.OrdinalIgnoreCase)
                || !(existing.LanHosts ?? []).SequenceEqual(item.LanHosts ?? [], StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private static bool ArePeersSemanticallyEquivalent(IReadOnlyList<MeshPeerRecord> left, IReadOnlyList<MeshPeerRecord> right)
    {
        if (left.Count != right.Count)
            return false;
        var map = left.ToDictionary(p => p.DeviceId, StringComparer.Ordinal);
        foreach (var item in right)
        {
            if (!map.TryGetValue(item.DeviceId, out var existing))
                return false;
            if (!string.Equals(existing.Name, item.Name, StringComparison.Ordinal)
                || !string.Equals(existing.Platform, item.Platform, StringComparison.Ordinal)
                || !string.Equals(existing.Role, item.Role, StringComparison.Ordinal)
                || !string.Equals(existing.Fingerprint, item.Fingerprint, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(existing.PublicHost, item.PublicHost, StringComparison.OrdinalIgnoreCase)
                || !existing.LanHosts.SequenceEqual(item.LanHosts, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }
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
        _data.AcceptedMeshIds ??= [];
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
