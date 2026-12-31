using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Dapper;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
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

internal sealed class MeshPeerSyncCursor
{
    public string PushScope { get; set; } = "";
    public string PullScope { get; set; } = "";
    public long JournalPushFavoritesMs { get; set; }
    public long JournalPushPeopleMs { get; set; }
    public long JournalPullFavoritesMs { get; set; }
    public long JournalPullPeopleMs { get; set; }
    public long PushFacesTs { get; set; }
    public string PushFacesKey { get; set; } = "";
    public long PushVectorsTs { get; set; }
    public string PushVectorsKey { get; set; } = "";
    public long PushMetaTs { get; set; }
    public string PushMetaKey { get; set; } = "";
    public long PushSeedFacesTs { get; set; }
    public string PushSeedPathsHash { get; set; } = "";
    public long PullFacesTs { get; set; }
    public string PullFacesKey { get; set; } = "";
    public long PullVectorsTs { get; set; }
    public string PullVectorsKey { get; set; } = "";
    public long PullMetaTs { get; set; }
    public string PullMetaKey { get; set; } = "";
    public long PullSeedFacesTs { get; set; }
    public string PullSeedPathsHash { get; set; } = "";
}

internal sealed class MeshSyncCursorsData
{
    public Dictionary<string, MeshPeerSyncCursor> Peers { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class MeshRootBaselineEntry
{
    public string RelativePath { get; set; } = "";
    public long Size { get; set; }
    public long LocalLastModifiedMs { get; set; }
    public long RemoteLastModifiedMs { get; set; }
}

internal sealed class MeshPeerRootBaseline
{
    public string LocalDirectoryKey { get; set; } = "";
    public string RemoteDirectoryKey { get; set; } = "";
    public List<MeshRootBaselineEntry> Entries { get; set; } = [];
}

internal sealed class MeshRootSyncBaselinesData
{
    public Dictionary<string, MeshPeerRootBaseline> Peers { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class MeshPhoneFolderBaseline
{
    public string PhoneDeviceId { get; set; } = "";
    public SyncCategory Category { get; set; }
    public string LocalDirectoryKey { get; set; } = "";
    public string RemoteDirectoryKey { get; set; } = "";
    public List<MeshRootBaselineEntry> Entries { get; set; } = [];
}

internal sealed class MeshPeerPhoneBaselines
{
    public Dictionary<string, MeshPhoneFolderBaseline> Folders { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class MeshPhoneSyncBaselinesData
{
    public Dictionary<string, MeshPeerPhoneBaselines> Peers { get; set; } = new(StringComparer.Ordinal);
}

public enum MeshSyncRole
{
    /// <summary>This PC initiated the mesh sync connection to the peer PC.</summary>
    Initiator,
    /// <summary>The peer PC connected to this PC's MeshApi.</summary>
    Responder,
}

public sealed class MeshActiveSyncStatus
{
    public string PeerId { get; init; } = "";
    public string PeerName { get; init; } = "";
    public MeshSyncRole Role { get; init; }
    /// <summary>Transfer direction from this local PC's perspective (Upload = sending to peer; Download = receiving from peer).</summary>
    public SyncTransferDirection Direction { get; init; }
    /// <summary>Logical sync area: "mesh", "database", "root", or "phone".</summary>
    public string Scope { get; init; } = "";
    /// <summary>Phase key: "connecting", "comparing", "database", "root", or "phone".</summary>
    public string Phase { get; init; } = "";
    public string CurrentFile { get; init; } = "";
    public int Done { get; init; }
    public int Total { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// Peer-to-peer mesh coordinator for JeekPhoto PC servers:
/// - Handles outbound pairing with other JeekPhoto PCs (merging meshes without sync groups).
/// - Handles zero-re-pair transitive auto-authentication via POST /api/v1/mesh/challenge + /api/v1/mesh/auth
///   using JeekTools.Sync.MeshTrust (service = "jeekphoto").
/// - Runs peer directory + revocation gossip across mesh peers.
/// - Automatically syncs database records (Favorites, People, Faces/Clusters, Content Vectors, Media Metadata)
///   across all connected desktop peers regardless of which photo directories each machine holds.
/// - Bidirectionally syncs PhotoRoot files when both desktop peers have PhotoRoot configured, strictly
///   excluding any phone photo/screenshot directories nested inside PhotoRoot.
/// </summary>
public sealed class MeshSyncService : IDisposable
{
    public const string ServiceName = "jeekphoto";
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(MeshSyncService));

    private sealed class MeshRevokedException(string message) : InvalidOperationException(message);

    private readonly PhotoServer _server;
    private readonly string _journalPath;
    private readonly string _cursorsPath;
    private readonly string _rootBaselinesPath;
    private readonly string _phoneBaselinesPath;
    private readonly Lock _journalGate = new();
    private readonly Lock _cursorsGate = new();
    private readonly Lock _baselinesGate = new();
    private readonly Lock _phoneBaselinesGate = new();
    private readonly Lock _loopGate = new();
    private readonly Lock _selfEntryGate = new();
    private readonly Lock _dbRefreshGate = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly MeshJournalData _journal;
    private readonly MeshSyncCursorsData _cursors;
    private readonly MeshRootSyncBaselinesData _rootBaselines;
    private readonly MeshPhoneSyncBaselinesData _phoneBaselines;
    private string _selfEntrySignature = "";
    private long _selfUpdatedAtMs;
    private DateTimeOffset _lastDbRefreshUtc = DateTimeOffset.MinValue;
    private CancellationTokenSource? _loopCts;
    private Task _loopTask = Task.CompletedTask;
    private CancellationTokenSource? _gossipDebounceCts;
    private CancellationTokenSource? _syncDebounceCts;
    private volatile bool _disposed;
    private readonly AsyncLocal<bool> _suppressStoreEvents = new();
    private readonly AsyncLocal<bool> _suppressDeviceEvents = new();
    private readonly ConcurrentDictionary<string, MeshActiveSyncEntry> _activeInitiatorSyncs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PassivePeerActivity> _activeResponderSyncs = new(StringComparer.Ordinal);

    internal TimeSpan PassiveGraceWindow { get; set; } = TimeSpan.FromSeconds(2.5);
    internal TimeSpan ActiveStaleTimeout { get; set; } = TimeSpan.FromMinutes(2);
    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    private sealed class MeshActiveSyncEntry
    {
        public readonly Lock Gate = new();
        public string PeerId = "";
        public string PeerName = "";
        public SyncTransferDirection Direction;
        public string Scope = "";
        public string Phase = "";
        public string CurrentFile = "";
        public int Done;
        public int Total;
        public DateTimeOffset StartedAt;
        public DateTimeOffset UpdatedAt;
    }

    private sealed class PassivePeerActivity
    {
        public readonly Lock Gate = new();
        public string PeerId = "";
        public string PeerName = "";
        public int InFlightCount;
        public SyncTransferDirection Direction;
        public string Scope = "";
        public string Phase = "";
        public string CurrentFile = "";
        public DateTimeOffset StartedAt;
        public DateTimeOffset UpdatedAt;
        public DateTimeOffset LastCompletedAt;
        public long CleanupVersion;
    }

    private sealed class PassiveSyncScope(MeshSyncService owner, string peerId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.EndPassiveSync(peerId);
        }
    }

    private sealed class InitiatorSyncScope(MeshSyncService owner, string peerId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.EndInitiatorSync(peerId);
        }
    }

#if DEBUG
    private readonly Lock _simGate = new();
    private IReadOnlyList<MeshActiveSyncStatus>? _simulatedActiveSyncs;
    private DateTimeOffset _simulatedUntil;

    public void SetSimulatedActiveSyncs(IReadOnlyList<MeshActiveSyncStatus> statuses, TimeSpan duration)
    {
        var clamped = duration <= TimeSpan.Zero ? TimeSpan.FromSeconds(15)
            : duration > TimeSpan.FromSeconds(120) ? TimeSpan.FromSeconds(120)
            : duration;
        lock (_simGate)
        {
            _simulatedActiveSyncs = statuses.ToList();
            _simulatedUntil = UtcNow() + clamped;
        }
        NotifyChanged();
    }

    public void ClearSimulatedActiveSyncs()
    {
        bool had;
        lock (_simGate)
        {
            had = _simulatedActiveSyncs is not null;
            _simulatedActiveSyncs = null;
            _simulatedUntil = default;
        }
        if (had)
            NotifyChanged();
    }

    private IReadOnlyList<MeshActiveSyncStatus>? GetActiveSimulation(DateTimeOffset now)
    {
        lock (_simGate)
        {
            if (_simulatedActiveSyncs is null)
                return null;
            if (now > _simulatedUntil)
            {
                _simulatedActiveSyncs = null;
                _simulatedUntil = default;
                return null;
            }
            return _simulatedActiveSyncs;
        }
    }
#endif

    private void NotifyChanged()
    {
        if (!_disposed)
            Changed?.Invoke();
    }

    /// <summary>Returns all currently active PC-to-PC mesh sync sessions (both initiated by this PC and incoming via MeshApi).</summary>
    public IReadOnlyList<MeshActiveSyncStatus> GetActiveSyncs()
    {
        var now = UtcNow();
        var list = new List<MeshActiveSyncStatus>();

#if DEBUG
        if (GetActiveSimulation(now) is { Count: > 0 } simulated)
        {
            foreach (var s in simulated)
            {
                list.Add(new MeshActiveSyncStatus
                {
                    PeerId = s.PeerId,
                    PeerName = s.PeerName,
                    Role = s.Role,
                    Direction = s.Direction,
                    Scope = s.Scope,
                    Phase = s.Phase,
                    CurrentFile = s.CurrentFile,
                    Done = s.Done,
                    Total = s.Total,
                    StartedAt = s.StartedAt == default ? now : s.StartedAt,
                    UpdatedAt = now,
                });
            }
        }
#endif

        foreach (var kv in _activeInitiatorSyncs)
        {
            var entry = kv.Value;
            MeshActiveSyncStatus? snapshot = null;
            lock (entry.Gate)
            {
                if ((now - entry.UpdatedAt) <= ActiveStaleTimeout)
                {
                    snapshot = new MeshActiveSyncStatus
                    {
                        PeerId = entry.PeerId,
                        PeerName = entry.PeerName,
                        Role = MeshSyncRole.Initiator,
                        Direction = entry.Direction,
                        Scope = entry.Scope,
                        Phase = entry.Phase,
                        CurrentFile = entry.CurrentFile,
                        Done = entry.Done,
                        Total = entry.Total,
                        StartedAt = entry.StartedAt,
                        UpdatedAt = entry.UpdatedAt,
                    };
                }
            }
            if (snapshot is not null)
                list.Add(snapshot);
        }

        foreach (var kv in _activeResponderSyncs)
        {
            var entry = kv.Value;
            MeshActiveSyncStatus? snapshot = null;
            var expired = false;
            lock (entry.Gate)
            {
                var stale = (now - entry.UpdatedAt) > ActiveStaleTimeout;
                var graceExpired = entry.InFlightCount == 0 && (now - entry.LastCompletedAt) > PassiveGraceWindow;
                if (stale || graceExpired)
                {
                    expired = true;
                }
                else
                {
                    snapshot = new MeshActiveSyncStatus
                    {
                        PeerId = entry.PeerId,
                        PeerName = entry.PeerName,
                        Role = MeshSyncRole.Responder,
                        Direction = entry.Direction,
                        Scope = entry.Scope,
                        Phase = entry.Phase,
                        CurrentFile = entry.CurrentFile,
                        Done = 0,
                        Total = 0,
                        StartedAt = entry.StartedAt,
                        UpdatedAt = entry.UpdatedAt,
                    };
                }
            }

            if (expired)
                _activeResponderSyncs.TryRemove(kv.Key, out _);
            else if (snapshot is not null)
                list.Add(snapshot);
        }

        return list.OrderBy(s => s.StartedAt).ThenBy(s => s.PeerName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal IDisposable BeginInitiatorSyncScope(
        string peerId,
        string peerName,
        SyncTransferDirection direction,
        string scope,
        string phase,
        string currentFile = "",
        int done = 0,
        int total = 0)
    {
        BeginInitiatorSync(peerId, peerName, direction, scope, phase, currentFile, done, total);
        return new InitiatorSyncScope(this, peerId);
    }

    private void BeginInitiatorSync(
        string peerId,
        string peerName,
        SyncTransferDirection direction = SyncTransferDirection.None,
        string scope = "mesh",
        string phase = "connecting",
        string currentFile = "",
        int done = 0,
        int total = 0)
    {
        var now = UtcNow();
        var entry = _activeInitiatorSyncs.GetOrAdd(peerId, _ => new MeshActiveSyncEntry());
        lock (entry.Gate)
        {
            entry.PeerId = peerId;
            entry.PeerName = string.IsNullOrWhiteSpace(peerName) ? peerId : peerName;
            entry.Direction = direction;
            entry.Scope = scope;
            entry.Phase = phase;
            entry.CurrentFile = currentFile;
            entry.Done = done;
            entry.Total = total;
            entry.StartedAt = now;
            entry.UpdatedAt = now;
        }
        NotifyChanged();
    }

    internal void UpdateInitiatorSync(
        string peerId,
        SyncTransferDirection direction,
        string scope,
        string phase,
        string currentFile = "",
        int done = 0,
        int total = 0)
    {
        if (!_activeInitiatorSyncs.TryGetValue(peerId, out var entry))
            return;
        var now = UtcNow();
        lock (entry.Gate)
        {
            entry.Direction = direction;
            entry.Scope = scope;
            entry.Phase = phase;
            entry.CurrentFile = currentFile;
            entry.Done = done;
            entry.Total = total;
            entry.UpdatedAt = now;
        }
        NotifyChanged();
    }

    private void EndInitiatorSync(string peerId)
    {
        if (_activeInitiatorSyncs.TryRemove(peerId, out _))
            NotifyChanged();
    }

    /// <summary>
    /// Tracks an incoming peer desktop sync operation handled by MeshApi from the local PC's perspective:
    /// Upload = peer is pulling/downloading data from this PC; Download = peer is pushing/uploading data to this PC.
    /// Automatically expires after <see cref="PassiveGraceWindow"/> once all in-flight requests complete.
    /// </summary>
    public IDisposable BeginPassiveSync(
        PairedDevice peerDevice,
        SyncTransferDirection localDirection,
        string scope,
        string phase,
        string currentFile = "")
    {
        var now = UtcNow();
        var peerName = _server.Mesh.GetPeer(peerDevice.Id)?.Name;
        if (string.IsNullOrWhiteSpace(peerName))
            peerName = string.IsNullOrWhiteSpace(peerDevice.Name) ? peerDevice.Id : peerDevice.Name;

        var entry = _activeResponderSyncs.GetOrAdd(peerDevice.Id, _ => new PassivePeerActivity
        {
            PeerId = peerDevice.Id,
            PeerName = peerName,
            StartedAt = now,
        });

        lock (entry.Gate)
        {
            if (entry.InFlightCount == 0 && (now - entry.LastCompletedAt) > PassiveGraceWindow)
                entry.StartedAt = now;
            entry.PeerId = peerDevice.Id;
            entry.PeerName = peerName;
            entry.InFlightCount++;
            entry.CleanupVersion++;
            if (localDirection != SyncTransferDirection.None || entry.InFlightCount == 1)
                entry.Direction = localDirection;
            entry.Scope = scope;
            entry.Phase = phase;
            if (!string.IsNullOrEmpty(currentFile) || localDirection == SyncTransferDirection.None)
                entry.CurrentFile = currentFile;
            entry.UpdatedAt = now;
        }

        NotifyChanged();
        return new PassiveSyncScope(this, peerDevice.Id);
    }

    private void EndPassiveSync(string peerId)
    {
        if (!_activeResponderSyncs.TryGetValue(peerId, out var entry))
            return;

        long cleanupVersion = 0;
        var shouldScheduleCleanup = false;
        var grace = PassiveGraceWindow;
        var now = UtcNow();

        lock (entry.Gate)
        {
            if (entry.InFlightCount > 0)
                entry.InFlightCount--;
            entry.UpdatedAt = now;
            entry.LastCompletedAt = now;
            if (entry.InFlightCount == 0)
            {
                if (grace <= TimeSpan.Zero)
                {
                    _activeResponderSyncs.TryRemove(peerId, out _);
                }
                else
                {
                    cleanupVersion = ++entry.CleanupVersion;
                    shouldScheduleCleanup = true;
                }
            }
        }

        NotifyChanged();

        if (shouldScheduleCleanup && !_disposed)
        {
            var delay = grace + TimeSpan.FromMilliseconds(150);
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay, _disposeCts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (!_activeResponderSyncs.TryGetValue(peerId, out var current) || !ReferenceEquals(current, entry))
                    return;

                var removed = false;
                lock (entry.Gate)
                {
                    if (entry.InFlightCount == 0 && entry.CleanupVersion == cleanupVersion)
                        removed = _activeResponderSyncs.TryRemove(peerId, out _);
                }
                if (removed)
                    NotifyChanged();
            });
        }
    }

    public MeshSyncService(PhotoServer server, string journalPath, string? rootBaselinesPath = null, string? phoneBaselinesPath = null)
    {
        _server = server;
        _journalPath = journalPath;
        var journalDir = Path.GetDirectoryName(Path.GetFullPath(journalPath))!;
        _cursorsPath = Path.Combine(journalDir, "MeshSyncCursors.json");
        _rootBaselinesPath = rootBaselinesPath ?? Path.Combine(journalDir, "MeshRootBaselines.json");
        _phoneBaselinesPath = phoneBaselinesPath ?? Path.Combine(journalDir, "MeshPhoneBaselines.json");
        Challenges = new MeshChallengeStore();
        _journal = LoadJournal(journalPath);
        _cursors = LoadCursors(_cursorsPath);
        _rootBaselines = LoadRootBaselines(_rootBaselinesPath);
        _phoneBaselines = LoadPhoneBaselines(_phoneBaselinesPath);
        SeedJournalFromStoresLocked();
        SaveJournalLocked();
        SyncLocalDevicesIntoDirectory();

        _server.Favorites.FavoriteChanged += OnLocalFavoriteChanged;
        _server.PeopleStore.Changed += OnLocalPeopleChanged;
        _server.Devices.Changed += OnLocalDevicesChanged;
        _server.SettingsChanged += OnLocalSettingsChanged;
        _server.RootSync.DirectoryChanged += OnLocalRootDirectoryChanged;
        _server.Sync.DirectoryChanged += OnLocalPhoneDirectoryChanged;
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
                var first = true;
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(first ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(60), token);
                        first = false;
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
        Task loopTask;
        CancellationTokenSource? cts;
        CancellationTokenSource? debounceCts;
        CancellationTokenSource? syncDebounceCts;
        lock (_loopGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            cts = _loopCts;
            _loopCts = null;
            loopTask = _loopTask;
            debounceCts = _gossipDebounceCts;
            _gossipDebounceCts = null;
            syncDebounceCts = _syncDebounceCts;
            _syncDebounceCts = null;
        }

        _disposeCts.Cancel();
        cts?.Cancel();
        debounceCts?.Cancel();
        debounceCts?.Dispose();
        syncDebounceCts?.Cancel();
        syncDebounceCts?.Dispose();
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
        _disposeCts.Dispose();
        _server.Favorites.FavoriteChanged -= OnLocalFavoriteChanged;
        _server.PeopleStore.Changed -= OnLocalPeopleChanged;
        _server.Devices.Changed -= OnLocalDevicesChanged;
        _server.SettingsChanged -= OnLocalSettingsChanged;
        _server.RootSync.DirectoryChanged -= OnLocalRootDirectoryChanged;
        _server.Sync.DirectoryChanged -= OnLocalPhoneDirectoryChanged;
        if (stopped)
            _syncGate.Dispose();
    }

    private void ReleaseSyncGate()
    {
        try
        {
            _syncGate.Release();
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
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

        var workToken = _disposeCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), token);
                await GossipAllPeersAsync(waitIfBusy: false, workToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Event-driven mesh gossip failed");
            }
        }, CancellationToken.None);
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
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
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
            ReleaseSyncGate();
        }
    }

    public MeshPeerDto BuildSelfEntry()
    {
        var addresses = _server.GetAddresses();
        var lanHosts = addresses.LanHosts.ToList();
        if (lanHosts.Count == 0 && _server.Port > 0)
            lanHosts.Add($"127.0.0.1:{_server.Port}");

        var deviceId = _server.Mesh.DeviceId;
        var serverName = _server.Settings.ServerName;
        var fingerprint = _server.CertificateFingerprint;
        var publicHost = addresses.PublicHost;
        var signature = $"{deviceId}|{serverName}|{fingerprint}|{string.Join(",", lanHosts)}|{publicHost ?? ""}";
        long updatedAtMs;
        lock (_selfEntryGate)
        {
            if (!string.Equals(_selfEntrySignature, signature, StringComparison.Ordinal) || _selfUpdatedAtMs <= 0)
            {
                _selfEntrySignature = signature;
                _selfUpdatedAtMs = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _selfUpdatedAtMs + 1);
            }
            updatedAtMs = _selfUpdatedAtMs;
        }

        return new MeshPeerDto(
            DeviceId: deviceId,
            Name: serverName,
            Platform: "windows",
            Role: "server",
            Fingerprint: fingerprint,
            LanHosts: lanHosts,
            PublicHost: publicHost,
            UpdatedAtMs: updatedAtMs);
    }

    /// <summary>
    /// Schedules a debounced background full sync (database + PhotoRoot) to all connected desktop peers.
    /// </summary>
    public void ScheduleBackgroundSync()
    {
        if (_disposed || !_server.IsRunning)
            return;
        CancellationToken token;
        lock (_loopGate)
        {
            if (_disposed)
                return;
            _syncDebounceCts?.Cancel();
            _syncDebounceCts?.Dispose();
            _syncDebounceCts = new CancellationTokenSource();
            token = _syncDebounceCts.Token;
        }

        var workToken = _disposeCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1500), token);
                await SyncAllPeersAsync(waitIfBusy: false, workToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Event-driven mesh sync failed");
            }
        }, CancellationToken.None);
    }

    public void OnLocalFacesChanged()
    {
        if (_suppressStoreEvents.Value || _disposed)
            return;
        ScheduleBackgroundSync();
    }

    private void OnLocalRootDirectoryChanged(SyncDirectoryChange change)
    {
        if (!ShouldScheduleSyncForDirectoryChange(change))
            return;
        ScheduleBackgroundSync();
    }

    private void OnLocalPhoneDirectoryChanged(SyncDirectoryChange change)
    {
        if (!_server.Settings.PhoneSyncEnabled)
            return;
        if (!ShouldScheduleSyncForDirectoryChange(change))
            return;
        ScheduleBackgroundSync();
    }

    internal bool ShouldScheduleSyncForDirectoryChange(SyncDirectoryChange change)
    {
        if (_disposed)
            return false;

        var origin = change.OriginDeviceId;
        if (string.IsNullOrWhiteSpace(origin))
            return true;

        // Ignore changes written locally by this desktop's own MeshSyncService sync cycle.
        if (string.Equals(origin, _server.Mesh.DeviceId, StringComparison.Ordinal))
            return false;

        // If the change arrived from a remote desktop peer, only re-sync when there is at least one
        // other desktop peer to forward it to (prevents 2-PC ping-pong while preserving 3-PC relay).
        var peers = _server.Mesh.ListPeers();
        if (peers.Any(p => string.Equals(p.DeviceId, origin, StringComparison.Ordinal)))
            return peers.Count > 1;

        return true;
    }

    /// <summary>
    /// Pairs this JeekPhoto PC server with another JeekPhoto PC server using its jeekphoto://pair?... link.
    /// Joins/merges the shared mesh, stores the remote PC as a direct peer, gossips peer directories,
    /// and runs an initial database + PhotoRoot sync.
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
        var attempts = new List<HostAttempt>();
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
                {
                    var detail = ErrorDiagnostics.ExtractHttpErrorDetail(await response.Content.ReadAsStringAsync(cancellationToken));
                    throw new InvalidOperationException(ErrorDiagnostics.Format(
                        summary: "配对码已失效或已被使用，请在对方电脑上重新生成。",
                        operation: "电脑互联配对 (POST /api/v1/pair)",
                        target: link.ServerName,
                        host: host,
                        extra: [("响应", detail is { Length: > 0 } ? $"HTTP 403: {detail}" : "HTTP 403")]));
                }
                if (!response.IsSuccessStatusCode)
                {
                    var detail = ErrorDiagnostics.ExtractHttpErrorDetail(await response.Content.ReadAsStringAsync(cancellationToken));
                    attempts.Add(new HostAttempt(host, null, detail is { Length: > 0 } ? $"HTTP {(int)response.StatusCode}: {detail}" : $"HTTP {(int)response.StatusCode}"));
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

                _server.Mesh.UpsertDirectPeer(peerDto, token: paired.Token, lastHost: host);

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
                attempts.Add(new HostAttempt(host, null, ErrorDiagnostics.DescribeException(ex)));
            }
        }

        if (pairedDeviceId is null)
            throw new InvalidOperationException(ErrorDiagnostics.Format(
                summary: $"连接不上对方电脑（{string.Join("、", link.Hosts)}）",
                operation: "电脑互联配对 (POST /api/v1/pair)",
                target: link.ServerName,
                attempts: attempts));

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

    private CancellationTokenSource? TryCreateWorkCancellationSource(CancellationToken cancellationToken)
    {
        if (_disposed)
            return null;
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    public async Task<(int SyncedPeers, int FailedPeers)> SyncAllPeersAsync(bool waitIfBusy = true, CancellationToken cancellationToken = default)
    {
        using var linkedCts = TryCreateWorkCancellationSource(cancellationToken);
        if (linkedCts is null)
            return (0, 0);
        var ct = linkedCts.Token;

        try
        {
            if (waitIfBusy)
                await _syncGate.WaitAsync(ct);
            else if (!await _syncGate.WaitAsync(0, ct))
                return (0, 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (cancellationToken.IsCancellationRequested)
                throw;
            return (0, 0);
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            return (0, 0);
        }

        try
        {
            var peers = _server.Mesh.ListPeers();
            var synced = 0;
            var failed = 0;
            foreach (var peer in peers)
            {
                if (ct.IsCancellationRequested)
                    break;
                try
                {
                    if (await SyncPeerCoreAsync(peer.DeviceId, gossipOnly: false, ct))
                        synced++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    failed++;
                    var formatted = ex.Message.Contains("时间：", StringComparison.Ordinal)
                        ? ex.Message
                        : ErrorDiagnostics.Format(
                            summary: $"与 {peer.Name} 同步失败",
                            operation: "电脑互联同步",
                            error: ex,
                            target: peer.Name,
                            host: peer.LastHost);
                    _server.Mesh.UpdatePeerSyncResult(peer.DeviceId, null, "", formatted);
                    Log.ZLogWarning(ex, $"Mesh sync failed for peer {peer.Name} ({peer.DeviceId})");
                }
            }
            if (!_disposed)
                Changed?.Invoke();
            return (synced, failed);
        }
        finally
        {
            ReleaseSyncGate();
        }
    }

    public async Task<bool> SyncPeerAsync(string peerDeviceId, bool waitIfBusy = true, CancellationToken cancellationToken = default)
    {
        using var linkedCts = TryCreateWorkCancellationSource(cancellationToken);
        if (linkedCts is null)
            return false;
        var ct = linkedCts.Token;

        try
        {
            if (waitIfBusy)
                await _syncGate.WaitAsync(ct);
            else if (!await _syncGate.WaitAsync(0, ct))
                return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            return false;
        }

        try
        {
            var result = await SyncPeerCoreAsync(peerDeviceId, gossipOnly: false, ct);
            if (!_disposed)
                Changed?.Invoke();
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            ReleaseSyncGate();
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

        // Connected/discovered mesh desktop peers participate in automatic sync without per-device toggles.
        var token = _server.Mesh.GetPeerToken(peerDeviceId);

        using var client = CreatePinnedClient(peer.Fingerprint, TimeSpan.FromSeconds(60));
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

        if (gossipOnly)
            return true;

        BeginInitiatorSync(peer.DeviceId, peer.Name, SyncTransferDirection.None, "mesh", "connecting");
        try
        {
            // 1. Automatic cross-desktop database sync (incremental, paginated, gzip-compressed).
            var (favChanges, peopleChanges, dbChanges, dbHost, dbToken) =
                await SyncDatabaseWithPeerAsync(client, peer, hosts, usedHost, currentToken, cancellationToken);

            // 2. Automatic PhotoRoot bidirectional file sync (only when both desktops have PhotoRoot configured;
            //    strictly excludes any phone sync directories nested under PhotoRoot).
            using var fileClient = CreatePinnedClient(peer.Fingerprint, TimeSpan.FromMinutes(10));
            var rootFileChanges = await SyncRootDirectoryWithPeerAsync(fileClient, peer, hosts, dbHost, dbToken, cancellationToken);

            // 3. Automatic shared phone directory bidirectional file sync (when both desktops sync the same
            //    phone's same directory, mapping to each desktop's own configured local folder).
            var phoneFileChanges = await SyncSharedPhoneDirectoriesWithPeerAsync(fileClient, peer, hosts, dbHost, dbToken, cancellationToken);

            var parts = new List<string>(5);
            if (favChanges > 0) parts.Add($"收藏 {favChanges}");
            if (peopleChanges > 0) parts.Add($"人物 {peopleChanges}");
            if (dbChanges > 0) parts.Add($"数据库 {dbChanges}");
            if (rootFileChanges > 0) parts.Add($"根目录文件 {rootFileChanges}");
            if (phoneFileChanges > 0) parts.Add($"手机目录文件 {phoneFileChanges}");
            var summary = parts.Count > 0 ? $"同步 {string.Join("、", parts)} 项" : "已是最新";
            _server.Mesh.UpdatePeerSyncResult(peerDeviceId, DateTimeOffset.Now, summary, error: null);
            return true;
        }
        finally
        {
            EndInitiatorSync(peer.DeviceId);
        }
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
        var attempts = new List<HostAttempt>();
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
                attempts.Add(new HostAttempt(host, null, $"HTTP {(int)status}"));
            }
            catch (MeshRevokedException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                attempts.Add(new HostAttempt(host, null, ErrorDiagnostics.DescribeException(ex)));
            }
        }

        throw new HttpRequestException(ErrorDiagnostics.Format(
            summary: $"无法连接互联电脑 {peer.Name}",
            operation: "电脑互联请求",
            target: peer.Name,
            attempts: attempts));
    }

    private async Task<(HttpStatusCode Status, T? Response, string Host, string Token)> SendWithMeshAuthRetryAllowNotFoundAsync<T>(
        HttpClient client,
        MeshPeerRecord peer,
        List<string> hosts,
        string? preferredHost,
        string token,
        Func<string, string, CancellationToken, Task<(HttpStatusCode Status, T? Body)>> call,
        CancellationToken cancellationToken)
    {
        var candidates = OrderCandidateHosts(hosts, preferredHost);
        var attempts = new List<HostAttempt>();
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

                if (status == HttpStatusCode.NotFound)
                    return (HttpStatusCode.NotFound, default, host, token);
                if (status is >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices && body is not null)
                    return (status, body, host, token);
                attempts.Add(new HostAttempt(host, null, $"HTTP {(int)status}"));
            }
            catch (MeshRevokedException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                attempts.Add(new HostAttempt(host, null, ErrorDiagnostics.DescribeException(ex)));
            }
        }

        throw new HttpRequestException(ErrorDiagnostics.Format(
            summary: $"无法连接互联电脑 {peer.Name}",
            operation: "电脑互联请求",
            target: peer.Name,
            attempts: attempts));
    }

    private async Task<(int FavChanges, int PeopleChanges, int DbChanges, string Host, string Token)> SyncDatabaseWithPeerAsync(
        HttpClient client,
        MeshPeerRecord peer,
        List<string> hosts,
        string preferredHost,
        string currentToken,
        CancellationToken cancellationToken)
    {
        var cursor = GetPeerCursorCopy(peer.DeviceId);
        UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.None, "database", "comparing");

        // 1. Exchange incremental Favorites + People journal and discover remote PhotoRoot status.
        MeshJournalSyncRequest journalReq;
        long localMaxFavMs;
        long localMaxPeopleMs;
        lock (_journalGate)
        {
            SeedJournalFromStoresLocked();
            localMaxFavMs = _journal.Favorites.Count > 0 ? _journal.Favorites.Max(f => f.UpdatedAtMs) : 0L;
            localMaxPeopleMs = _journal.People.Count > 0 ? _journal.People.Max(p => p.UpdatedAtMs) : 0L;
            var favDelta = _journal.Favorites.Where(f => f.UpdatedAtMs > cursor.JournalPushFavoritesMs).ToList();
            var peopleDelta = _journal.People.Where(p => p.UpdatedAtMs > cursor.JournalPushPeopleMs).ToList();
            journalReq = new MeshJournalSyncRequest(
                Favorites: favDelta,
                People: peopleDelta,
                PullFavoritesSinceMs: cursor.JournalPullFavoritesMs,
                PullPeopleSinceMs: cursor.JournalPullPeopleMs);
        }

        var (journalStatus, journalResp, activeHost, activeToken) = await SendWithMeshAuthRetryAllowNotFoundAsync(
            client, peer, hosts, preferredHost, currentToken,
            (h, tok, ct) => PostGzipJsonAsync(client, $"https://{h}/api/v1/mesh/sync/journal", journalReq,
                ApiJsonContext.Default.MeshJournalSyncRequest, ApiJsonContext.Default.MeshJournalSyncResponse, tok, ct),
            cancellationToken);

        if (journalStatus == HttpStatusCode.NotFound || journalResp is null)
        {
            // Fallback for older peers that only expose monolithic POST /api/v1/mesh/sync (uncompressed JSON, 64 MB cap).
            if (_server.Content is { IndexedCount: > 2000 } || _server.People is { FaceCount: > 2000 })
                throw new InvalidOperationException("对端版本过旧，不支持增量分页数据库同步，请先更新对端 JeekPhoto。");

            var localState = BuildLocalMetadataState();
            var (remoteMerged, fallbackHost, fallbackToken) = await SendWithMeshAuthRetryAsync(
                client, peer, hosts, activeHost, activeToken,
                (h, tok, ct) => PostJsonAsync(client, $"https://{h}/api/v1/mesh/sync", localState,
                    ApiJsonContext.Default.MeshMetadataState, ApiJsonContext.Default.MeshMetadataState, tok, ct),
                cancellationToken);
            var (legacyFav, legacyPeople, legacyDb) = MergeRemoteMetadataState(remoteMerged);
            return (legacyFav, legacyPeople, legacyDb, fallbackHost, fallbackToken);
        }

        var (favChanges, peopleChanges) = MergeJournalDelta(journalResp.Favorites, journalResp.People);
        cursor.JournalPushFavoritesMs = Math.Max(cursor.JournalPushFavoritesMs, localMaxFavMs);
        cursor.JournalPushPeopleMs = Math.Max(cursor.JournalPushPeopleMs, localMaxPeopleMs);
        cursor.JournalPullFavoritesMs = Math.Max(cursor.JournalPullFavoritesMs, journalResp.MaxFavoriteUpdatedAtMs);
        cursor.JournalPullPeopleMs = Math.Max(cursor.JournalPullPeopleMs, journalResp.MaxPersonUpdatedAtMs);

        var pushPhoneOnly = !journalResp.PhotoRootConfigured;
        var pullPhoneOnly = !_server.IsPhotoRootConfigured;
        var nextPushScope = pushPhoneOnly ? "phone" : "all";
        var nextPullScope = pullPhoneOnly ? "phone" : "all";

        // If a previously rootless peer enabled PhotoRoot, reset cursors so PhotoRoot records backfill cleanly.
        if (string.Equals(cursor.PushScope, "phone", StringComparison.Ordinal) && !pushPhoneOnly)
        {
            cursor.PushFacesTs = 0;
            cursor.PushFacesKey = "";
            cursor.PushVectorsTs = 0;
            cursor.PushVectorsKey = "";
            cursor.PushMetaTs = 0;
            cursor.PushMetaKey = "";
        }
        if (string.Equals(cursor.PullScope, "phone", StringComparison.Ordinal) && !pullPhoneOnly)
        {
            cursor.PullFacesTs = 0;
            cursor.PullFacesKey = "";
            cursor.PullVectorsTs = 0;
            cursor.PullVectorsKey = "";
            cursor.PullMetaTs = 0;
            cursor.PullMetaKey = "";
        }
        cursor.PushScope = nextPushScope;
        cursor.PullScope = nextPullScope;
        SavePeerCursor(peer.DeviceId, cursor);

        // 2. Refresh local mesh_* tables once before paginated push/pull.
        RefreshLocalMeshDbTables(force: true);

        const int PageLimit = 200;
        const int PageMaxBytes = 1_000_000;
        var pushedAny = false;
        var dbChanges = 0;

        // 3. Paginated push: Faces -> ContentVectors -> (MediaMeta if peer has PhotoRoot, else People root seed faces).
        var pushedRecords = 0;
        if (_server.People is { } peopleSvc)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (items, lastTs, lastKey, hasMore) = peopleSvc.ExportSyncedFaceRecordsPage(
                    cursor.PushFacesTs, cursor.PushFacesKey, PageLimit, pushPhoneOnly, PageMaxBytes);
                if (items.Count == 0)
                    break;

                UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Upload, "database", "database", done: pushedRecords);
                var (_, h, tok) = await SendWithMeshAuthRetryAsync(
                    client, peer, hosts, activeHost, activeToken,
                    (host, t, ct) => PostGzipJsonAsync(client, $"https://{host}/api/v1/mesh/sync/db/push",
                        new MeshDbSyncBatchRequest(FaceRecords: items, FinalizeApply: false),
                        ApiJsonContext.Default.MeshDbSyncBatchRequest, ApiJsonContext.Default.MeshDbSyncBatchResponse, t, ct),
                    cancellationToken);
                activeHost = h;
                activeToken = tok;
                pushedAny = true;
                pushedRecords += items.Count;
                cursor.PushFacesTs = lastTs;
                cursor.PushFacesKey = lastKey;
                SavePeerCursor(peer.DeviceId, cursor);
                if (!hasMore)
                    break;
            }

            // Rootless peers also need People.json root seed face records (capped per person) so remote seed matching works.
            if (pushPhoneOnly)
            {
                var seedKeys = GetPeopleRootSeedMediaKeys();
                var seedHash = HashMediaKeys(seedKeys);
                if (!string.Equals(cursor.PushSeedPathsHash, seedHash, StringComparison.Ordinal))
                {
                    cursor.PushSeedFacesTs = 0;
                    cursor.PushSeedPathsHash = seedHash;
                }
                if (seedKeys.Count > 0)
                {
                    var (seedItems, maxSeedTs) = peopleSvc.ExportSyncedFaceRecordsByKeys(seedKeys, cursor.PushSeedFacesTs);
                    foreach (var chunk in ChunkByApproxSize(seedItems, PageLimit, PageMaxBytes, r => r.MediaKey.Length + r.Faces.Count * 1500 + 96))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Upload, "database", "database", done: pushedRecords);
                        var (_, h, tok) = await SendWithMeshAuthRetryAsync(
                            client, peer, hosts, activeHost, activeToken,
                            (host, t, ct) => PostGzipJsonAsync(client, $"https://{host}/api/v1/mesh/sync/db/push",
                                new MeshDbSyncBatchRequest(FaceRecords: chunk, FinalizeApply: false),
                                ApiJsonContext.Default.MeshDbSyncBatchRequest, ApiJsonContext.Default.MeshDbSyncBatchResponse, t, ct),
                            cancellationToken);
                        activeHost = h;
                        activeToken = tok;
                        pushedAny = true;
                        pushedRecords += chunk.Count;
                    }
                    cursor.PushSeedFacesTs = Math.Max(cursor.PushSeedFacesTs, maxSeedTs);
                    SavePeerCursor(peer.DeviceId, cursor);
                }
            }
        }

        if (_server.Content is { } contentSvc)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (items, lastTs, lastKey, hasMore) = contentSvc.ExportSyncedContentVectorsPage(
                    cursor.PushVectorsTs, cursor.PushVectorsKey, PageLimit, pushPhoneOnly, PageMaxBytes);
                if (items.Count == 0)
                    break;

                UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Upload, "database", "database", done: pushedRecords);
                var (_, h, tok) = await SendWithMeshAuthRetryAsync(
                    client, peer, hosts, activeHost, activeToken,
                    (host, t, ct) => PostGzipJsonAsync(client, $"https://{host}/api/v1/mesh/sync/db/push",
                        new MeshDbSyncBatchRequest(ContentVectors: items, FinalizeApply: false),
                        ApiJsonContext.Default.MeshDbSyncBatchRequest, ApiJsonContext.Default.MeshDbSyncBatchResponse, t, ct),
                    cancellationToken);
                activeHost = h;
                activeToken = tok;
                pushedAny = true;
                pushedRecords += items.Count;
                cursor.PushVectorsTs = lastTs;
                cursor.PushVectorsKey = lastKey;
                SavePeerCursor(peer.DeviceId, cursor);
                if (!hasMore)
                    break;
            }
        }

        if (!pushPhoneOnly)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (items, lastTs, lastKey, hasMore) = ExportLocalMediaMetaPage(
                    cursor.PushMetaTs, cursor.PushMetaKey, PageLimit * 4, PageMaxBytes);
                if (items.Count == 0)
                    break;

                UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Upload, "database", "database", done: pushedRecords);
                var (_, h, tok) = await SendWithMeshAuthRetryAsync(
                    client, peer, hosts, activeHost, activeToken,
                    (host, t, ct) => PostGzipJsonAsync(client, $"https://{host}/api/v1/mesh/sync/db/push",
                        new MeshDbSyncBatchRequest(MediaMeta: items, FinalizeApply: false),
                        ApiJsonContext.Default.MeshDbSyncBatchRequest, ApiJsonContext.Default.MeshDbSyncBatchResponse, t, ct),
                    cancellationToken);
                activeHost = h;
                activeToken = tok;
                pushedAny = true;
                pushedRecords += items.Count;
                cursor.PushMetaTs = lastTs;
                cursor.PushMetaKey = lastKey;
                SavePeerCursor(peer.DeviceId, cursor);
                if (!hasMore)
                    break;
            }
        }

        // Trigger a single deferred ApplySynced* pass on the remote server once all pushed pages have landed.
        if (pushedAny)
        {
            var (_, h, tok) = await SendWithMeshAuthRetryAsync(
                client, peer, hosts, activeHost, activeToken,
                (host, t, ct) => PostGzipJsonAsync(client, $"https://{host}/api/v1/mesh/sync/db/push",
                    new MeshDbSyncBatchRequest(FinalizeApply: true),
                    ApiJsonContext.Default.MeshDbSyncBatchRequest, ApiJsonContext.Default.MeshDbSyncBatchResponse, t, ct),
                cancellationToken);
            activeHost = h;
            activeToken = tok;
        }

        // 4. Paginated pull: Faces -> ContentVectors -> (MediaMeta if local has PhotoRoot, else People root seed faces).
        var pulledFaceChanges = 0;
        var pulledVectorChanges = 0;
        var pulledRecords = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Download, "database", "database", done: pulledRecords);
            var (resp, h, tok) = await SendWithMeshAuthRetryAsync(
                client, peer, hosts, activeHost, activeToken,
                (host, t, ct) => PostGzipJsonAsync(client, $"https://{host}/api/v1/mesh/sync/db/pull",
                    new MeshDbSyncPullRequest("faces", cursor.PullFacesTs, cursor.PullFacesKey, PageLimit, pullPhoneOnly),
                    ApiJsonContext.Default.MeshDbSyncPullRequest, ApiJsonContext.Default.MeshDbSyncPullResponse, t, ct),
                cancellationToken);
            activeHost = h;
            activeToken = tok;

            if (resp.FaceRecords is { Count: > 0 } && _server.People is { } localPeople)
            {
                var c = localPeople.MergeSyncedFaceRecords(resp.FaceRecords, applyImmediately: false);
                pulledFaceChanges += c;
                dbChanges += c;
                pulledRecords += resp.FaceRecords.Count;
            }
            if (resp.FaceRecords is { Count: > 0 })
            {
                cursor.PullFacesTs = resp.LastUpdatedAtMs;
                cursor.PullFacesKey = resp.LastMediaKey;
                SavePeerCursor(peer.DeviceId, cursor);
            }
            if (!resp.HasMore || resp.FaceRecords is not { Count: > 0 })
                break;
        }

        if (pullPhoneOnly && _server.People is { } localPeopleForSeeds)
        {
            var seedKeys = GetPeopleRootSeedMediaKeys();
            var seedHash = HashMediaKeys(seedKeys);
            if (!string.Equals(cursor.PullSeedPathsHash, seedHash, StringComparison.Ordinal))
            {
                cursor.PullSeedFacesTs = 0;
                cursor.PullSeedPathsHash = seedHash;
            }
            if (seedKeys.Count > 0)
            {
                var maxSeedTs = cursor.PullSeedFacesTs;
                foreach (var keyChunk in seedKeys.Chunk(200))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Download, "database", "database", done: pulledRecords);
                    var (resp, h, tok) = await SendWithMeshAuthRetryAsync(
                        client, peer, hosts, activeHost, activeToken,
                        (host, t, ct) => PostGzipJsonAsync(client, $"https://{host}/api/v1/mesh/sync/db/seeds",
                            new MeshSeedFacesPullRequest(keyChunk, cursor.PullSeedFacesTs),
                            ApiJsonContext.Default.MeshSeedFacesPullRequest, ApiJsonContext.Default.MeshSeedFacesPullResponse, t, ct),
                        cancellationToken);
                    activeHost = h;
                    activeToken = tok;

                    if (resp.FaceRecords is { Count: > 0 })
                    {
                        var c = localPeopleForSeeds.MergeSyncedFaceRecords(resp.FaceRecords, applyImmediately: false);
                        pulledFaceChanges += c;
                        dbChanges += c;
                        pulledRecords += resp.FaceRecords.Count;
                    }
                    if (resp.MaxUpdatedAtMs > maxSeedTs)
                        maxSeedTs = resp.MaxUpdatedAtMs;
                }
                cursor.PullSeedFacesTs = maxSeedTs;
                SavePeerCursor(peer.DeviceId, cursor);
            }
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Download, "database", "database", done: pulledRecords);
            var (resp, h, tok) = await SendWithMeshAuthRetryAsync(
                client, peer, hosts, activeHost, activeToken,
                (host, t, ct) => PostGzipJsonAsync(client, $"https://{host}/api/v1/mesh/sync/db/pull",
                    new MeshDbSyncPullRequest("vectors", cursor.PullVectorsTs, cursor.PullVectorsKey, PageLimit, pullPhoneOnly),
                    ApiJsonContext.Default.MeshDbSyncPullRequest, ApiJsonContext.Default.MeshDbSyncPullResponse, t, ct),
                cancellationToken);
            activeHost = h;
            activeToken = tok;

            if (resp.ContentVectors is { Count: > 0 } && _server.Content is { } localContent)
            {
                var c = localContent.MergeSyncedContentVectors(resp.ContentVectors, applyImmediately: false);
                pulledVectorChanges += c;
                dbChanges += c;
                pulledRecords += resp.ContentVectors.Count;
            }
            if (resp.ContentVectors is { Count: > 0 })
            {
                cursor.PullVectorsTs = resp.LastUpdatedAtMs;
                cursor.PullVectorsKey = resp.LastMediaKey;
                SavePeerCursor(peer.DeviceId, cursor);
            }
            if (!resp.HasMore || resp.ContentVectors is not { Count: > 0 })
                break;
        }

        if (!pullPhoneOnly)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Download, "database", "database", done: pulledRecords);
                var (resp, h, tok) = await SendWithMeshAuthRetryAsync(
                    client, peer, hosts, activeHost, activeToken,
                    (host, t, ct) => PostGzipJsonAsync(client, $"https://{host}/api/v1/mesh/sync/db/pull",
                        new MeshDbSyncPullRequest("meta", cursor.PullMetaTs, cursor.PullMetaKey, PageLimit * 4, false),
                        ApiJsonContext.Default.MeshDbSyncPullRequest, ApiJsonContext.Default.MeshDbSyncPullResponse, t, ct),
                    cancellationToken);
                activeHost = h;
                activeToken = tok;

                if (resp.MediaMeta is { Count: > 0 })
                {
                    dbChanges += MergeRemoteMediaMeta(resp.MediaMeta);
                    pulledRecords += resp.MediaMeta.Count;
                    cursor.PullMetaTs = resp.LastUpdatedAtMs;
                    cursor.PullMetaKey = resp.LastMediaKey;
                    SavePeerCursor(peer.DeviceId, cursor);
                }
                if (!resp.HasMore || resp.MediaMeta is not { Count: > 0 })
                    break;
            }
        }

        // Materialize pulled face detections and content vectors once at the end of the sync round.
        if (pulledFaceChanges > 0 || peopleChanges > 0)
            _server.People?.ApplySyncedFaceRecords();
        if (pulledVectorChanges > 0)
            _server.Content?.ApplySyncedContentVectors();

        return (favChanges, peopleChanges, dbChanges, activeHost, activeToken);
    }

    public MeshJournalSyncResponse MergeAndBuildJournalSync(MeshJournalSyncRequest request)
    {
        MergeJournalDelta(request.Favorites, request.People);
        lock (_journalGate)
        {
            SeedJournalFromStoresLocked();
            var maxFav = _journal.Favorites.Count > 0 ? _journal.Favorites.Max(f => f.UpdatedAtMs) : 0L;
            var maxPeople = _journal.People.Count > 0 ? _journal.People.Max(p => p.UpdatedAtMs) : 0L;
            var favDelta = _journal.Favorites.Where(f => f.UpdatedAtMs > request.PullFavoritesSinceMs).ToList();
            var peopleDelta = _journal.People.Where(p => p.UpdatedAtMs > request.PullPeopleSinceMs).ToList();
            return new MeshJournalSyncResponse(
                Favorites: favDelta,
                People: peopleDelta,
                MaxFavoriteUpdatedAtMs: maxFav,
                MaxPersonUpdatedAtMs: maxPeople,
                PhotoRootConfigured: _server.IsPhotoRootConfigured);
        }
    }

    public int MergeRemoteDbBatch(MeshDbSyncBatchRequest request)
    {
        var changed = 0;
        var faceChanges = 0;
        var vectorChanges = 0;
        if (request.FaceRecords is { Count: > 0 } && _server.People is { } peopleService)
        {
            faceChanges = peopleService.MergeSyncedFaceRecords(request.FaceRecords, applyImmediately: false);
            changed += faceChanges;
        }
        if (request.ContentVectors is { Count: > 0 } && _server.Content is { } contentSearch)
        {
            vectorChanges = contentSearch.MergeSyncedContentVectors(request.ContentVectors, applyImmediately: false);
            changed += vectorChanges;
        }
        if (request.MediaMeta is { Count: > 0 })
        {
            changed += MergeRemoteMediaMeta(request.MediaMeta);
        }
        if (request.FinalizeApply)
        {
            _server.People?.ApplySyncedFaceRecords();
            _server.Content?.ApplySyncedContentVectors();
        }
        return changed;
    }

    public MeshDbSyncPullResponse BuildLocalDbPullPage(MeshDbSyncPullRequest request)
    {
        var kind = (request.Kind ?? "").Trim().ToLowerInvariant();
        if (kind == "faces" && _server.People is { } peopleService)
        {
            var (items, lastTs, lastKey, hasMore) = peopleService.ExportSyncedFaceRecordsPage(
                request.AfterUpdatedAtMs, request.AfterMediaKey ?? "", request.Limit, request.PhoneOnly);
            return new MeshDbSyncPullResponse(FaceRecords: items, LastUpdatedAtMs: lastTs, LastMediaKey: lastKey, HasMore: hasMore);
        }
        if (kind == "vectors" && _server.Content is { } contentSearch)
        {
            var (items, lastTs, lastKey, hasMore) = contentSearch.ExportSyncedContentVectorsPage(
                request.AfterUpdatedAtMs, request.AfterMediaKey ?? "", request.Limit, request.PhoneOnly);
            return new MeshDbSyncPullResponse(ContentVectors: items, LastUpdatedAtMs: lastTs, LastMediaKey: lastKey, HasMore: hasMore);
        }
        if (kind == "meta" && !request.PhoneOnly)
        {
            var (items, lastTs, lastKey, hasMore) = ExportLocalMediaMetaPage(
                request.AfterUpdatedAtMs, request.AfterMediaKey ?? "", request.Limit);
            return new MeshDbSyncPullResponse(MediaMeta: items, LastUpdatedAtMs: lastTs, LastMediaKey: lastKey, HasMore: hasMore);
        }
        return new MeshDbSyncPullResponse(LastUpdatedAtMs: request.AfterUpdatedAtMs, LastMediaKey: request.AfterMediaKey ?? "", HasMore: false);
    }

    public MeshSeedFacesPullResponse BuildLocalSeedFacesResponse(MeshSeedFacesPullRequest request)
    {
        if (_server.People is not { } peopleService || request.MediaKeys is not { Count: > 0 })
            return new MeshSeedFacesPullResponse([], request.AfterUpdatedAtMs);
        var (items, maxTs) = peopleService.ExportSyncedFaceRecordsByKeys(request.MediaKeys, request.AfterUpdatedAtMs);
        return new MeshSeedFacesPullResponse(items, maxTs);
    }

    public void RefreshLocalMeshDbTables(bool force = false)
    {
        lock (_dbRefreshGate)
        {
            var now = DateTimeOffset.UtcNow;
            if (!force && (now - _lastDbRefreshUtc) < TimeSpan.FromSeconds(10))
                return;
            _server.People?.RefreshMeshFaceRecords(_server.Mesh.DeviceId);
            _server.Content?.RefreshMeshContentRecords();
            RefreshMeshMediaMeta();
            _lastDbRefreshUtc = DateTimeOffset.UtcNow;
        }
    }

    private (int FavChanges, int PeopleChanges) MergeJournalDelta(
        IReadOnlyList<MeshFavoriteRecord>? incomingFavorites,
        IReadOnlyList<MeshPersonRecord>? incomingPeople)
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
            foreach (var incoming in incomingFavorites ?? [])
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
            foreach (var incoming in incomingPeople ?? [])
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

        return (favChanges, peopleChanges);
    }

    private List<string> GetPeopleRootSeedMediaKeys(int maxPerPerson = 32)
    {
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var person in _server.PeopleStore.Snapshot())
        {
            var taken = 0;
            foreach (var face in person.Faces)
            {
                if (string.IsNullOrWhiteSpace(face.Path)
                    || face.Path.StartsWith("phone", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (seen.Add(face.Path))
                {
                    keys.Add(face.Path);
                    taken++;
                    if (taken >= maxPerPerson)
                        break;
                }
            }
        }
        keys.Sort(StringComparer.OrdinalIgnoreCase);
        return keys;
    }

    private static string HashMediaKeys(IReadOnlyList<string> keys)
    {
        if (keys.Count == 0)
            return "";
        var joined = string.Join('\n', keys);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined)));
    }

    private static List<List<T>> ChunkByApproxSize<T>(IReadOnlyList<T> items, int maxItems, int maxBytes, Func<T, int> sizeOf)
    {
        var result = new List<List<T>>();
        if (items.Count == 0)
            return result;
        var current = new List<T>();
        var bytes = 0;
        foreach (var item in items)
        {
            var est = sizeOf(item);
            if (current.Count > 0 && (current.Count >= maxItems || bytes + est > maxBytes))
            {
                result.Add(current);
                current = new List<T>();
                bytes = 0;
            }
            current.Add(item);
            bytes += est;
        }
        if (current.Count > 0)
            result.Add(current);
        return result;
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

        var attempts = new List<HostAttempt>();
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
                        var detail = ErrorDiagnostics.ExtractHttpErrorDetail(await challengeResp.Content.ReadAsStringAsync(cancellationToken));
                        attempts.Add(new HostAttempt(host, null, detail is { Length: > 0 } ? $"challenge HTTP {(int)challengeResp.StatusCode}: {detail}" : $"challenge HTTP {(int)challengeResp.StatusCode}"));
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
                        attempts.Add(new HostAttempt(host, null, "auth HTTP 403 (网内自动授权校验失败)"));
                        continue; // try next accepted mesh key
                    }
                    if (!authResp.IsSuccessStatusCode)
                    {
                        var detail = ErrorDiagnostics.ExtractHttpErrorDetail(await authResp.Content.ReadAsStringAsync(cancellationToken));
                        attempts.Add(new HostAttempt(host, null, detail is { Length: > 0 } ? $"auth HTTP {(int)authResp.StatusCode}: {detail}" : $"auth HTTP {(int)authResp.StatusCode}"));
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
                    attempts.Add(new HostAttempt(host, null, ErrorDiagnostics.DescribeException(ex)));
                    break;
                }
            }
        }

        throw new InvalidOperationException(ErrorDiagnostics.Format(
            summary: $"无法自动授权连接 {peer.Name}",
            operation: "网内自动鉴权 (Mesh)",
            target: peer.Name,
            attempts: attempts));
    }

    private async Task<int> SyncRootDirectoryWithPeerAsync(
        HttpClient client,
        MeshPeerRecord peer,
        List<string> hosts,
        string preferredHost,
        string token,
        CancellationToken cancellationToken)
    {
        var localConfig = _server.RootSync.GetConfig();
        if (!localConfig.Configured || !localConfig.DirectoryExists || !localConfig.MarkerValid)
            return 0;

        UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.None, "root", "comparing");
        var (remoteConfig, host, currentToken) = await SendWithMeshAuthRetryAsync(
            client, peer, hosts, preferredHost, token,
            (h, tok, ct) => GetJsonAsync(client, $"https://{h}/api/v1/mesh/root/config",
                ApiJsonContext.Default.MeshRootSyncConfigResponse, tok, ct),
            cancellationToken);

        if (!remoteConfig.Configured || !remoteConfig.DirectoryExists || !remoteConfig.MarkerValid)
            return 0;

        var localManifest = _server.RootSync.GetManifest(sinceRevision: null, forceRefresh: true);
        var (remoteManifest, activeHost, activeToken) = await SendWithMeshAuthRetryAsync(
            client, peer, hosts, host, currentToken,
            (h, tok, ct) => GetJsonAsync(client, $"https://{h}/api/v1/mesh/root/manifest?refresh=true",
                ApiJsonContext.Default.MeshRootSyncManifestResponse, tok, ct),
            cancellationToken);

        // Defensively filter out any remote paths that fall inside THIS PC's phone sync directories too.
        var localFiles = localManifest.Files
            .Where(f => !_server.RootSync.IsPathExcluded(f.FileName))
            .Select(f => new SyncedFileInfo(f.FileName, f.Size, f.LastModifiedMs))
            .ToList();
        var remoteFiles = remoteManifest.Files
            .Where(f => !_server.RootSync.IsPathExcluded(f.FileName))
            .Select(f => new SyncedFileInfo(f.FileName, f.Size, f.LastModifiedMs))
            .ToList();

        var baseline = GetOrResetPeerRootBaseline(peer.DeviceId, localConfig.DirectoryKey, remoteConfig.DirectoryKey);
        var baselineMap = baseline.Entries.ToDictionary(
            e => e.RelativePath,
            e => new SyncBaselineRecord(e.RelativePath, e.Size, e.LocalLastModifiedMs, e.RemoteLastModifiedMs),
            StringComparer.OrdinalIgnoreCase);

        var actions = SyncPlanner.Plan(
            localFiles,
            remoteFiles,
            baselineMap,
            SyncDirection.SendReceive,
            PhotoImporter.SyncTimestampToleranceMs);

        if (actions.Count == 0)
            return 0;

        var baselineChanged = false;
        var fileOps = 0;
        var localMutatedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selfId = _server.Mesh.DeviceId;
        var totalWork = actions.Count(a => a is not SyncPlanAction.RecordBaselineOnly and not SyncPlanAction.PruneBaseline);
        var doneWork = 0;

        try
        {
            foreach (var action in actions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_server.RootSync.IsPathExcluded(action.RelativePath))
                    continue;

                switch (action)
                {
                    case SyncPlanAction.RecordBaselineOnly rec:
                        baselineMap[rec.RelativePath] = new SyncBaselineRecord(rec.RelativePath, rec.Size, rec.LocalLastModifiedMs, rec.RemoteLastModifiedMs);
                        baselineChanged = true;
                        break;

                    case SyncPlanAction.PruneBaseline prune:
                        if (baselineMap.Remove(prune.RelativePath))
                            baselineChanged = true;
                        break;

                    case SyncPlanAction.Upload upload:
                        UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Upload, "root", "root", upload.Local.RelativePath, doneWork, totalWork);
                        if (_server.RootSync.TryResolveDownload(upload.Local.RelativePath, out var localPath, out _, out var localMtime))
                        {
                            var uploaded = await UploadRootFileToPeerAsync(
                                client, activeHost, activeToken, upload.Local.RelativePath, localPath, localMtime, upload.Overwrite, cancellationToken);
                            if (uploaded is not null)
                            {
                                baselineMap[uploaded.FileName] = new SyncBaselineRecord(uploaded.FileName, uploaded.Size, localMtime, uploaded.LastModifiedMs);
                                baselineChanged = true;
                                fileOps++;
                            }
                        }
                        doneWork++;
                        break;

                    case SyncPlanAction.Download download:
                    {
                        // Skip redundant network download if the peer concurrently uploaded the exact same file.
                        if (_server.RootSync.TryResolveDownload(download.Remote.RelativePath, out _, out var existingSize, out var existingMtime)
                            && existingSize == download.Remote.Size
                            && Math.Abs(existingMtime - download.Remote.LastModifiedMs) <= PhotoImporter.SyncTimestampToleranceMs)
                        {
                            baselineMap[download.Remote.RelativePath] = new SyncBaselineRecord(
                                download.Remote.RelativePath, existingSize, existingMtime, download.Remote.LastModifiedMs);
                            baselineChanged = true;
                            doneWork++;
                            break;
                        }

                        UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Download, "root", "root", download.Remote.RelativePath, doneWork, totalWork);
                        var committed = await DownloadRootFileFromPeerAsync(
                            client, activeHost, activeToken, download.Remote.RelativePath, download.Remote.LastModifiedMs,
                            overwrite: download.ReplaceExisting is not null, selfId, cancellationToken);
                        if (committed is not null)
                        {
                            baselineMap[committed.FileName] = new SyncBaselineRecord(committed.FileName, committed.Size, committed.LastModifiedMs, download.Remote.LastModifiedMs);
                            baselineChanged = true;
                            fileOps++;
                            AddTouchedRelativeDir(localMutatedDirs, committed.FileName);
                        }
                        doneWork++;
                        break;
                    }

                    case SyncPlanAction.DeleteRemote delRemote:
                    {
                        UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.None, "root", "root", delRemote.Remote.RelativePath, doneWork, totalWork);
                        var (status, body) = await PostJsonAsync(
                            client,
                            $"https://{activeHost}/api/v1/mesh/root/delete",
                            new MeshRootSyncDeleteRequest(delRemote.Remote.RelativePath, delRemote.Remote.Size, delRemote.Remote.LastModifiedMs),
                            ApiJsonContext.Default.MeshRootSyncDeleteRequest,
                            ApiJsonContext.Default.SyncDeleteResponse,
                            activeToken,
                            cancellationToken);
                        if (status == HttpStatusCode.OK && body is { Deleted: true })
                        {
                            baselineMap.Remove(delRemote.Remote.RelativePath);
                            baselineChanged = true;
                            fileOps++;
                        }
                        doneWork++;
                        break;
                    }

                    case SyncPlanAction.DeleteLocal delLocal:
                    {
                        UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.None, "root", "root", delLocal.Local.RelativePath, doneWork, totalWork);
                        var delRes = await _server.RootSync.DeleteFileAsync(
                            delLocal.Local.RelativePath, delLocal.Local.Size, delLocal.Local.LastModifiedMs, selfId, cancellationToken);
                        if (delRes.Deleted)
                        {
                            baselineMap.Remove(delLocal.Local.RelativePath);
                            baselineChanged = true;
                            fileOps++;
                            AddTouchedRelativeDir(localMutatedDirs, delLocal.Local.RelativePath);
                        }
                        doneWork++;
                        break;
                    }

                    case SyncPlanAction.ResolveConflict conflict:
                    {
                        UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Upload, "root", "root", conflict.Local.RelativePath, doneWork, totalWork);
                        var (cStatus, conflictRenamed) = await PostJsonAsync(
                            client,
                            $"https://{activeHost}/api/v1/mesh/root/conflict-rename",
                            new MeshRootSyncConflictRenameRequest(conflict.Remote.RelativePath),
                            ApiJsonContext.Default.MeshRootSyncConflictRenameRequest,
                            ApiJsonContext.Default.SyncConflictRenameResponse,
                            activeToken,
                            cancellationToken);
                        if (cStatus == HttpStatusCode.OK && conflictRenamed is not null
                            && _server.RootSync.TryResolveDownload(conflict.Local.RelativePath, out var conflictLocalPath, out _, out var conflictLocalMtime))
                        {
                            var uploaded = await UploadRootFileToPeerAsync(
                                client, activeHost, activeToken, conflict.Local.RelativePath, conflictLocalPath, conflictLocalMtime, overwrite: true, cancellationToken);
                            if (uploaded is not null)
                            {
                                baselineMap[uploaded.FileName] = new SyncBaselineRecord(uploaded.FileName, uploaded.Size, conflictLocalMtime, uploaded.LastModifiedMs);
                                baselineChanged = true;
                                fileOps++;
                            }

                            UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Download, "root", "root", conflictRenamed.NewFileName, doneWork, totalWork);
                            var downloadedConflict = await DownloadRootFileFromPeerAsync(
                                client, activeHost, activeToken, conflictRenamed.NewFileName, conflictRenamed.LastModifiedMs,
                                overwrite: false, selfId, cancellationToken);
                            if (downloadedConflict is not null)
                            {
                                baselineMap[downloadedConflict.FileName] = new SyncBaselineRecord(
                                    downloadedConflict.FileName, downloadedConflict.Size, downloadedConflict.LastModifiedMs, conflictRenamed.LastModifiedMs);
                                baselineChanged = true;
                                fileOps++;
                                AddTouchedRelativeDir(localMutatedDirs, downloadedConflict.FileName);
                            }
                        }
                        doneWork++;
                        break;
                    }
                }
            }
        }
        finally
        {
            if (baselineChanged)
                SavePeerRootBaseline(peer.DeviceId, localConfig.DirectoryKey, remoteConfig.DirectoryKey, baselineMap.Values);
        }

        if (localMutatedDirs.Count > 0 && _server.Library is { HasValidRoot: true } library)
        {
            try
            {
                await library.ReconcileAsync(localMutatedDirs, cancellationToken, honorPause: false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Could not reconcile PhotoLibrary after mesh root sync");
            }
        }

        return fileOps;
    }

    private static void AddTouchedRelativeDir(HashSet<string> dirs, string relativeFilePath)
    {
        var norm = relativeFilePath.Replace('/', '\\').Trim('\\');
        var slash = norm.LastIndexOf('\\');
        dirs.Add(slash > 0 ? norm[..slash] : "");
    }

    private static async Task<SyncUploadResponse?> UploadRootFileToPeerAsync(
        HttpClient client,
        string host,
        string token,
        string relativePath,
        string localFullPath,
        long lastModifiedMs,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        var url = $"https://{host}/api/v1/mesh/root/upload?path={Uri.EscapeDataString(relativePath)}&lastModifiedMs={lastModifiedMs}&overwrite={(overwrite ? "true" : "false")}";
        await using var stream = new FileStream(localFullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.Asynchronous);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StreamContent(stream),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;
        return await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.SyncUploadResponse, cancellationToken);
    }

    private async Task<SyncUploadResponse?> DownloadRootFileFromPeerAsync(
        HttpClient client,
        string host,
        string token,
        string relativePath,
        long fallbackLastModifiedMs,
        bool overwrite,
        string originDeviceId,
        CancellationToken cancellationToken)
    {
        var url = $"https://{host}/api/v1/mesh/root/download?path={Uri.EscapeDataString(relativePath)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;

        var mtimeMs = fallbackLastModifiedMs;
        if (response.Headers.TryGetValues("X-JeekPhoto-LastModifiedMs", out var values)
            && long.TryParse(values.FirstOrDefault(), out var headerMs) && headerMs > 0)
        {
            mtimeMs = headerMs;
        }

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await _server.RootSync.SaveUploadAsync(relativePath, body, mtimeMs, overwrite, originDeviceId, cancellationToken);
    }

    private MeshPeerRootBaseline GetOrResetPeerRootBaseline(string peerDeviceId, string localDirKey, string remoteDirKey)
    {
        lock (_baselinesGate)
        {
            if (_rootBaselines.Peers.TryGetValue(peerDeviceId, out var existing)
                && string.Equals(existing.LocalDirectoryKey, localDirKey, StringComparison.Ordinal)
                && string.Equals(existing.RemoteDirectoryKey, remoteDirKey, StringComparison.Ordinal))
            {
                return new MeshPeerRootBaseline
                {
                    LocalDirectoryKey = existing.LocalDirectoryKey,
                    RemoteDirectoryKey = existing.RemoteDirectoryKey,
                    Entries = existing.Entries.Select(e => new MeshRootBaselineEntry
                    {
                        RelativePath = e.RelativePath,
                        Size = e.Size,
                        LocalLastModifiedMs = e.LocalLastModifiedMs,
                        RemoteLastModifiedMs = e.RemoteLastModifiedMs,
                    }).ToList(),
                };
            }

            var fresh = new MeshPeerRootBaseline
            {
                LocalDirectoryKey = localDirKey,
                RemoteDirectoryKey = remoteDirKey,
                Entries = [],
            };
            _rootBaselines.Peers[peerDeviceId] = fresh;
            SaveRootBaselinesLocked();
            return new MeshPeerRootBaseline
            {
                LocalDirectoryKey = localDirKey,
                RemoteDirectoryKey = remoteDirKey,
                Entries = [],
            };
        }
    }

    private void SavePeerRootBaseline(
        string peerDeviceId,
        string localDirKey,
        string remoteDirKey,
        IEnumerable<SyncBaselineRecord> records)
    {
        lock (_baselinesGate)
        {
            _rootBaselines.Peers[peerDeviceId] = new MeshPeerRootBaseline
            {
                LocalDirectoryKey = localDirKey,
                RemoteDirectoryKey = remoteDirKey,
                Entries = records
                    .OrderBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .Select(r => new MeshRootBaselineEntry
                    {
                        RelativePath = r.RelativePath,
                        Size = r.Size,
                        LocalLastModifiedMs = r.LocalLastModifiedMs,
                        RemoteLastModifiedMs = r.RemoteLastModifiedMs,
                    })
                    .ToList(),
            };
            SaveRootBaselinesLocked();
        }
    }

    public static string BuildPhoneFolderBaselineKey(string phoneDeviceId, SyncCategory category) =>
        $"{phoneDeviceId.Trim()}|{(category == SyncCategory.Photos ? "photos" : "screenshots")}";

    public bool IsTrustedSyncPhone(string phoneDeviceId)
    {
        if (string.IsNullOrWhiteSpace(phoneDeviceId))
            return false;
        var id = phoneDeviceId.Trim();
        if (_server.Devices.IsEphemeralDevice(id) || _server.Mesh.IsRevoked(id))
            return false;
        return _server.Devices.List().Any(d =>
            !d.IsEphemeral
            && string.Equals(d.Id, id, StringComparison.Ordinal)
            && string.Equals(d.Role, "phone", StringComparison.OrdinalIgnoreCase));
    }

    public MeshPhoneSyncConfigResponse GetLocalPhoneSyncConfig()
    {
        var settings = _server.Settings;
        if (!settings.PhoneSyncEnabled)
            return new MeshPhoneSyncConfigResponse(PhoneSyncEnabled: false, Folders: []);

        var trustedPhoneIds = new HashSet<string>(
            _server.Devices.List()
                .Where(d => !d.IsEphemeral
                            && string.Equals(d.Role, "phone", StringComparison.OrdinalIgnoreCase)
                            && !_server.Mesh.IsRevoked(d.Id))
                .Select(d => d.Id),
            StringComparer.Ordinal);

        var folders = new List<MeshPhoneSyncFolderConfig>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cfg in settings.DeviceSyncFolders ?? [])
        {
            var phoneId = (cfg.DeviceId ?? "").Trim();
            if (phoneId.Length == 0 || !trustedPhoneIds.Contains(phoneId))
                continue;

            foreach (var category in new[] { SyncCategory.Photos, SyncCategory.Screenshots })
            {
                var key = BuildPhoneFolderBaselineKey(phoneId, category);
                if (!seen.Add(key))
                    continue;

                var (configured, status, _) = _server.Sync.GetDirectoryStatusForDevice(phoneId, category);
                if (!configured || status is null)
                    continue;

                folders.Add(new MeshPhoneSyncFolderConfig(
                    PhoneDeviceId: phoneId,
                    Category: category,
                    DirectoryKey: status.DirectoryKey,
                    DirectoryExists: status.DirectoryExists,
                    Revision: status.Revision,
                    MarkerValid: status.MarkerValid));
            }
        }

        return new MeshPhoneSyncConfigResponse(PhoneSyncEnabled: true, Folders: folders);
    }

    internal int GetPersistedPhoneBaselineFolderCount()
    {
        lock (_phoneBaselinesGate)
            return _phoneBaselines.Peers.Values.Sum(p => p.Folders.Count);
    }

    public void OnDeviceRevoked(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return;
        var id = deviceId.Trim();

        lock (_baselinesGate)
        {
            if (_rootBaselines.Peers.Remove(id))
                SaveRootBaselinesLocked();
        }

        lock (_cursorsGate)
        {
            if (_cursors.Peers.Remove(id))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_cursorsPath)!);
                SharedDataFile.WriteAllTextAtomic(
                    _cursorsPath,
                    JsonSerializer.Serialize(_cursors, CoreJsonContext.Default.MeshSyncCursorsData));
            }
        }

        lock (_phoneBaselinesGate)
        {
            var changed = _phoneBaselines.Peers.Remove(id);
            foreach (var peerEntry in _phoneBaselines.Peers.Values)
            {
                var toRemove = peerEntry.Folders
                    .Where(kv => string.Equals(kv.Value.PhoneDeviceId, id, StringComparison.Ordinal))
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var key in toRemove)
                {
                    if (peerEntry.Folders.Remove(key))
                        changed = true;
                }
            }

            if (changed)
            {
                RemoveEmptyPhoneBaselinePeersLocked();
                SavePhoneBaselinesLocked();
            }
        }
    }

    private async Task<int> SyncSharedPhoneDirectoriesWithPeerAsync(
        HttpClient client,
        MeshPeerRecord peer,
        List<string> hosts,
        string preferredHost,
        string token,
        CancellationToken cancellationToken)
    {
        var localConfig = GetLocalPhoneSyncConfig();
        var localEligible = localConfig.Folders
            .Where(f => f.DirectoryExists && f.MarkerValid)
            .ToDictionary(f => BuildPhoneFolderBaselineKey(f.PhoneDeviceId, f.Category), StringComparer.Ordinal);

        PrunePhoneBaselinesNotInLocalSet(localEligible.Keys);
        if (!localConfig.PhoneSyncEnabled || localEligible.Count == 0)
            return 0;

        UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.None, "phone", "comparing");
        var (configStatus, remoteConfig, host, currentToken) = await SendWithMeshAuthRetryAllowNotFoundAsync(
            client, peer, hosts, preferredHost, token,
            (h, tok, ct) => GetJsonAsync(client, $"https://{h}/api/v1/mesh/phone/config",
                ApiJsonContext.Default.MeshPhoneSyncConfigResponse, tok, ct),
            cancellationToken);

        // Older desktop peers without /api/v1/mesh/phone/config return 404; degrade gracefully.
        if (configStatus == HttpStatusCode.NotFound || remoteConfig is null)
            return 0;

        if (!remoteConfig.PhoneSyncEnabled || remoteConfig.Folders.Count == 0)
        {
            PrunePeerPhoneBaselinesNotInSet(peer.DeviceId, []);
            return 0;
        }

        var shared = new List<(MeshPhoneSyncFolderConfig Local, MeshPhoneSyncFolderConfig Remote, string FolderKey)>();
        var sharedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var remoteFolder in remoteConfig.Folders)
        {
            if (!remoteFolder.DirectoryExists || !remoteFolder.MarkerValid)
                continue;
            var key = BuildPhoneFolderBaselineKey(remoteFolder.PhoneDeviceId, remoteFolder.Category);
            if (!localEligible.TryGetValue(key, out var localFolder))
                continue;
            if (sharedKeys.Add(key))
                shared.Add((localFolder, remoteFolder, key));
        }

        PrunePeerPhoneBaselinesNotInSet(peer.DeviceId, sharedKeys);
        if (shared.Count == 0)
            return 0;

        var totalFileOps = 0;
        var activeHost = host;
        var activeToken = currentToken;
        var selfId = _server.Mesh.DeviceId;

        foreach (var (localFolder, remoteFolder, folderKey) in shared)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var phoneId = localFolder.PhoneDeviceId;
            var category = localFolder.Category;
            var localDir = _server.Sync.ResolveDirectory(phoneId, phoneId, category);
            if (localDir is null || !Directory.Exists(localDir))
                continue;

            try
            {
                var localManifest = _server.Sync.GetManifestForDevice(phoneId, category, sinceRevision: null, forceRefresh: true);
                var catQuery = category.ToString();
                var phoneQuery = Uri.EscapeDataString(phoneId);

                var (manifestStatus, remoteManifest, nextHost, nextToken) = await SendWithMeshAuthRetryAllowNotFoundAsync(
                    client, peer, hosts, activeHost, activeToken,
                    (h, tok, ct) => GetJsonAsync(client,
                        $"https://{h}/api/v1/mesh/phone/manifest?phoneDeviceId={phoneQuery}&category={catQuery}&refresh=true",
                        ApiJsonContext.Default.MeshPhoneSyncManifestResponse, tok, ct),
                    cancellationToken);
                activeHost = nextHost;
                activeToken = nextToken;

                if (manifestStatus == HttpStatusCode.NotFound || remoteManifest is null)
                    continue;

                var localFiles = localManifest.Files
                    .Select(f => new SyncedFileInfo(f.FileName, f.Size, f.LastModifiedMs))
                    .ToList();
                var remoteFiles = remoteManifest.Files
                    .Select(f => new SyncedFileInfo(f.FileName, f.Size, f.LastModifiedMs))
                    .ToList();

                var baseline = GetOrResetPeerPhoneBaseline(
                    peer.DeviceId, folderKey, phoneId, category, localFolder.DirectoryKey, remoteFolder.DirectoryKey);
                var baselineMap = baseline.Entries.ToDictionary(
                    e => e.RelativePath,
                    e => new SyncBaselineRecord(e.RelativePath, e.Size, e.LocalLastModifiedMs, e.RemoteLastModifiedMs),
                    StringComparer.OrdinalIgnoreCase);

                var actions = SyncPlanner.Plan(
                    localFiles,
                    remoteFiles,
                    baselineMap,
                    SyncDirection.SendReceive,
                    PhotoImporter.SyncTimestampToleranceMs);

                if (actions.Count == 0)
                    continue;

                var baselineChanged = false;
                var localMutated = false;
                var totalWork = actions.Count(a => a is not SyncPlanAction.RecordBaselineOnly and not SyncPlanAction.PruneBaseline);
                var doneWork = 0;

                try
                {
                    foreach (var action in actions)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        switch (action)
                        {
                            case SyncPlanAction.RecordBaselineOnly rec:
                                baselineMap[rec.RelativePath] = new SyncBaselineRecord(
                                    rec.RelativePath, rec.Size, rec.LocalLastModifiedMs, rec.RemoteLastModifiedMs);
                                baselineChanged = true;
                                break;

                            case SyncPlanAction.PruneBaseline prune:
                                if (baselineMap.Remove(prune.RelativePath))
                                    baselineChanged = true;
                                break;

                            case SyncPlanAction.Upload upload:
                                UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Upload, "phone", "phone", upload.Local.RelativePath, doneWork, totalWork);
                                if (_server.Sync.TryResolveDownloadForDevice(phoneId, category, upload.Local.RelativePath, out var localPath, out _, out var localMtime))
                                {
                                    var uploaded = await UploadPhoneFileToPeerAsync(
                                        client, activeHost, activeToken, phoneId, category,
                                        upload.Local.RelativePath, localPath, localMtime, upload.Overwrite, cancellationToken);
                                    if (uploaded is not null)
                                    {
                                        baselineMap[uploaded.FileName] = new SyncBaselineRecord(
                                            uploaded.FileName, uploaded.Size, localMtime, uploaded.LastModifiedMs);
                                        baselineChanged = true;
                                        totalFileOps++;
                                    }
                                }
                                doneWork++;
                                break;

                            case SyncPlanAction.Download download:
                            {
                                // Skip redundant network download if the peer concurrently uploaded the exact same file.
                                if (_server.Sync.TryResolveDownloadForDevice(phoneId, category, download.Remote.RelativePath, out _, out var existingSize, out var existingMtime)
                                    && existingSize == download.Remote.Size
                                    && Math.Abs(existingMtime - download.Remote.LastModifiedMs) <= PhotoImporter.SyncTimestampToleranceMs)
                                {
                                    baselineMap[download.Remote.RelativePath] = new SyncBaselineRecord(
                                        download.Remote.RelativePath, existingSize, existingMtime, download.Remote.LastModifiedMs);
                                    baselineChanged = true;
                                    doneWork++;
                                    break;
                                }

                                UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Download, "phone", "phone", download.Remote.RelativePath, doneWork, totalWork);
                                var committed = await DownloadPhoneFileFromPeerAsync(
                                    client, activeHost, activeToken, phoneId, category,
                                    download.Remote.RelativePath, download.Remote.LastModifiedMs,
                                    overwrite: download.ReplaceExisting is not null, selfId, cancellationToken);
                                if (committed is not null)
                                {
                                    baselineMap[committed.FileName] = new SyncBaselineRecord(
                                        committed.FileName, committed.Size, committed.LastModifiedMs, download.Remote.LastModifiedMs);
                                    baselineChanged = true;
                                    totalFileOps++;
                                    localMutated = true;
                                }
                                doneWork++;
                                break;
                            }

                            case SyncPlanAction.DeleteRemote delRemote:
                            {
                                UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.None, "phone", "phone", delRemote.Remote.RelativePath, doneWork, totalWork);
                                var (status, body) = await PostJsonAsync(
                                    client,
                                    $"https://{activeHost}/api/v1/mesh/phone/delete",
                                    new MeshPhoneSyncDeleteRequest(phoneId, category, delRemote.Remote.RelativePath, delRemote.Remote.Size, delRemote.Remote.LastModifiedMs),
                                    ApiJsonContext.Default.MeshPhoneSyncDeleteRequest,
                                    ApiJsonContext.Default.SyncDeleteResponse,
                                    activeToken,
                                    cancellationToken);
                                if (status == HttpStatusCode.OK && body is { Deleted: true })
                                {
                                    baselineMap.Remove(delRemote.Remote.RelativePath);
                                    baselineChanged = true;
                                    totalFileOps++;
                                }
                                doneWork++;
                                break;
                            }

                            case SyncPlanAction.DeleteLocal delLocal:
                            {
                                UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.None, "phone", "phone", delLocal.Local.RelativePath, doneWork, totalWork);
                                var delRes = await _server.Sync.DeleteFileForDeviceAsync(
                                    phoneId, category, delLocal.Local.RelativePath, delLocal.Local.Size, delLocal.Local.LastModifiedMs, selfId, cancellationToken);
                                if (delRes.Deleted)
                                {
                                    baselineMap.Remove(delLocal.Local.RelativePath);
                                    baselineChanged = true;
                                    totalFileOps++;
                                    localMutated = true;
                                }
                                doneWork++;
                                break;
                            }

                            case SyncPlanAction.ResolveConflict conflict:
                            {
                                UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Upload, "phone", "phone", conflict.Local.RelativePath, doneWork, totalWork);
                                var (cStatus, conflictRenamed) = await PostJsonAsync(
                                    client,
                                    $"https://{activeHost}/api/v1/mesh/phone/conflict-rename",
                                    new MeshPhoneSyncConflictRenameRequest(phoneId, category, conflict.Remote.RelativePath),
                                    ApiJsonContext.Default.MeshPhoneSyncConflictRenameRequest,
                                    ApiJsonContext.Default.SyncConflictRenameResponse,
                                    activeToken,
                                    cancellationToken);
                                if (cStatus == HttpStatusCode.OK && conflictRenamed is not null
                                    && _server.Sync.TryResolveDownloadForDevice(phoneId, category, conflict.Local.RelativePath, out var conflictLocalPath, out _, out var conflictLocalMtime))
                                {
                                    var uploaded = await UploadPhoneFileToPeerAsync(
                                        client, activeHost, activeToken, phoneId, category,
                                        conflict.Local.RelativePath, conflictLocalPath, conflictLocalMtime, overwrite: true, cancellationToken);
                                    if (uploaded is not null)
                                    {
                                        baselineMap[uploaded.FileName] = new SyncBaselineRecord(
                                            uploaded.FileName, uploaded.Size, conflictLocalMtime, uploaded.LastModifiedMs);
                                        baselineChanged = true;
                                        totalFileOps++;
                                    }

                                    UpdateInitiatorSync(peer.DeviceId, SyncTransferDirection.Download, "phone", "phone", conflictRenamed.NewFileName, doneWork, totalWork);
                                    var downloadedConflict = await DownloadPhoneFileFromPeerAsync(
                                        client, activeHost, activeToken, phoneId, category,
                                        conflictRenamed.NewFileName, conflictRenamed.LastModifiedMs,
                                        overwrite: false, selfId, cancellationToken);
                                    if (downloadedConflict is not null)
                                    {
                                        baselineMap[downloadedConflict.FileName] = new SyncBaselineRecord(
                                            downloadedConflict.FileName, downloadedConflict.Size, downloadedConflict.LastModifiedMs, conflictRenamed.LastModifiedMs);
                                        baselineChanged = true;
                                        totalFileOps++;
                                        localMutated = true;
                                    }
                                }
                                doneWork++;
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    if (baselineChanged)
                        SavePeerPhoneBaseline(peer.DeviceId, folderKey, phoneId, category, localFolder.DirectoryKey, remoteFolder.DirectoryKey, baselineMap.Values);
                }

                if (localMutated)
                {
                    try
                    {
                        await _server.SyncedPhones.ReconcileDirectoryAsync(localDir, cancellationToken);
                        _server.People?.ApplySyncedFaceRecords();
                        _server.Content?.ApplySyncedContentVectors();
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Log.ZLogWarning(ex, $"Could not reconcile SyncedPhoneLibrary after mesh phone sync ({phoneId}/{category})");
                    }
                }
            }
            catch (MeshRevokedException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Shared phone folder sync failed for peer {peer.Name} ({phoneId}/{category})");
            }
        }

        return totalFileOps;
    }

    private static async Task<SyncUploadResponse?> UploadPhoneFileToPeerAsync(
        HttpClient client,
        string host,
        string token,
        string phoneDeviceId,
        SyncCategory category,
        string fileName,
        string localFullPath,
        long lastModifiedMs,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        var url = $"https://{host}/api/v1/mesh/phone/upload?phoneDeviceId={Uri.EscapeDataString(phoneDeviceId)}&category={category}&fileName={Uri.EscapeDataString(fileName)}&lastModifiedMs={lastModifiedMs}&overwrite={(overwrite ? "true" : "false")}";
        await using var stream = new FileStream(localFullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.Asynchronous);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StreamContent(stream),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;
        return await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.SyncUploadResponse, cancellationToken);
    }

    private async Task<SyncUploadResponse?> DownloadPhoneFileFromPeerAsync(
        HttpClient client,
        string host,
        string token,
        string phoneDeviceId,
        SyncCategory category,
        string fileName,
        long fallbackLastModifiedMs,
        bool overwrite,
        string originDeviceId,
        CancellationToken cancellationToken)
    {
        var url = $"https://{host}/api/v1/mesh/phone/download?phoneDeviceId={Uri.EscapeDataString(phoneDeviceId)}&category={category}&fileName={Uri.EscapeDataString(fileName)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;

        var mtimeMs = fallbackLastModifiedMs;
        if (response.Headers.TryGetValues("X-JeekPhoto-LastModifiedMs", out var values)
            && long.TryParse(values.FirstOrDefault(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var headerMs)
            && headerMs > 0)
        {
            mtimeMs = headerMs;
        }

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await _server.Sync.SaveUploadForDeviceAsync(
            phoneDeviceId, category, fileName, body, mtimeMs, overwrite, originDeviceId, cancellationToken);
    }

    private MeshPhoneFolderBaseline GetOrResetPeerPhoneBaseline(
        string peerDeviceId,
        string folderKey,
        string phoneDeviceId,
        SyncCategory category,
        string localDirKey,
        string remoteDirKey)
    {
        lock (_phoneBaselinesGate)
        {
            if (_phoneBaselines.Peers.TryGetValue(peerDeviceId, out var peerEntry)
                && peerEntry.Folders.TryGetValue(folderKey, out var existing)
                && string.Equals(existing.LocalDirectoryKey, localDirKey, StringComparison.Ordinal)
                && string.Equals(existing.RemoteDirectoryKey, remoteDirKey, StringComparison.Ordinal))
            {
                return new MeshPhoneFolderBaseline
                {
                    PhoneDeviceId = existing.PhoneDeviceId,
                    Category = existing.Category,
                    LocalDirectoryKey = existing.LocalDirectoryKey,
                    RemoteDirectoryKey = existing.RemoteDirectoryKey,
                    Entries = existing.Entries.Select(e => new MeshRootBaselineEntry
                    {
                        RelativePath = e.RelativePath,
                        Size = e.Size,
                        LocalLastModifiedMs = e.LocalLastModifiedMs,
                        RemoteLastModifiedMs = e.RemoteLastModifiedMs,
                    }).ToList(),
                };
            }

            if (!_phoneBaselines.Peers.TryGetValue(peerDeviceId, out var targetPeer))
            {
                targetPeer = new MeshPeerPhoneBaselines();
                _phoneBaselines.Peers[peerDeviceId] = targetPeer;
            }

            var fresh = new MeshPhoneFolderBaseline
            {
                PhoneDeviceId = phoneDeviceId,
                Category = category,
                LocalDirectoryKey = localDirKey,
                RemoteDirectoryKey = remoteDirKey,
                Entries = [],
            };
            targetPeer.Folders[folderKey] = fresh;
            SavePhoneBaselinesLocked();
            return new MeshPhoneFolderBaseline
            {
                PhoneDeviceId = phoneDeviceId,
                Category = category,
                LocalDirectoryKey = localDirKey,
                RemoteDirectoryKey = remoteDirKey,
                Entries = [],
            };
        }
    }

    private void SavePeerPhoneBaseline(
        string peerDeviceId,
        string folderKey,
        string phoneDeviceId,
        SyncCategory category,
        string localDirKey,
        string remoteDirKey,
        IEnumerable<SyncBaselineRecord> records)
    {
        lock (_phoneBaselinesGate)
        {
            if (!_phoneBaselines.Peers.TryGetValue(peerDeviceId, out var peerEntry))
            {
                peerEntry = new MeshPeerPhoneBaselines();
                _phoneBaselines.Peers[peerDeviceId] = peerEntry;
            }

            peerEntry.Folders[folderKey] = new MeshPhoneFolderBaseline
            {
                PhoneDeviceId = phoneDeviceId,
                Category = category,
                LocalDirectoryKey = localDirKey,
                RemoteDirectoryKey = remoteDirKey,
                Entries = records
                    .OrderBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .Select(r => new MeshRootBaselineEntry
                    {
                        RelativePath = r.RelativePath,
                        Size = r.Size,
                        LocalLastModifiedMs = r.LocalLastModifiedMs,
                        RemoteLastModifiedMs = r.RemoteLastModifiedMs,
                    })
                    .ToList(),
            };
            SavePhoneBaselinesLocked();
        }
    }

    private void PrunePhoneBaselinesNotInLocalSet(IEnumerable<string> activeLocalFolderKeys)
    {
        var active = new HashSet<string>(activeLocalFolderKeys, StringComparer.Ordinal);
        lock (_phoneBaselinesGate)
        {
            var changed = false;
            foreach (var peerEntry in _phoneBaselines.Peers.Values)
            {
                var stale = peerEntry.Folders.Keys.Where(k => !active.Contains(k)).ToList();
                foreach (var key in stale)
                {
                    if (peerEntry.Folders.Remove(key))
                        changed = true;
                }
            }

            if (changed)
            {
                RemoveEmptyPhoneBaselinePeersLocked();
                SavePhoneBaselinesLocked();
            }
        }
    }

    private void PrunePeerPhoneBaselinesNotInSet(string peerDeviceId, IEnumerable<string> sharedFolderKeys)
    {
        var active = new HashSet<string>(sharedFolderKeys, StringComparer.Ordinal);
        lock (_phoneBaselinesGate)
        {
            if (!_phoneBaselines.Peers.TryGetValue(peerDeviceId, out var peerEntry))
                return;

            var changed = false;
            var stale = peerEntry.Folders.Keys.Where(k => !active.Contains(k)).ToList();
            foreach (var key in stale)
            {
                if (peerEntry.Folders.Remove(key))
                    changed = true;
            }

            if (changed)
            {
                RemoveEmptyPhoneBaselinePeersLocked();
                SavePhoneBaselinesLocked();
            }
        }
    }

    private void RemoveEmptyPhoneBaselinePeersLocked()
    {
        var emptyPeers = _phoneBaselines.Peers
            .Where(kv => kv.Value.Folders.Count == 0)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var peerId in emptyPeers)
            _phoneBaselines.Peers.Remove(peerId);
    }

    public MeshMetadataState BuildLocalMetadataState()
    {
        List<MeshFavoriteRecord> favorites;
        List<MeshPersonRecord> people;
        lock (_journalGate)
        {
            SeedJournalFromStoresLocked();
            favorites = _journal.Favorites.ToList();
            people = _journal.People.ToList();
        }

        var faceRecords = _server.People?.ExportSyncedFaceRecords(_server.Mesh.DeviceId) ?? [];
        var contentVectors = _server.Content?.ExportSyncedContentVectors() ?? [];
        var mediaMeta = ExportLocalMediaMeta();
        return new MeshMetadataState(
            Favorites: favorites,
            People: people,
            FaceRecords: faceRecords,
            ContentVectors: contentVectors,
            MediaMeta: mediaMeta);
    }

    public (int FavoritesChanged, int PeopleChanged, int DatabaseRecordsChanged) MergeRemoteMetadataState(MeshMetadataState remote)
    {
        var favChanges = 0;
        var peopleChanges = 0;
        var dbChanges = 0;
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

        _suppressStoreEvents.Value = true;
        try
        {
            if (favChanges > 0)
            {
                _server.Favorites.SetBatch(favSnapshot.Select(fav => (fav.Path, fav.Favorite)));
                _server.Library?.ReloadFavorites();
            }

            // Merge face records BEFORE updating PeopleStore so Reassign() sees both local faces and remote seeds immediately.
            if (remote.FaceRecords is { Count: > 0 } && _server.People is { } peopleService)
                dbChanges += peopleService.MergeSyncedFaceRecords(remote.FaceRecords);

            if (remote.ContentVectors is { Count: > 0 } && _server.Content is { } contentSearch)
                dbChanges += contentSearch.MergeSyncedContentVectors(remote.ContentVectors);

            if (remote.MediaMeta is { Count: > 0 })
                dbChanges += MergeRemoteMediaMeta(remote.MediaMeta);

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

        return (favChanges, peopleChanges, dbChanges);
    }

    internal sealed record MeshMediaMetaDbRow(
        string MediaKey,
        string? TakenAt,
        double? Latitude,
        double? Longitude,
        string? Make,
        string? Model,
        long UpdatedAtMs,
        int Deleted);

    internal sealed record LocalMediaMetaDeltaRow(
        string RelPath,
        string? TakenAt,
        double? Latitude,
        double? Longitude,
        string? Make,
        string? Model,
        long PrevUpdatedAtMs);

    private int RefreshMeshMediaMeta()
    {
        if (_server.Library is not { } library)
            return 0;

        using var conn = library.Database.Open();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var toUpsert = new List<MeshMediaMetaDbRow>();
        foreach (var row in conn.Query<LocalMediaMetaDeltaRow>("""
            SELECT m.rel_path AS RelPath, m.taken_at AS TakenAt, m.latitude AS Latitude, m.longitude AS Longitude, m.make AS Make, m.model AS Model, COALESCE(mm.updated_at_ms, 0) AS PrevUpdatedAtMs
            FROM media m
            LEFT JOIN mesh_media_meta mm ON mm.media_key = m.rel_path
            WHERE m.width > 0
              AND (mm.media_key IS NULL OR mm.deleted != 0
                   OR mm.taken_at IS NOT m.taken_at
                   OR mm.latitude IS NOT m.latitude
                   OR mm.longitude IS NOT m.longitude
                   OR mm.make IS NOT m.make
                   OR mm.model IS NOT m.model)
            """))
        {
            var ts = Math.Max(nowMs, row.PrevUpdatedAtMs + 1);
            toUpsert.Add(new MeshMediaMetaDbRow(row.RelPath, row.TakenAt, row.Latitude, row.Longitude, row.Make, row.Model, ts, 0));
        }

        if (toUpsert.Count > 0)
        {
            using var tx = conn.BeginTransaction();
            conn.Execute("""
                INSERT OR REPLACE INTO mesh_media_meta(media_key, taken_at, latitude, longitude, make, model, updated_at_ms, deleted)
                VALUES (@MediaKey, @TakenAt, @Latitude, @Longitude, @Make, @Model, @UpdatedAtMs, @Deleted)
                """, toUpsert, tx);
            tx.Commit();
        }

        return toUpsert.Count;
    }

    private (List<MeshMediaMetaRecord> Items, long LastUpdatedAtMs, string LastMediaKey, bool HasMore) ExportLocalMediaMetaPage(
        long afterUpdatedAtMs,
        string afterMediaKey,
        int limit,
        int maxBytes = 1_000_000)
    {
        if (_server.Library is not { } library)
            return ([], afterUpdatedAtMs, afterMediaKey ?? "", false);

        var clampedLimit = Math.Clamp(limit, 1, 2000);
        var fetchLimit = clampedLimit + 1;
        using var conn = library.Database.Open();
        var rows = conn.Query<MeshMediaMetaDbRow>("""
            SELECT media_key AS MediaKey, taken_at AS TakenAt, latitude AS Latitude, longitude AS Longitude, make AS Make, model AS Model, updated_at_ms AS UpdatedAtMs, deleted AS Deleted
            FROM mesh_media_meta
            WHERE (updated_at_ms > @AfterTs OR (updated_at_ms = @AfterTs AND media_key COLLATE NOCASE > @AfterKey))
            ORDER BY updated_at_ms ASC, media_key COLLATE NOCASE ASC
            LIMIT @FetchLimit
            """, new { AfterTs = afterUpdatedAtMs, AfterKey = afterMediaKey ?? "", FetchLimit = fetchLimit }).AsList();

        var items = new List<MeshMediaMetaRecord>(Math.Min(rows.Count, clampedLimit));
        var approxBytes = 0;
        var hasMore = false;
        var lastTs = afterUpdatedAtMs;
        var lastKey = afterMediaKey ?? "";

        foreach (var r in rows)
        {
            var est = r.MediaKey.Length + (r.TakenAt?.Length ?? 0) + (r.Make?.Length ?? 0) + (r.Model?.Length ?? 0) + 128;
            if (items.Count >= clampedLimit || (items.Count > 0 && approxBytes + est > maxBytes))
            {
                hasMore = true;
                break;
            }
            items.Add(new MeshMediaMetaRecord(r.MediaKey, r.TakenAt, r.Latitude, r.Longitude, r.Make, r.Model, r.Deleted != 0, r.UpdatedAtMs));
            approxBytes += est;
            lastTs = r.UpdatedAtMs;
            lastKey = r.MediaKey;
        }

        return (items, lastTs, lastKey, hasMore);
    }

    private List<MeshMediaMetaRecord> ExportLocalMediaMeta()
    {
        if (_server.Library is not { } library)
            return [];

        RefreshMeshMediaMeta();
        using var conn = library.Database.Open();
        return conn.Query<MeshMediaMetaDbRow>(
                "SELECT media_key AS MediaKey, taken_at AS TakenAt, latitude AS Latitude, longitude AS Longitude, make AS Make, model AS Model, updated_at_ms AS UpdatedAtMs, deleted AS Deleted FROM mesh_media_meta ORDER BY media_key COLLATE NOCASE")
            .Select(r => new MeshMediaMetaRecord(r.MediaKey, r.TakenAt, r.Latitude, r.Longitude, r.Make, r.Model, r.Deleted != 0, r.UpdatedAtMs))
            .ToList();
    }

    private int MergeRemoteMediaMeta(IReadOnlyList<MeshMediaMetaRecord> incoming)
    {
        if (_server.Library is not { } library || incoming.Count == 0)
            return 0;

        var changed = 0;
        using var conn = library.Database.Open();
        using var tx = conn.BeginTransaction();
        foreach (var rec in incoming)
        {
            if (string.IsNullOrWhiteSpace(rec.MediaKey))
                continue;
            var row = new MeshMediaMetaDbRow(
                rec.MediaKey,
                rec.TakenAt,
                rec.Latitude,
                rec.Longitude,
                rec.Make,
                rec.Model,
                rec.UpdatedAtMs > 0 ? rec.UpdatedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                rec.Deleted ? 1 : 0);
            changed += conn.Execute("""
                INSERT INTO mesh_media_meta(media_key, taken_at, latitude, longitude, make, model, updated_at_ms, deleted)
                VALUES (@MediaKey, @TakenAt, @Latitude, @Longitude, @Make, @Model, @UpdatedAtMs, @Deleted)
                ON CONFLICT(media_key) DO UPDATE SET
                    taken_at = excluded.taken_at,
                    latitude = excluded.latitude,
                    longitude = excluded.longitude,
                    make = excluded.make,
                    model = excluded.model,
                    updated_at_ms = excluded.updated_at_ms,
                    deleted = excluded.deleted
                WHERE excluded.updated_at_ms > mesh_media_meta.updated_at_ms
                """, row, tx);
        }
        tx.Commit();

        return changed;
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
    /// (idempotently) and applies remote revocations.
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
                _server.Sync.RemoveDeviceStatus(id);
                OnDeviceRevoked(id);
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
        var localConfig = GetLocalPhoneSyncConfig();
        var activeKeys = localConfig.Folders
            .Where(f => f.DirectoryExists && f.MarkerValid)
            .Select(f => BuildPhoneFolderBaselineKey(f.PhoneDeviceId, f.Category));
        PrunePhoneBaselinesNotInLocalSet(activeKeys);
        ScheduleBackgroundGossip();
        if (_server.Mesh.ListPeers().Count > 0)
            ScheduleBackgroundSync();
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
        ScheduleBackgroundSync();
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
        ScheduleBackgroundSync();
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

    private static async Task<(HttpStatusCode Status, TResp? Body)> GetJsonAsync<TResp>(
        HttpClient client,
        string url,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResp> respType,
        string bearerToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return (response.StatusCode, default);
        var parsed = await response.Content.ReadFromJsonAsync(respType, cancellationToken);
        return (response.StatusCode, parsed);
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

    private static async Task<(HttpStatusCode Status, TResp? Body)> PostGzipJsonAsync<TReq, TResp>(
        HttpClient client,
        string url,
        TReq body,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TReq> reqType,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResp> respType,
        string bearerToken,
        CancellationToken cancellationToken)
    {
        using var compressed = new MemoryStream();
        await using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            await JsonSerializer.SerializeAsync(gzip, body, reqType, cancellationToken);
        }

        using var content = new ByteArrayContent(compressed.GetBuffer(), 0, (int)compressed.Length);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        content.Headers.ContentEncoding.Add("gzip");

        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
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

    private MeshPeerSyncCursor GetPeerCursorCopy(string peerDeviceId)
    {
        lock (_cursorsGate)
        {
            if (_cursors.Peers.TryGetValue(peerDeviceId, out var c))
            {
                return new MeshPeerSyncCursor
                {
                    PushScope = c.PushScope,
                    PullScope = c.PullScope,
                    JournalPushFavoritesMs = c.JournalPushFavoritesMs,
                    JournalPushPeopleMs = c.JournalPushPeopleMs,
                    JournalPullFavoritesMs = c.JournalPullFavoritesMs,
                    JournalPullPeopleMs = c.JournalPullPeopleMs,
                    PushFacesTs = c.PushFacesTs,
                    PushFacesKey = c.PushFacesKey,
                    PushVectorsTs = c.PushVectorsTs,
                    PushVectorsKey = c.PushVectorsKey,
                    PushMetaTs = c.PushMetaTs,
                    PushMetaKey = c.PushMetaKey,
                    PushSeedFacesTs = c.PushSeedFacesTs,
                    PushSeedPathsHash = c.PushSeedPathsHash,
                    PullFacesTs = c.PullFacesTs,
                    PullFacesKey = c.PullFacesKey,
                    PullVectorsTs = c.PullVectorsTs,
                    PullVectorsKey = c.PullVectorsKey,
                    PullMetaTs = c.PullMetaTs,
                    PullMetaKey = c.PullMetaKey,
                    PullSeedFacesTs = c.PullSeedFacesTs,
                    PullSeedPathsHash = c.PullSeedPathsHash,
                };
            }
            return new MeshPeerSyncCursor();
        }
    }

    private void SavePeerCursor(string peerDeviceId, MeshPeerSyncCursor cursor)
    {
        lock (_cursorsGate)
        {
            _cursors.Peers[peerDeviceId] = new MeshPeerSyncCursor
            {
                PushScope = cursor.PushScope,
                PullScope = cursor.PullScope,
                JournalPushFavoritesMs = cursor.JournalPushFavoritesMs,
                JournalPushPeopleMs = cursor.JournalPushPeopleMs,
                JournalPullFavoritesMs = cursor.JournalPullFavoritesMs,
                JournalPullPeopleMs = cursor.JournalPullPeopleMs,
                PushFacesTs = cursor.PushFacesTs,
                PushFacesKey = cursor.PushFacesKey,
                PushVectorsTs = cursor.PushVectorsTs,
                PushVectorsKey = cursor.PushVectorsKey,
                PushMetaTs = cursor.PushMetaTs,
                PushMetaKey = cursor.PushMetaKey,
                PushSeedFacesTs = cursor.PushSeedFacesTs,
                PushSeedPathsHash = cursor.PushSeedPathsHash,
                PullFacesTs = cursor.PullFacesTs,
                PullFacesKey = cursor.PullFacesKey,
                PullVectorsTs = cursor.PullVectorsTs,
                PullVectorsKey = cursor.PullVectorsKey,
                PullMetaTs = cursor.PullMetaTs,
                PullMetaKey = cursor.PullMetaKey,
                PullSeedFacesTs = cursor.PullSeedFacesTs,
                PullSeedPathsHash = cursor.PullSeedPathsHash,
            };
            Directory.CreateDirectory(Path.GetDirectoryName(_cursorsPath)!);
            SharedDataFile.WriteAllTextAtomic(
                _cursorsPath,
                JsonSerializer.Serialize(_cursors, CoreJsonContext.Default.MeshSyncCursorsData));
        }
    }

    private static MeshSyncCursorsData LoadCursors(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllText(path), CoreJsonContext.Default.MeshSyncCursorsData) ?? new MeshSyncCursorsData()
                : new MeshSyncCursorsData();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new MeshSyncCursorsData();
        }
    }

    private void SaveRootBaselinesLocked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_rootBaselinesPath)!);
        SharedDataFile.WriteAllTextAtomic(
            _rootBaselinesPath,
            JsonSerializer.Serialize(_rootBaselines, CoreJsonContext.Default.MeshRootSyncBaselinesData));
    }

    private static MeshRootSyncBaselinesData LoadRootBaselines(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllText(path), CoreJsonContext.Default.MeshRootSyncBaselinesData) ?? new MeshRootSyncBaselinesData()
                : new MeshRootSyncBaselinesData();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new MeshRootSyncBaselinesData();
        }
    }

    private void SavePhoneBaselinesLocked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_phoneBaselinesPath)!);
        SharedDataFile.WriteAllTextAtomic(
            _phoneBaselinesPath,
            JsonSerializer.Serialize(_phoneBaselines, CoreJsonContext.Default.MeshPhoneSyncBaselinesData));
    }

    private static MeshPhoneSyncBaselinesData LoadPhoneBaselines(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllText(path), CoreJsonContext.Default.MeshPhoneSyncBaselinesData) ?? new MeshPhoneSyncBaselinesData()
                : new MeshPhoneSyncBaselinesData();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new MeshPhoneSyncBaselinesData();
        }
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
