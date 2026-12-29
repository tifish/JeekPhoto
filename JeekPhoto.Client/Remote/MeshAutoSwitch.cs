using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekTools.Sync;

namespace JeekPhoto.Client.Remote;

public enum MeshFallbackTier
{
    Lan,
    External,
}

/// <summary>
/// Automatic routing across trusted desktop servers in the same Mesh for PC clients:
/// prefers reachable LAN peers on office/home Wi-Fi and falls back to public WAN peers when outside.
/// </summary>
public static class MeshAutoSwitch
{
    private const string DiscoveryServiceName = "jeekphoto";

    public static List<RemoteMeshServer> OtherMeshPeers(RemoteConfig current)
    {
        return current.MeshServers
            .Where(peer =>
                MeshTrust.IsValidHex64(peer.Fingerprint)
                && !string.Equals(peer.Fingerprint, current.Fingerprint, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(current.ServerDeviceId)
                    || !string.Equals(peer.DeviceId, current.ServerDeviceId, StringComparison.OrdinalIgnoreCase))
                && peer.AllHosts.Count > 0)
            .ToList();
    }

    public static List<string> PeerCandidatesForTier(
        RemoteMeshServer peer,
        MeshFallbackTier tier,
        IReadOnlyList<string>? discoveredLanHosts = null)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? raw)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrEmpty(trimmed))
                return;
            var isLan = ServerConnection.IsLanHost(trimmed);
            if ((tier == MeshFallbackTier.Lan) != isLan)
                return;
            if (seen.Add(trimmed))
                result.Add(trimmed);
        }

        if (tier == MeshFallbackTier.Lan)
        {
            foreach (var h in peer.LanHosts)
                Add(h);
            if (discoveredLanHosts is not null)
            {
                foreach (var h in discoveredLanHosts)
                    Add(h);
            }
        }
        else
        {
            Add(peer.PublicHost);
            foreach (var h in peer.AllHosts)
                Add(h);
        }

        return result;
    }

    /// <summary>
    /// Concurrently probes other Mesh desktop servers for the requested <paramref name="tier"/>.
    /// Reuses each peer's cached device token when valid (1 status RTT, no token rotation) and
    /// automatically falls back to HMAC mesh auth using <c>current.MeshKey</c> when needed.
    /// </summary>
    public static async Task<RemoteConfig?> TryFindReachablePeerAsync(
        RemoteConfig current,
        MeshFallbackTier tier,
        string deviceName,
        Func<CancellationToken, Task<IReadOnlyList<LanDiscoveredServer>>>? discoverLanServers = null,
        CancellationToken cancellationToken = default)
    {
        var peers = OtherMeshPeers(current);
        if (peers.Count == 0)
            return null;

        var hasMeshKey = MeshTrust.IsValidHex64(current.MeshKey);
        Dictionary<string, List<string>> discoveredByFp = new(StringComparer.OrdinalIgnoreCase);
        if (tier == MeshFallbackTier.Lan)
        {
            try
            {
                var discover = discoverLanServers
                    ?? (ct => LanDiscoveryBeacon.DiscoverAsync(DiscoveryServiceName, TimeSpan.FromMilliseconds(700), cancellationToken: ct));
                var found = await discover(cancellationToken);
                foreach (var item in found)
                {
                    if (!MeshTrust.IsValidHex64(item.Fingerprint))
                        continue;
                    if (!discoveredByFp.TryGetValue(item.Fingerprint, out var list))
                    {
                        list = [];
                        discoveredByFp[item.Fingerprint] = list;
                    }
                    foreach (var h in item.Hosts)
                    {
                        if (!string.IsNullOrWhiteSpace(h) && !list.Contains(h, StringComparer.OrdinalIgnoreCase))
                            list.Add(h.Trim());
                    }
                }
            }
            catch
            {
                // Ignore LAN UDP discovery failures; static peer LAN hosts still work.
            }
        }

        var candidates = new List<(RemoteMeshServer Peer, List<string> Hosts)>();
        foreach (var peer in peers)
        {
            discoveredByFp.TryGetValue(peer.Fingerprint, out var discovered);
            var hosts = PeerCandidatesForTier(peer, tier, discovered);
            if (hosts.Count == 0)
                continue;
            if (string.IsNullOrEmpty(peer.Token) && !hasMeshKey)
                continue;
            candidates.Add((peer, hosts));
        }

        if (candidates.Count == 0)
            return null;

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        raceCts.CancelAfter(tier == MeshFallbackTier.Lan ? TimeSpan.FromMilliseconds(2500) : TimeSpan.FromSeconds(8));

        var tasks = candidates
            .Select(c => ProbeSinglePeerAsync(current, c.Peer, c.Hosts, tier == MeshFallbackTier.Lan, deviceName, raceCts.Token))
            .ToList();

        while (tasks.Count > 0)
        {
            var finished = await Task.WhenAny(tasks);
            tasks.Remove(finished);
            RemoteConfig? winner = null;
            try
            {
                winner = await finished;
            }
            catch
            {
            }

            if (winner is not null)
            {
                raceCts.Cancel();
                return winner;
            }
        }

        return null;
    }

    private static async Task<RemoteConfig?> ProbeSinglePeerAsync(
        RemoteConfig current,
        RemoteMeshServer peer,
        List<string> hosts,
        bool isLan,
        string deviceName,
        CancellationToken cancellationToken)
    {
        var cachedToken = peer.Token;
        string? reachableHostNeedingAuth = null;

        if (!string.IsNullOrEmpty(cachedToken))
        {
            var connectTimeout = isLan ? TimeSpan.FromMilliseconds(1200) : TimeSpan.FromSeconds(4);
            using var client = new HttpClient(ServerConnection.CreateHandler(peer.Fingerprint, connectTimeout))
            {
                Timeout = isLan ? TimeSpan.FromMilliseconds(2000) : TimeSpan.FromSeconds(6),
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };

            foreach (var host in hosts)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/api/v1/status");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cachedToken);
                    using var resp = await client.SendAsync(req, cancellationToken);
                    if (resp.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        reachableHostNeedingAuth = host;
                        break;
                    }
                    if (!resp.IsSuccessStatusCode)
                        continue;

                    ServerStatus? status = null;
                    try
                    {
                        status = await resp.Content.ReadFromJsonAsync(ApiJsonContext.Default.ServerStatus, cancellationToken);
                    }
                    catch
                    {
                    }

                    var advLan = status?.LanHosts?.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var lanHosts = advLan is { Count: > 0 } ? advLan : [.. peer.LanHosts];
                    var pub = !string.IsNullOrWhiteSpace(status?.PublicHost) ? status!.PublicHost!.Trim() : peer.PublicHost;
                    var next = BuildSwitchedConfig(
                        current,
                        peer,
                        host,
                        serverName: !string.IsNullOrWhiteSpace(status?.ServerName) ? status!.ServerName : peer.Name,
                        token: cachedToken,
                        lanHosts: lanHosts,
                        publicHost: pub);
                    return next;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }
                catch
                {
                }
            }
        }

        if (!MeshTrust.IsValidHex64(current.MeshKey))
            return null;

        var authHosts = reachableHostNeedingAuth is not null
            ? [reachableHostNeedingAuth, .. hosts.Where(h => !h.Equals(reachableHostNeedingAuth, StringComparison.OrdinalIgnoreCase))]
            : hosts;
        try
        {
            return await Pairing.MeshSwitchOnHostsAsync(
                current,
                peer,
                authHosts,
                deviceName,
                connectTimeout: isLan ? TimeSpan.FromMilliseconds(1500) : TimeSpan.FromSeconds(4),
                requestTimeout: isLan ? TimeSpan.FromMilliseconds(2500) : TimeSpan.FromSeconds(8),
                cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    private static RemoteConfig BuildSwitchedConfig(
        RemoteConfig current,
        RemoteMeshServer peer,
        string winningHost,
        string serverName,
        string token,
        List<string> lanHosts,
        string publicHost)
    {
        current.SyncActiveServerToken();
        var next = new RemoteConfig
        {
            ServerName = serverName,
            Hosts = [winningHost, .. lanHosts.Where(h => !h.Equals(winningHost, StringComparison.OrdinalIgnoreCase)), .. peer.AllHosts.Where(h => !h.Equals(winningHost, StringComparison.OrdinalIgnoreCase))],
            LanHosts = lanHosts,
            PublicHost = publicHost,
            LastHost = winningHost,
            Fingerprint = peer.Fingerprint.ToUpperInvariant(),
            DeviceId = current.DeviceId,
            ServerDeviceId = peer.DeviceId,
            CacheLimitGb = current.CacheLimitGb,
            Language = current.Language,
            Theme = current.Theme,
            MeshId = current.MeshId,
            MeshKey = current.MeshKey,
            MeshServers = [.. current.MeshServers],
            MeshRevoked = [.. current.MeshRevoked],
            Token = token,
        };
        next.Hosts = next.Hosts.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        next.SyncActiveServerToken();
        return next;
    }
}
