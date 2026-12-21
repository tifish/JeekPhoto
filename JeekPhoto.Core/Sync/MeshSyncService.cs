using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.People;
using JeekPhoto.Core.Security;
using JeekTools;
using JeekTools.Sync;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Sync;

internal sealed class MeshJournalData
{
    public List<MeshFavoriteRecord> Favorites { get; set; } = [];
    public List<MeshPersonRecord> People { get; set; } = [];
}

/// <summary>
/// Peer-to-peer mesh coordinator for JeekPhoto PC servers:
/// - Handles outbound pairing with other JeekPhoto PCs (merging meshes without sync groups).
/// - Handles zero-re-pair transitive auto-authentication via POST /api/v1/mesh/challenge + /api/v1/mesh/auth
///   using JeekTools.Sync.MeshTrust (service = "jeekphoto").
/// - Runs peer directory + revocation gossip across mesh peers.
/// - Bidirectionally syncs Favorites and People metadata (LWW) with peers that have SyncEnabled = true.
/// </summary>
public sealed class MeshSyncService : IDisposable
{
    public const string ServiceName = "jeekphoto";
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(MeshSyncService));

    private sealed class MeshRevokedException(string message) : InvalidOperationException(message);

    private readonly PhotoServer _server;
    private readonly string _journalPath;
    private readonly Lock _journalGate = new();
    private readonly Lock _loopGate = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly MeshJournalData _journal;
    private CancellationTokenSource? _loopCts;
    private Task _loopTask = Task.CompletedTask;
    private CancellationTokenSource? _gossipDebounceCts;
    private volatile bool _disposed;
    private readonly AsyncLocal<bool> _suppressStoreEvents = new();
    private readonly AsyncLocal<bool> _suppressDeviceEvents = new();

    public MeshSyncService(PhotoServer server, string journalPath)
    {
        _server = server;
        _journalPath = journalPath;
        Challenges = new MeshChallengeStore();
        _journal = LoadJournal(journalPath);
        SeedJournalFromStoresLocked();
        SaveJournalLocked();
        SyncLocalDevicesIntoDirectory();

        _server.Favorites.FavoriteChanged += OnLocalFavoriteChanged;
        _server.PeopleStore.Changed += OnLocalPeopleChanged;
        _server.Devices.Changed += OnLocalDevicesChanged;
        _server.SettingsChanged += OnLocalSettingsChanged;
    }

    public MeshChallengeStore Challenges { get; }

    public event Action? Changed;

    public void StartBackgroundLoop()
    {
        lock (_loopGate)
        {
            if (_loopCts is not null)
                return;
            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;
            _loopTask = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(60), token);
                        await SyncAllPeersAsync(waitIfBusy: false, token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        Log.ZLogWarning(ex, $"Background mesh sync cycle failed");
                    }
                }
            }, token);
        }
    }

    public void StopBackgroundLoop()
    {
        CancellationTokenSource? cts;
        lock (_loopGate)
        {
            cts = _loopCts;
            _loopCts = null;
        }

        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Task loopTask;
        CancellationTokenSource? cts;
        CancellationTokenSource? debounceCts;
        lock (_loopGate)
        {
            cts = _loopCts;
            _loopCts = null;
            loopTask = _loopTask;
            debounceCts = _gossipDebounceCts;
            _gossipDebounceCts = null;
        }

        cts?.Cancel();
        debounceCts?.Cancel();
        debounceCts?.Dispose();
        var stopped = false;
        try
        {
            stopped = loopTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            stopped = true;
        }

        cts?.Dispose();
        _server.Favorites.FavoriteChanged -= OnLocalFavoriteChanged;
        _server.PeopleStore.Changed -= OnLocalPeopleChanged;
        _server.Devices.Changed -= OnLocalDevicesChanged;
        _server.SettingsChanged -= OnLocalSettingsChanged;
        if (stopped)
            _syncGate.Dispose();
    }

    public void SyncLocalDevicesIntoDirectory()
    {
        _server.Mesh.SyncLocalClientDevices(_server.Devices.List(), _server.Settings.ServerName);
    }

    /// <summary>
    /// Schedules a lightweight debounced gossip pass to propagate newly paired phones, renames,
    /// address updates, or revocations to connected desktop peers without triggering metadata sync.
    /// </summary>
    public void ScheduleBackgroundGossip()
    {
        if (_disposed || !_server.IsRunning)
            return;
        CancellationToken token;
        lock (_loopGate)
        {
            if (_disposed)
                return;
            _gossipDebounceCts?.Cancel();
            _gossipDebounceCts?.Dispose();
            _gossipDebounceCts = new CancellationTokenSource();
            token = _gossipDebounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), token);
                await GossipAllPeersAsync(waitIfBusy: false, token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Event-driven mesh gossip failed");
            }
        }, token);
    }

    public async Task<(int GossipedPeers, int FailedPeers)> GossipAllPeersAsync(bool waitIfBusy = true, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return (0, 0);
        if (waitIfBusy)
            await _syncGate.WaitAsync(cancellationToken);
        else if (!await _syncGate.WaitAsync(0, cancellationToken))
            return (0, 0);

        try
        {
            SyncLocalDevicesIntoDirectory();
            var peers = _server.Mesh.ListPeers();
            var gossiped = 0;
            var failed = 0;
            foreach (var peer in peers)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;
                try
                {
                    if (await SyncPeerCoreAsync(peer.DeviceId, gossipOnly: true, cancellationToken))
                        gossiped++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.ZLogWarning(ex, $"Mesh gossip failed for peer {peer.Name} ({peer.DeviceId})");
                }
            }
            Changed?.Invoke();
            return (gossiped, failed);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public MeshPeerDto BuildSelfEntry()
    {
        var addresses = _server.GetAddresses();
        var lanHosts = addresses.LanHosts.ToList();
        if (lanHosts.Count == 0 && _server.Port > 0)
            lanHosts.Add($"127.0.0.1:{_server.Port}");
        return new MeshPeerDto(
            DeviceId: _server.Mesh.DeviceId,
            Name: _server.Settings.ServerName,
            Platform: "windows",
            Role: "server",
            Fingerprint: _server.CertificateFingerprint,
            LanHosts: lanHosts,
            PublicHost: addresses.PublicHost,
            UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// Pairs this JeekPhoto PC server with another JeekPhoto PC server using its jeekphoto://pair?... link.
    /// Joins/merges the shared mesh, stores the remote PC as a direct peer (SyncEnabled=true),
    /// gossips peer directories, and runs an initial metadata sync.
    /// </summary>
    public async Task<MeshPeerRecord> PairWithServerAsync(string pairingUri, CancellationToken cancellationToken = default)
    {
        var link = ParsePairingUri(pairingUri);
        if (string.Equals(link.Fingerprint, _server.CertificateFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能与本机自己配对。");

        SyncLocalDevicesIntoDirectory();
        var self = BuildSelfEntry();
        var (_, localMeshId, localMeshKey, _) = _server.Mesh.GetIdentity();
        var directory = _server.Mesh.GetDirectorySnapshot(self);
        var revoked = _server.Mesh.GetRevokedSnapshot();

        var request = new PairRequest(
            Code: link.Code,
            DeviceName: _server.Settings.ServerName,
            DeviceId: self.DeviceId,
            Platform: "windows",
            Role: "server",
            Fingerprint: self.Fingerprint,
            LanHosts: self.LanHosts,
            PublicHost: self.PublicHost,
            MeshId: localMeshId,
            MeshKey: localMeshKey,
            MeshDirectory: directory,
            MeshRevoked: revoked);

        using var client = CreatePinnedClient(link.Fingerprint, TimeSpan.FromSeconds(15));
        var orderedHosts = OrderCandidateHosts(link.Hosts, null);
        string? pairedDeviceId = null;
        Exception? lastError = null;
        foreach (var host in orderedHosts)
        {
            try
            {
                using var response = await client.PostAsJsonAsync(
                    $"https://{host}/api/v1/pair",
                    request,
                    ApiJsonContext.Default.PairRequest,
                    cancellationToken);
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    throw new InvalidOperationException("配对码已失效或已被使用，请在对方电脑上重新生成。");
                if (!response.IsSuccessStatusCode)
                {
                    lastError = new HttpRequestException($"HTTP {(int)response.StatusCode} from {host}");
                    continue;
                }

                var paired = await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.PairResponse, cancellationToken)
                             ?? throw new HttpRequestException("Empty pairing response");

                if (!string.IsNullOrEmpty(paired.MeshKey))
                    _server.Mesh.MergeMeshKey(paired.MeshId, paired.MeshKey, adoptAsPrimary: true);

                var peerDeviceId = MeshTrust.IsValidDeviceId(paired.ServerDeviceId)
                    ? paired.ServerDeviceId!
                    : link.Fingerprint.ToLowerInvariant()[..32];
                var peerLanHosts = paired.LanHosts is { Count: > 0 } l
                    ? l.Where(MeshTrust.IsValidHostPort).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                    : orderedHosts.Where(PairingService.IsLanHost).ToList();
                if (peerLanHosts.Count == 0 && PairingService.IsLanHost(host))
                    peerLanHosts.Add(host);
                var peerPublicHost = paired.PublicHost is { Length: > 0 } p && MeshTrust.IsValidHostPort(p)
                    ? p
                    : orderedHosts.FirstOrDefault(h => !PairingService.IsLanHost(h));

                var peerDto = new MeshPeerDto(
                    DeviceId: peerDeviceId,
                    Name: string.IsNullOrWhiteSpace(paired.ServerName) ? link.ServerName : paired.ServerName,
                    Platform: "windows",
                    Role: "server",
                    Fingerprint: link.Fingerprint.ToUpperInvariant(),
                    LanHosts: peerLanHosts,
                    PublicHost: peerPublicHost,
                    UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                _server.Mesh.UpsertDirectPeer(peerDto, token: paired.Token, lastHost: host, defaultSyncEnabled: true);

                var (_, trustedClients, newlyRevoked, storeChanged) = _server.Mesh.MergeGossip(paired.MeshDirectory, paired.MeshRevoked, peerDto.Name);
                ApplyMergedDirectoryResult(trustedClients, newlyRevoked, propagateIfChanged: storeChanged);

                pairedDeviceId = peerDeviceId;
                break;
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
            }
        }

        if (pairedDeviceId is null)
            throw new InvalidOperationException($"连接不上对方电脑（{string.Join("、", link.Hosts)}）：{lastError?.Message ?? "未知错误"}");

        // Push back our merged directory and sync metadata immediately; pairing itself already succeeded.
        try
        {
            await SyncPeerAsync(pairedDeviceId, waitIfBusy: true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.ZLogWarning(ex, $"Initial sync after pairing with {pairedDeviceId} failed");
        }

        return _server.Mesh.GetPeer(pairedDeviceId) ?? throw new InvalidOperationException("配对后未找到节点记录。");
    }

    public async Task<(int SyncedPeers, int FailedPeers)> SyncAllPeersAsync(bool waitIfBusy = true, CancellationToken cancellationToken = default)
    {
        if (waitIfBusy)
            await _syncGate.WaitAsync(cancellationToken);
        else if (!await _syncGate.WaitAsync(0, cancellationToken))
            return (0, 0);

        try
        {
            var peers = _server.Mesh.ListPeers();
            var synced = 0;
            var failed = 0;
            foreach (var peer in peers)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;
                try
                {
                    if (await SyncPeerCoreAsync(peer.DeviceId, gossipOnly: false, cancellationToken))
                        synced++;
                }
                catch (Exception ex)
                {
                    failed++;
                    _server.Mesh.UpdatePeerSyncResult(peer.DeviceId, null, "", ex.Message);
                    Log.ZLogWarning(ex, $"Mesh sync failed for peer {peer.Name} ({peer.DeviceId})");
                }
            }
            Changed?.Invoke();
            return (synced, failed);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public async Task<bool> SyncPeerAsync(string peerDeviceId, bool waitIfBusy = true, CancellationToken cancellationToken = default)
    {
        if (waitIfBusy)
            await _syncGate.WaitAsync(cancellationToken);
        else if (!await _syncGate.WaitAsync(0, cancellationToken))
            return false;

        try
        {
            var result = await SyncPeerCoreAsync(peerDeviceId, gossipOnly: false, cancellationToken);
            Changed?.Invoke();
            return result;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<bool> SyncPeerCoreAsync(string peerDeviceId, bool gossipOnly, CancellationToken cancellationToken)
    {
        var peer = _server.Mesh.GetPeer(peerDeviceId);
        if (peer is null || !MeshTrust.IsValidHex64(peer.Fingerprint))
            return false;

        var hosts = OrderCandidateHosts(BuildPeerHosts(peer), peer.LastHost);
        if (hosts.Count == 0)
            return false;

        // Initiate mesh auto-auth + gossip for direct peers, peers with SyncEnabled=true, or peers we already hold a token for.
        // Auto-discovered peers with SyncEnabled=false stay passive until explicitly enabled by the user.
        var token = _server.Mesh.GetPeerToken(peerDeviceId);
        if (string.IsNullOrEmpty(token) && !peer.SyncEnabled && !string.Equals(peer.Source, "direct", StringComparison.Ordinal))
            return false;

        using var client = CreatePinnedClient(peer.Fingerprint, TimeSpan.FromSeconds(15));
        string? activeHost = null;

        if (string.IsNullOrEmpty(token))
        {
            (token, activeHost) = await AuthenticateWithMeshAsync(client, peer, hosts, cancellationToken);
        }
        else
        {
            activeHost = hosts[0];
        }

        SyncLocalDevicesIntoDirectory();
        var self = BuildSelfEntry();
        var (_, meshId, _, _) = _server.Mesh.GetIdentity();
        var gossipRequest = new MeshGossipRequest(
            MeshId: meshId,
            Directory: _server.Mesh.GetDirectorySnapshot(self),
            Revoked: _server.Mesh.GetRevokedSnapshot(),
            SenderDeviceId: self.DeviceId,
            SenderName: self.Name);

        var (gossipResp, usedHost, currentToken) = await SendWithMeshAuthRetryAsync(
            client, peer, hosts, activeHost, token,
            (host, tok, ct) => PostJsonAsync(client, $"https://{host}/api/v1/mesh/gossip", gossipRequest,
                ApiJsonContext.Default.MeshGossipRequest, ApiJsonContext.Default.MeshGossipResponse, tok, ct),
            cancellationToken);

        if (!string.IsNullOrEmpty(gossipResp.MeshKey))
            _server.Mesh.MergeMeshKey(gossipResp.MeshId, gossipResp.MeshKey, adoptAsPrimary: true);

        var (_, trustedClients, newlyRevoked, storeChanged) = _server.Mesh.MergeGossip(gossipResp.Directory, gossipResp.Revoked, peer.Name);
        ApplyMergedDirectoryResult(trustedClients, newlyRevoked, propagateIfChanged: storeChanged);

        if (gossipOnly || !peer.SyncEnabled)
            return true;

        var localState = BuildLocalMetadataState();
        var (remoteMerged, _, _) = await SendWithMeshAuthRetryAsync(
            client, peer, hosts, usedHost, currentToken,
            (host, tok, ct) => PostJsonAsync(client, $"https://{host}/api/v1/mesh/sync", localState,
                ApiJsonContext.Default.MeshMetadataState, ApiJsonContext.Default.MeshMetadataState, tok, ct),
            cancellationToken);

        var (favChanges, peopleChanges) = MergeRemoteMetadataState(remoteMerged);
        var summary = (favChanges, peopleChanges) switch
        {
            (0, 0) => "已是最新",
            (> 0, 0) => $"同步收藏 {favChanges} 项",
            (0, > 0) => $"同步人物 {peopleChanges} 项",
            _ => $"同步收藏 {favChanges} 项、人物 {peopleChanges} 项",
        };
        _server.Mesh.UpdatePeerSyncResult(peerDeviceId, DateTimeOffset.Now, summary, error: null);
        return true;
    }

    private async Task<(T Response, string Host, string Token)> SendWithMeshAuthRetryAsync<T>(
        HttpClient client,
        MeshPeerRecord peer,
        List<string> hosts,
        string? preferredHost,
        string token,
        Func<string, string, CancellationToken, Task<(HttpStatusCode Status, T? Body)>> call,
        CancellationToken cancellationToken)
    {
        var candidates = OrderCandidateHosts(hosts, preferredHost);
        Exception? lastError = null;
        foreach (var host in candidates)
        {
            try
            {
                var (status, body) = await call(host, token, cancellationToken);
                if (status == HttpStatusCode.Unauthorized)
                {
                    var (freshToken, authHost) = await AuthenticateWithMeshAsync(client, peer, [host], cancellationToken);
                    token = freshToken;
                    (status, body) = await call(authHost, token, cancellationToken);
                }

                if (status is >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices && body is not null)
                    return (body, host, token);
                lastError = new HttpRequestException($"HTTP {(int)status} from {host}");
            }
            catch (MeshRevokedException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new HttpRequestException($"Could not reach peer {peer.Name}");
    }

    private async Task<(string Token, string Host)> AuthenticateWithMeshAsync(
        HttpClient client,
        MeshPeerRecord peer,
        IReadOnlyList<string> hosts,
        CancellationToken cancellationToken)
    {
        var self = BuildSelfEntry();
        var (_, _, _, acceptedKeys) = _server.Mesh.GetIdentity();
        if (acceptedKeys.Count == 0)
            throw new InvalidOperationException("本地网络密钥未初始化。");

        Exception? lastError = null;
        foreach (var host in hosts)
        {
            foreach (var key in acceptedKeys)
            {
                try
                {
                    using var challengeResp = await client.PostAsJsonAsync(
                        $"https://{host}/api/v1/mesh/challenge",
                        new MeshChallengeRequest(self.DeviceId),
                        ApiJsonContext.Default.MeshChallengeRequest,
                        cancellationToken);
                    if (challengeResp.StatusCode == HttpStatusCode.Forbidden)
                        throw new MeshRevokedException("该节点已吊销本机访问权限。");
                    if (!challengeResp.IsSuccessStatusCode)
                    {
                        lastError = new HttpRequestException($"Challenge HTTP {(int)challengeResp.StatusCode}");
                        break;
                    }

                    var challenge = await challengeResp.Content.ReadFromJsonAsync(ApiJsonContext.Default.MeshChallengeResponse, cancellationToken)
                                    ?? throw new HttpRequestException("Empty mesh challenge response");
                    if (!MeshTrust.IsValidHex64(challenge.Nonce))
                        throw new HttpRequestException("Invalid challenge nonce");

                    var proof = MeshTrust.ComputeAuthProof(
                        key,
                        challenge.Nonce,
                        self.DeviceId,
                        peer.Fingerprint,
                        service: ServiceName);

                    var authReq = new MeshAuthRequest(
                        DeviceId: self.DeviceId,
                        DeviceName: self.Name,
                        Nonce: challenge.Nonce,
                        Proof: proof,
                        Platform: "windows",
                        Role: "server",
                        Fingerprint: self.Fingerprint,
                        LanHosts: self.LanHosts,
                        PublicHost: self.PublicHost);

                    using var authResp = await client.PostAsJsonAsync(
                        $"https://{host}/api/v1/mesh/auth",
                        authReq,
                        ApiJsonContext.Default.MeshAuthRequest,
                        cancellationToken);
                    if (authResp.StatusCode == HttpStatusCode.Forbidden)
                    {
                        lastError = new InvalidOperationException("网内自动授权校验失败。");
                        continue; // try next accepted mesh key
                    }
                    if (!authResp.IsSuccessStatusCode)
                    {
                        lastError = new HttpRequestException($"MeshAuth HTTP {(int)authResp.StatusCode}");
                        break;
                    }

                    var authed = await authResp.Content.ReadFromJsonAsync(ApiJsonContext.Default.MeshAuthResponse, cancellationToken)
                                 ?? throw new HttpRequestException("Empty mesh auth response");
                    if (!string.IsNullOrEmpty(authed.MeshKey))
                        _server.Mesh.MergeMeshKey(authed.MeshId, authed.MeshKey, adoptAsPrimary: true);
                    _server.Mesh.UpdatePeerToken(peer.DeviceId, authed.Token, host);
                    var (_, trustedClients, newlyRevoked, storeChanged) = _server.Mesh.MergeGossip(authed.MeshDirectory, authed.MeshRevoked, peer.Name);
                    ApplyMergedDirectoryResult(trustedClients, newlyRevoked, propagateIfChanged: storeChanged);
                    return (authed.Token, host);
                }
                catch (MeshRevokedException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    lastError = ex;
                    break;
                }
            }
        }

        throw lastError ?? new InvalidOperationException($"无法自动授权连接 {peer.Name}");
    }

    public MeshMetadataState BuildLocalMetadataState()
    {
        lock (_journalGate)
        {
            SeedJournalFromStoresLocked();
            return new MeshMetadataState(
                Favorites: _journal.Favorites.ToList(),
                People: _journal.People.ToList());
        }
    }

    public (int FavoritesChanged, int PeopleChanged) MergeRemoteMetadataState(MeshMetadataState remote)
    {
        var favChanges = 0;
        var peopleChanges = 0;
        List<MeshFavoriteRecord> favSnapshot;
        List<MeshPersonRecord> peopleSnapshot;

        lock (_journalGate)
        {
            SeedJournalFromStoresLocked();

            var favMap = _journal.Favorites
                .ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
            foreach (var incoming in remote.Favorites ?? [])
            {
                if (string.IsNullOrWhiteSpace(incoming.Path)) continue;
                if (!favMap.TryGetValue(incoming.Path, out var existing) || incoming.UpdatedAtMs > existing.UpdatedAtMs)
                {
                    favMap[incoming.Path] = incoming;
                    if (existing is null || existing.Favorite != incoming.Favorite)
                        favChanges++;
                }
            }
            _journal.Favorites = favMap.Values.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();

            var peopleMap = _journal.People
                .ToDictionary(p => p.Id, StringComparer.Ordinal);
            foreach (var incoming in remote.People ?? [])
            {
                if (string.IsNullOrWhiteSpace(incoming.Id)) continue;
                if (!peopleMap.TryGetValue(incoming.Id, out var existing) || incoming.UpdatedAtMs > existing.UpdatedAtMs)
                {
                    peopleMap[incoming.Id] = incoming;
                    peopleChanges++;
                }
            }
            _journal.People = peopleMap.Values.OrderBy(p => p.Id, StringComparer.Ordinal).ToList();

            if (favChanges > 0 || peopleChanges > 0)
                SaveJournalLocked();

            favSnapshot = _journal.Favorites.ToList();
            peopleSnapshot = _journal.People.ToList();
        }

        if (favChanges > 0 || peopleChanges > 0)
        {
            _suppressStoreEvents.Value = true;
            try
            {
                if (favChanges > 0)
                {
                    _server.Favorites.SetBatch(favSnapshot.Select(fav => (fav.Path, fav.Favorite)));
                    _server.Library?.ReloadFavorites();
                }

                if (peopleChanges > 0)
                {
                    _server.PeopleStore.Update(list =>
                    {
                        var byId = list.ToDictionary(p => p.Id, StringComparer.Ordinal);
                        foreach (var rec in peopleSnapshot)
                        {
                            if (rec.Deleted)
                            {
                                byId.Remove(rec.Id);
                            }
                            else
                            {
                                byId[rec.Id] = new PersonRecord
                                {
                                    Id = rec.Id,
                                    Name = rec.Name,
                                    Faces = (rec.Faces ?? []).Select(f => new FaceRef(f.Path, f.X, f.Y, f.W, f.H)).ToList(),
                                    NotFaces = (rec.NotFaces ?? []).Select(f => new FaceRef(f.Path, f.X, f.Y, f.W, f.H)).ToList(),
                                };
                            }
                        }
                        list.Clear();
                        list.AddRange(byId.Values);
                        return true;
                    });
                }
            }
            finally
            {
                _suppressStoreEvents.Value = false;
            }
        }

        return (favChanges, peopleChanges);
    }

    public void ApplyRemoteRevocations(IEnumerable<string> revokedDeviceIds)
    {
        _suppressDeviceEvents.Value = true;
        try
        {
            foreach (var id in revokedDeviceIds)
                _server.Devices.Revoke(id);
        }
        finally
        {
            _suppressDeviceEvents.Value = false;
        }
    }

    /// <summary>
    /// Materializes trusted phone/viewer devices learned from desktop peers into <see cref="DeviceStore"/>
    /// (idempotently, with SyncEnabled=false by default) and applies remote revocations.
    /// </summary>
    public void ApplyMergedDirectoryResult(
        IEnumerable<MeshPeerDto> trustedClientDevices,
        IEnumerable<string> newlyRevokedDeviceIds,
        bool propagateIfChanged)
    {
        var anyDeviceChanged = false;
        _suppressDeviceEvents.Value = true;
        try
        {
            foreach (var id in newlyRevokedDeviceIds)
            {
                if (_server.Devices.Revoke(id))
                    anyDeviceChanged = true;
            }

            foreach (var client in trustedClientDevices)
            {
                if (string.Equals(client.DeviceId, _server.Mesh.DeviceId, StringComparison.Ordinal))
                    continue;
                if (_server.Mesh.IsRevoked(client.DeviceId))
                    continue;
                if (client.Role is not ("phone" or "viewer"))
                    continue;
                if (_server.Devices.UpsertMeshDevice(
                    client.DeviceId,
                    client.Name,
                    client.Role,
                    client.IntroducedBy ?? "",
                    client.UpdatedAtMs))
                {
                    anyDeviceChanged = true;
                }
            }
        }
        finally
        {
            _suppressDeviceEvents.Value = false;
        }

        if (propagateIfChanged || anyDeviceChanged)
            ScheduleBackgroundGossip();
    }

    private void OnLocalDevicesChanged()
    {
        if (_suppressDeviceEvents.Value || _disposed)
            return;
        if (_server.Mesh.SyncLocalClientDevices(_server.Devices.List(), _server.Settings.ServerName))
            ScheduleBackgroundGossip();
    }

    private void OnLocalSettingsChanged()
    {
        if (_disposed)
            return;
        ScheduleBackgroundGossip();
    }

    private void OnLocalFavoriteChanged(string relPath, bool favorite)
    {
        if (_suppressStoreEvents.Value) return;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_journalGate)
        {
            _journal.Favorites.RemoveAll(f => string.Equals(f.Path, relPath, StringComparison.OrdinalIgnoreCase));
            _journal.Favorites.Add(new MeshFavoriteRecord(relPath, favorite, nowMs));
            SaveJournalLocked();
        }
    }

    private void OnLocalPeopleChanged()
    {
        if (_suppressStoreEvents.Value) return;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var current = _server.PeopleStore.Snapshot();
        lock (_journalGate)
        {
            var currentIds = new HashSet<string>(current.Select(p => p.Id), StringComparer.Ordinal);
            var existingById = _journal.People.ToDictionary(p => p.Id, StringComparer.Ordinal);
            var changed = false;
            foreach (var p in current)
            {
                var faces = p.Faces.Select(f => new MeshFaceRefDto(f.Path, f.X, f.Y, f.W, f.H)).ToList();
                var notFaces = p.NotFaces.Select(f => new MeshFaceRefDto(f.Path, f.X, f.Y, f.W, f.H)).ToList();
                if (existingById.TryGetValue(p.Id, out var prev)
                    && !prev.Deleted
                    && string.Equals(prev.Name, p.Name, StringComparison.Ordinal)
                    && (prev.Faces ?? []).SequenceEqual(faces)
                    && (prev.NotFaces ?? []).SequenceEqual(notFaces))
                {
                    continue;
                }

                existingById[p.Id] = new MeshPersonRecord(
                    p.Id,
                    p.Name,
                    faces,
                    notFaces,
                    Deleted: false,
                    UpdatedAtMs: nowMs);
                changed = true;
            }
            foreach (var id in existingById.Keys.ToArray())
            {
                if (!currentIds.Contains(id) && !existingById[id].Deleted)
                {
                    existingById[id] = existingById[id] with { Deleted = true, UpdatedAtMs = nowMs };
                    changed = true;
                }
            }
            if (changed)
            {
                _journal.People = existingById.Values.ToList();
                SaveJournalLocked();
            }
        }
    }

    private void SeedJournalFromStoresLocked()
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var favMap = _journal.Favorites.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var path in _server.Favorites.Paths())
        {
            if (!favMap.ContainsKey(path))
                favMap[path] = new MeshFavoriteRecord(path, Favorite: true, UpdatedAtMs: nowMs);
        }
        _journal.Favorites = favMap.Values.ToList();

        var peopleMap = _journal.People.ToDictionary(p => p.Id, StringComparer.Ordinal);
        foreach (var p in _server.PeopleStore.Snapshot())
        {
            if (!peopleMap.ContainsKey(p.Id))
            {
                peopleMap[p.Id] = new MeshPersonRecord(
                    p.Id,
                    p.Name,
                    p.Faces.Select(f => new MeshFaceRefDto(f.Path, f.X, f.Y, f.W, f.H)).ToList(),
                    p.NotFaces.Select(f => new MeshFaceRefDto(f.Path, f.X, f.Y, f.W, f.H)).ToList(),
                    Deleted: false,
                    UpdatedAtMs: nowMs);
            }
        }
        _journal.People = peopleMap.Values.ToList();
    }

    private static List<string> BuildPeerHosts(MeshPeerRecord peer)
    {
        var list = new List<string>();
        list.AddRange(peer.LanHosts);
        if (!string.IsNullOrWhiteSpace(peer.PublicHost))
            list.Add(peer.PublicHost.Trim());
        if (!string.IsNullOrWhiteSpace(peer.LastHost))
            list.Add(peer.LastHost.Trim());
        return list.Where(MeshTrust.IsValidHostPort).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> OrderCandidateHosts(IReadOnlyList<string> hosts, string? lastHost)
    {
        var lan = hosts.Where(PairingService.IsLanHost).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var wan = hosts.Where(h => !PairingService.IsLanHost(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (!string.IsNullOrWhiteSpace(lastHost))
        {
            if (lan.RemoveAll(h => h.Equals(lastHost, StringComparison.OrdinalIgnoreCase)) > 0)
                lan.Insert(0, lastHost);
            else if (wan.RemoveAll(h => h.Equals(lastHost, StringComparison.OrdinalIgnoreCase)) > 0)
                wan.Insert(0, lastHost);
        }
        return [.. lan, .. wan];
    }

    private static async Task<(HttpStatusCode Status, TResp? Body)> PostJsonAsync<TReq, TResp>(
        HttpClient client,
        string url,
        TReq body,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TReq> reqType,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResp> respType,
        string bearerToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body, reqType),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return (response.StatusCode, default);
        var parsed = await response.Content.ReadFromJsonAsync(respType, cancellationToken);
        return (response.StatusCode, parsed);
    }

    private static HttpClient CreatePinnedClient(string fingerprint, TimeSpan timeout)
    {
        var handler = TlsPinning.CreatePinnedHttpHandler(fingerprint, connectTimeout: TimeSpan.FromSeconds(5));
        handler.AutomaticDecompression = DecompressionMethods.All;
        handler.EnableMultipleHttp2Connections = true;
        return new HttpClient(handler)
        {
            Timeout = timeout,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
    }

    public sealed record ParsedPairingLink(string ServerName, IReadOnlyList<string> Hosts, string Fingerprint, string Code);

    public static ParsedPairingLink ParsePairingUri(string raw)
    {
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)
            || !uri.Scheme.Equals("jeekphoto", StringComparison.OrdinalIgnoreCase)
            || !uri.Host.Equals("pair", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("配对链接格式无效，需要以 jeekphoto://pair 开头。");
        }
        var query = HttpUtility.ParseQueryString(uri.Query);
        var hosts = (query["h"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(MeshTrust.IsValidHostPort)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var fp = (query["fp"] ?? "").Trim();
        var code = (query["c"] ?? "").Trim();
        var name = (query["n"] ?? "").Trim();
        if (hosts.Count == 0 || !MeshTrust.IsValidHex64(fp) || code.Length == 0)
            throw new InvalidOperationException("配对链接缺少有效地址、证书指纹或配对码。");
        return new ParsedPairingLink(name.Length > 0 ? name : hosts[0], hosts, fp.ToUpperInvariant(), code);
    }

    private void SaveJournalLocked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
        SharedDataFile.WriteAllTextAtomic(
            _journalPath,
            JsonSerializer.Serialize(_journal, CoreJsonContext.Default.MeshJournalData));
    }

    private static MeshJournalData LoadJournal(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllText(path), CoreJsonContext.Default.MeshJournalData) ?? new MeshJournalData()
                : new MeshJournalData();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new MeshJournalData();
        }
    }
}
