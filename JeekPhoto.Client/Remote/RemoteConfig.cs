using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JeekPhoto.Core.Api;
using JeekTools;
using JeekTools.Sync;

namespace JeekPhoto.Client.Remote;

/// <summary>A connectable JeekPhoto PC server known in the shared peer-to-peer mesh.</summary>
public sealed class RemoteMeshServer
{
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public List<string> LanHosts { get; set; } = [];
    public string PublicHost { get; set; } = "";
    public string Source { get; set; } = "mesh";
    public string IntroducedBy { get; set; } = "";
    public long UpdatedAtMs { get; set; }
    public string ProtectedToken { get; set; } = "";

    [JsonIgnore]
    public string Token
    {
        get => RemoteConfig.Unprotect(ProtectedToken);
        set => ProtectedToken = RemoteConfig.Protect(value);
    }

    [JsonIgnore]
    public IReadOnlyList<string> AllHosts
    {
        get
        {
            var list = new List<string>(LanHosts);
            if (!string.IsNullOrWhiteSpace(PublicHost))
                list.Add(PublicHost.Trim());
            return list.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}

/// <summary>
/// The paired server: its addresses, the certificate fingerprint to pin and this computer's
/// device token. The token is stored encrypted for the Windows user (DPAPI).
/// </summary>
public sealed class RemoteConfig
{
    public string ServerName { get; set; } = "";

    /// <summary>Addresses from the pairing link, "host:port".</summary>
    public List<string> Hosts { get; set; } = [];

    /// <summary>LAN addresses advertised by the server, preferred before external addresses.</summary>
    public List<string> LanHosts { get; set; } = [];

    /// <summary>Public WAN address advertised by the server.</summary>
    public string PublicHost { get; set; } = "";

    /// <summary>"Domain or IP:port" typed in the settings, tried after the paired ones.</summary>
    public string ManualHost { get; set; } = "";

    /// <summary>The address that answered last time; it gets a head start.</summary>
    public string LastHost { get; set; } = "";

    public string Fingerprint { get; set; } = "";

    public string DeviceId { get; set; } = "";

    /// <summary>Stable mesh device ID of the currently active server.</summary>
    public string ServerDeviceId { get; set; } = "";

    /// <summary>Shared decentralized mesh identifier.</summary>
    public string MeshId { get; set; } = "";

    /// <summary>Shared 256-bit mesh key, DPAPI-protected, base64.</summary>
    public string ProtectedMeshKey { get; set; } = "";

    /// <summary>All known connectable servers in the same mesh.</summary>
    public List<RemoteMeshServer> MeshServers { get; set; } = [];

    /// <summary>Known revoked mesh device tombstones.</summary>
    public List<MeshRevocationDto> MeshRevoked { get; set; } = [];

    [JsonIgnore]
    public string MeshKey
    {
        get => Unprotect(ProtectedMeshKey);
        set => ProtectedMeshKey = Protect(value);
    }

    /// <summary>Disk cache for thumbnails and images, in GB; thumbnails get 40% of it.</summary>
    public double CacheLimitGb { get; set; } = 4;

    /// <summary>UI language preference: "" (auto/system), "en", or "zh".</summary>
    public string Language { get; set; } = "";

    /// <summary>UI theme preference: "" (follow system), "light", or "dark".</summary>
    public string Theme { get; set; } = "";

    /// <summary>When true, automatically download updates in the background and install when idle.</summary>
    public bool AutoDownloadUpdates { get; set; } = true;

    /// <summary>The device token, DPAPI-protected, base64.</summary>
    public string ProtectedToken { get; set; } = "";

    /// <summary>The token in clear; never written to the file.</summary>
    [JsonIgnore]
    public string Token
    {
        get => Unprotect(ProtectedToken);
        set => ProtectedToken = Protect(value);
    }

    private static readonly byte[] Entropy = "JeekPhotoViewer.Token"u8.ToArray();

    internal static string Protect(string plain) =>
        string.IsNullOrEmpty(plain)
            ? ""
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

    internal static string Unprotect(string protectedText)
    {
        try
        {
            return protectedText.Length == 0 ? ""
                : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedText), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return "";
        }
    }

    public bool MergeMeshDirectory(
        string? meshId,
        string? meshKey,
        IReadOnlyList<MeshPeerDto>? directory,
        IReadOnlyList<MeshRevocationDto>? revoked,
        string introducerName)
    {
        var changed = false;
        if (MeshTrust.IsValidHex32(meshId) && !string.Equals(MeshId, meshId, StringComparison.OrdinalIgnoreCase))
        {
            MeshId = meshId!.ToLowerInvariant();
            changed = true;
        }
        if (MeshTrust.IsValidHex64(meshKey) && !string.Equals(MeshKey, meshKey, StringComparison.OrdinalIgnoreCase))
        {
            MeshKey = meshKey!.ToLowerInvariant();
            changed = true;
        }

        var localDir = MeshServers
            .Where(s => MeshTrust.IsValidDeviceId(s.DeviceId))
            .GroupBy(s => s.DeviceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g =>
            {
                var s = g.First();
                return new MeshNodeEntry(s.DeviceId, s.Name, "windows", "server", s.Fingerprint, s.LanHosts, s.PublicHost, s.UpdatedAtMs, s.IntroducedBy);
            }, StringComparer.Ordinal);
        var localRevoked = MeshRevoked
            .Where(r => MeshTrust.IsValidDeviceId(r.DeviceId) && r.RevokedAtMs > 0)
            .GroupBy(r => r.DeviceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Max(x => x.RevokedAtMs), StringComparer.Ordinal);
        var pinnedById = MeshServers
            .Where(s => MeshTrust.IsValidDeviceId(s.DeviceId) && MeshTrust.IsValidHex64(s.Fingerprint))
            .GroupBy(s => s.DeviceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Fingerprint, StringComparer.Ordinal);
        var remoteDir = directory?
            .Where(d => string.Equals(d.Role, "server", StringComparison.Ordinal)
                && MeshTrust.IsValidDeviceId(d.DeviceId)
                && MeshTrust.IsValidHex64(d.Fingerprint)
                && ((d.LanHosts is not null && d.LanHosts.Any(MeshTrust.IsValidHostPort)) || MeshTrust.IsValidHostPort(d.PublicHost))
                && (!pinnedById.TryGetValue(d.DeviceId.Trim(), out var existingPin)
                    || string.Equals(existingPin, d.Fingerprint, StringComparison.OrdinalIgnoreCase)))
            .Select(d => new MeshNodeEntry(
                d.DeviceId, d.Name, d.Platform, d.Role, d.Fingerprint, d.LanHosts, d.PublicHost ?? "", d.UpdatedAtMs, d.IntroducedBy ?? ""));
        var remoteRevoked = revoked?
            .Where(r => MeshTrust.IsValidDeviceId(r.DeviceId) && r.RevokedAtMs > 0)
            .GroupBy(r => r.DeviceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Max(x => x.RevokedAtMs), StringComparer.Ordinal);

        var merged = MeshTrust.MergeTypedDirectory(localDir, localRevoked, remoteDir, remoteRevoked, DeviceId, introducerName);
        var byId = MeshServers
            .Where(s => MeshTrust.IsValidDeviceId(s.DeviceId))
            .GroupBy(s => s.DeviceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var nextServers = new List<RemoteMeshServer>();
        foreach (var node in merged.Directory.Values)
        {
            if (node.Role != "server" || !MeshTrust.IsConnectable(node))
                continue;
            var nextFingerprint = node.Pin.ToUpperInvariant();
            var nextLanHosts = node.LanHosts.ToList();
            if (byId.TryGetValue(node.DeviceId, out var existing))
            {
                var nextUpdated = Math.Max(existing.UpdatedAtMs, node.UpdatedAt);
                if (!string.Equals(existing.Name, node.Name, StringComparison.Ordinal)
                    || !string.Equals(existing.Fingerprint, nextFingerprint, StringComparison.Ordinal)
                    || !existing.LanHosts.SequenceEqual(nextLanHosts, StringComparer.OrdinalIgnoreCase)
                    || !string.Equals(existing.PublicHost, node.PublicHost, StringComparison.Ordinal)
                    || !string.Equals(existing.IntroducedBy, node.IntroducedBy, StringComparison.Ordinal)
                    || existing.UpdatedAtMs != nextUpdated)
                {
                    changed = true;
                }

                existing.Name = node.Name;
                if (!MeshTrust.IsValidHex64(existing.Fingerprint))
                    existing.Fingerprint = nextFingerprint;
                existing.LanHosts = nextLanHosts;
                existing.PublicHost = node.PublicHost;
                existing.IntroducedBy = node.IntroducedBy;
                existing.UpdatedAtMs = nextUpdated;
                nextServers.Add(existing);
            }
            else
            {
                nextServers.Add(new RemoteMeshServer
                {
                    DeviceId = node.DeviceId,
                    Name = node.Name,
                    Fingerprint = nextFingerprint,
                    LanHosts = nextLanHosts,
                    PublicHost = node.PublicHost,
                    Source = string.Equals(node.DeviceId, ServerDeviceId, StringComparison.Ordinal) ? "direct" : "mesh",
                    IntroducedBy = node.IntroducedBy,
                    UpdatedAtMs = node.UpdatedAt,
                });
                changed = true;
            }
        }
        if (nextServers.Count != MeshServers.Count || merged.DiscoveredConnectablePeers.Count > 0 || merged.NewlyRevokedDeviceIds.Count > 0)
            changed = true;
        MeshServers = nextServers;
        MeshRevoked = merged.Revoked.Select(kv => new MeshRevocationDto(kv.Key, kv.Value)).ToList();
        return changed;
    }

    /// <summary>Copies the active server's token into its <see cref="MeshServers"/> entry for fast auto-switch reuse.</summary>
    public void SyncActiveServerToken()
    {
        var activeToken = Token;
        if (string.IsNullOrEmpty(activeToken))
            return;
        var entry = MeshServers.FirstOrDefault(s =>
            (!string.IsNullOrEmpty(ServerDeviceId) && string.Equals(s.DeviceId, ServerDeviceId, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(Fingerprint) && string.Equals(s.Fingerprint, Fingerprint, StringComparison.OrdinalIgnoreCase)));
        if (entry is not null && !string.Equals(entry.Token, activeToken, StringComparison.Ordinal))
            entry.Token = activeToken;
    }

    /// <summary>All known addresses (LAN first, then external/manual).</summary>
    [JsonIgnore]
    public IReadOnlyList<string> AllHosts
    {
        get
        {
            var combined = new List<string>();
            combined.AddRange(LanHosts);
            combined.AddRange(Hosts);
            if (!string.IsNullOrWhiteSpace(PublicHost))
                combined.Add(PublicHost.Trim());
            if (!string.IsNullOrWhiteSpace(ManualHost))
                combined.Add(ManualHost.Trim());
            return combined.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public static RemoteConfig? Load(string path)
    {
        if (!JsonSettingsFile.TryLoad(path, ClientJsonContext.Default.RemoteConfig, out RemoteConfig config) || config.Fingerprint.Length == 0 || config.Token.Length == 0)
            return null;
        return config;
    }

    public static string ReadLanguage(string path)
    {
        return JsonSettingsFile.TryLoad(path, ClientJsonContext.Default.RemoteConfig, out RemoteConfig config)
            ? config.Language
            : "";
    }

    public static string ReadTheme(string path)
    {
        return JsonSettingsFile.TryLoad(path, ClientJsonContext.Default.RemoteConfig, out RemoteConfig config)
            ? config.Theme
            : "";
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SharedDataFile.WriteAllTextAtomic(path, JsonSerializer.Serialize(this, ClientJsonContext.Default.RemoteConfig));
    }

    /// <summary>
    /// Persistent installation-scoped device ID stored alongside Pairing.json so re-pairing
    /// the same PC viewer reuses its server record instead of creating duplicates.
    /// </summary>
    public static string GetOrCreateClientDeviceId(string dataDirectory)
    {
        var idPath = Path.Combine(dataDirectory, "ClientId.txt");
        if (TryReadValidClientId(idPath) is { } saved)
            return saved;

        var existing = Load(RemotePhotoSource.ConfigPath(dataDirectory))?.DeviceId?.Trim();
        var chosen = IsPersistableClientId(existing) ? existing! : MeshTrust.GenerateIdHex();
        SaveClientDeviceId(dataDirectory, chosen);
        return chosen;
    }

    public static void SaveClientDeviceId(string dataDirectory, string? deviceId)
    {
        if (!IsPersistableClientId(deviceId))
            return;
        try
        {
            Directory.CreateDirectory(dataDirectory);
            SharedDataFile.WriteAllTextAtomic(Path.Combine(dataDirectory, "ClientId.txt"), deviceId!.Trim());
        }
        catch (IOException)
        {
        }
    }

    private static bool IsPersistableClientId(string? deviceId)
    {
        var trimmed = deviceId?.Trim();
        return MeshTrust.IsValidDeviceId(trimmed)
               && !string.Equals(trimmed, "ephemeral", StringComparison.OrdinalIgnoreCase)
               && !trimmed!.StartsWith("ephemeral-", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryReadValidClientId(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var raw = File.ReadAllText(path).Trim();
            return IsPersistableClientId(raw) ? raw : null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
