using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Jeek.Avalonia.Localization;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekTools;
using JeekTools.Sync;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Client.Remote;

/// <summary>
/// Everything that talks to the paired server, like the phone's connection: requests go to
/// whichever advertised address answers first (LAN at home, the public host outside), the
/// last good one gets a head start, and while offline the addresses are tried again every ten
/// seconds and whenever the network changes. Only the paired certificate is trusted.
/// </summary>
public sealed class ServerConnection : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ServerConnection));

    private readonly RemoteConfig _config;
    private readonly Action _saveConfig;
    private readonly Lock _configGate = new();
    private readonly SemaphoreSlim _selectGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly HttpClient _lanProbeClient;
    private readonly HttpClient _probeClient;
    private volatile string? _host;
    private volatile bool _isLan;
    private volatile bool _tokenRevoked;
    private volatile bool _manualPinnedForCurrentNetwork;
    private volatile bool _pendingLanAutoSwitch;
    private volatile bool _autoSwitchTriggered;
    private Func<bool>? _canAutoSwitchWhenConnected;
    private ConnectionStatus _status = ConnectionStatus.Connecting;

    public ServerConnection(RemoteConfig config, Action saveConfig, bool manualPinnedForCurrentNetwork = false)
    {
        _config = config;
        _saveConfig = saveConfig;
        _manualPinnedForCurrentNetwork = manualPinnedForCurrentNetwork;
        Client = new HttpClient(CreateHandler(config.Fingerprint, TimeSpan.FromSeconds(8)))
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        _lanProbeClient = new HttpClient(CreateHandler(config.Fingerprint, TimeSpan.FromMilliseconds(1200)))
        {
            Timeout = TimeSpan.FromMilliseconds(1600),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        _probeClient = new HttpClient(CreateHandler(config.Fingerprint, TimeSpan.FromSeconds(4)))
        {
            Timeout = TimeSpan.FromSeconds(6),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        _ = Task.Run(LoopAsync);
    }

    /// <summary>One HTTP/2 connection pool for lists, images and video, pinned to the server's certificate.</summary>
    public HttpClient Client { get; }

    public RemoteConfig Config => _config;

    public string Token => _config.Token;

    public ConnectionStatus Status => _status;

    /// <summary>The address in use, "host:port".</summary>
    public string? Host => _host;

    public bool IsLan => _isLan;

    public string? LastDiagnostics => _lastDiagnostics;

    private volatile string? _lastDiagnostics;

    public event Action? StatusChanged;

    /// <summary>Fired when automatic Mesh routing found a better reachable desktop server (LAN peer or WAN fallback).</summary>
    public event Action<RemoteConfig>? AutoSwitchRequested;

    public void SetCanAutoSwitchWhenConnected(Func<bool>? predicate) => _canAutoSwitchWhenConnected = predicate;

    public void CheckPreferLanIfNeeded()
    {
        if (!_pendingLanAutoSwitch || _stop.IsCancellationRequested || _autoSwitchTriggered)
            return;
        if (_status != ConnectionStatus.Connected || _isLan || _manualPinnedForCurrentNetwork)
        {
            _pendingLanAutoSwitch = false;
            return;
        }
        if (_canAutoSwitchWhenConnected?.Invoke() == false)
            return;
        _pendingLanAutoSwitch = false;
        var token = _stop.Token;
        _ = Task.Run(() => TryPreferLanAsync(token), token);
    }

    /// <summary>A handler that trusts exactly the paired certificate, by its SHA-256, whatever the host name.</summary>
    public static SocketsHttpHandler CreateHandler(string fingerprint, TimeSpan connectTimeout)
    {
        var handler = JeekTools.Sync.TlsPinning.CreatePinnedHttpHandler(fingerprint, connectTimeout);
        handler.AutomaticDecompression = DecompressionMethods.All;
        handler.EnableMultipleHttp2Connections = true;
        handler.PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2);
        return handler;
    }

    private void SetStatus(ConnectionStatus status)
    {
        if (_status == status)
            return;
        _status = status;
        StatusChanged?.Invoke();
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        _manualPinnedForCurrentNetwork = false;
        _pendingLanAutoSwitch = false;
        Reconnect();
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        _manualPinnedForCurrentNetwork = false;
        _pendingLanAutoSwitch = false;
        if (e.IsAvailable)
            Reconnect();
    }

    /// <summary>Races the addresses again now (network changed, user asked).</summary>
    public void Reconnect()
    {
        if (_stop.IsCancellationRequested)
            return;
        _host = null;
        _tokenRevoked = false;
        SetStatus(ConnectionStatus.Connecting);
        var token = _stop.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await SelectHostAsync(force: true, token);
            }
            catch (Exception)
            {
                // Offline; the loop keeps trying.
            }
        }, token);
    }

    private async Task LoopAsync()
    {
        try
        {
            await SelectHostAsync(force: false, _stop.Token);
        }
        catch (Exception)
        {
        }

        var ticks = 0;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(10_000, _stop.Token);
                if (_autoSwitchTriggered)
                    return;
                if (_status == ConnectionStatus.Offline)
                {
                    await SelectHostAsync(force: true, _stop.Token);
                }
                else if (_status == ConnectionStatus.Connected && !_isLan && !_manualPinnedForCurrentNetwork && ++ticks % 3 == 0)
                {
                    await TryPreferLanAsync(_stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
            }
        }
    }

    private async Task TryPreferLanAsync(CancellationToken cancellationToken)
    {
        if (!await _selectGate.WaitAsync(0, cancellationToken))
            return;
        try
        {
            if (_autoSwitchTriggered || _status != ConnectionStatus.Connected || _isLan)
                return;
            List<string> lanHosts;
            string fingerprint;
            lock (_configGate)
            {
                (lanHosts, _) = PartitionHosts(_config);
                fingerprint = _config.Fingerprint;
            }
            var lanWinner = await RaceAsync(lanHosts, _lanProbeClient, staggerMs: 50, isLan: true, attempts: null, cancellationToken);
            if (lanWinner is null && MeshTrust.IsValidHex64(fingerprint))
                lanWinner = await ProbeDiscoveredLanForCurrentAsync(fingerprint, lanHosts, attempts: null, cancellationToken);
            if (lanWinner is not null)
            {
                _host = lanWinner;
                _isLan = true;
                lock (_configGate)
                {
                    if (!string.Equals(lanWinner, _config.LastHost, StringComparison.OrdinalIgnoreCase))
                    {
                        _config.LastHost = lanWinner;
                        _saveConfig();
                    }
                }
                StatusChanged?.Invoke();
                return;
            }

            if (_manualPinnedForCurrentNetwork)
                return;
            if (_canAutoSwitchWhenConnected?.Invoke() == false)
            {
                _pendingLanAutoSwitch = true;
                return;
            }
            await TryAutoSwitchAsync(MeshFallbackTier.Lan, cancellationToken);
        }
        catch
        {
        }
        finally
        {
            _selectGate.Release();
        }
    }

    private async Task<string?> ProbeDiscoveredLanForCurrentAsync(
        string fingerprint,
        List<string> alreadyTried,
        ConcurrentBag<HostAttempt>? attempts,
        CancellationToken cancellationToken)
    {
        try
        {
            var reply = await LanDiscoveryBeacon.ProbeAsync("jeekphoto", fingerprint[..Math.Min(16, fingerprint.Length)], TimeSpan.FromMilliseconds(700), cancellationToken: cancellationToken);
            if (reply is null || reply.Hosts.Count == 0)
            {
                attempts?.Add(new HostAttempt("局域网发现", true, "未发现同指纹节点"));
                return null;
            }
            var fresh = reply.Hosts
                .Where(h => IsLanHost(h) && !alreadyTried.Contains(h, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (fresh.Count == 0)
                return null;
            return await RaceAsync(fresh, _lanProbeClient, staggerMs: 50, isLan: true, attempts: attempts, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            attempts?.Add(new HostAttempt("局域网发现", true, ErrorDiagnostics.DescribeException(ex)));
            return null;
        }
    }

    private async Task<bool> TryAutoSwitchAsync(MeshFallbackTier tier, CancellationToken cancellationToken)
    {
        if (_manualPinnedForCurrentNetwork || _autoSwitchTriggered)
            return false;
        RemoteConfig snapshot;
        lock (_configGate)
        {
            if (_config.MeshServers.Count <= 1)
                return false;
            _config.SyncActiveServerToken();
            snapshot = _config;
        }

        var next = await MeshAutoSwitch.TryFindReachablePeerAsync(snapshot, tier, Environment.MachineName, cancellationToken: cancellationToken);
        if (next is null || _manualPinnedForCurrentNetwork || _autoSwitchTriggered || _stop.IsCancellationRequested)
            return false;
        _autoSwitchTriggered = true;
        AutoSwitchRequested?.Invoke(next);
        return true;
    }

    /// <summary>The address to use; races them when there is none (or <paramref name="force"/>).</summary>
    public async Task<string> SelectHostAsync(bool force, CancellationToken cancellationToken)
    {
        await _selectGate.WaitAsync(cancellationToken);
        try
        {
            if (_autoSwitchTriggered)
                throw new PhotoSourceException(Localizer.Get(LocKeys.Remote_Unreachable, _config.ServerName));
            if (!force && _host is { } current)
                return current;
            SetStatus(ConnectionStatus.Connecting);
            _tokenRevoked = false;
            List<string> lanHosts, externalHosts;
            string fingerprint;
            lock (_configGate)
            {
                (lanHosts, externalHosts) = PartitionHosts(_config);
                fingerprint = _config.Fingerprint;
            }

            var attempts = new ConcurrentBag<HostAttempt>();

            // Stage 1: probe active server LAN addresses (+ UDP LAN discovery on DHCP IP change).
            var winner = await RaceAsync(lanHosts, _lanProbeClient, staggerMs: 50, isLan: true, attempts: attempts, cancellationToken);
            if (winner is null && MeshTrust.IsValidHex64(fingerprint))
                winner = await ProbeDiscoveredLanForCurrentAsync(fingerprint, lanHosts, attempts, cancellationToken);

            // Stage 2: probe other Mesh servers on LAN (office/home Wi-Fi auto-switch).
            if (winner is null && await TryAutoSwitchAsync(MeshFallbackTier.Lan, cancellationToken))
                throw new OperationCanceledException("Auto-switched to LAN mesh peer.");

            // Stage 3: fall back to active server external addresses.
            if (winner is null)
            {
                winner = await RaceAsync(externalHosts, _probeClient, staggerMs: 150, isLan: false, attempts: attempts, cancellationToken);
                if (winner is not null)
                {
                    List<string> newlyDiscoveredLan;
                    lock (_configGate)
                    {
                        newlyDiscoveredLan = (_config.LanHosts ?? [])
                            .Where(h => !lanHosts.Contains(h, StringComparer.OrdinalIgnoreCase))
                            .ToList();
                    }
                    if (newlyDiscoveredLan.Count > 0)
                    {
                        var lanWinner = await RaceAsync(newlyDiscoveredLan, _lanProbeClient, staggerMs: 50, isLan: true, attempts: attempts, cancellationToken);
                        if (lanWinner is not null)
                            winner = lanWinner;
                    }
                }
            }

            // Stage 4: fall back to other Mesh servers' public external addresses.
            if (winner is null && await TryAutoSwitchAsync(MeshFallbackTier.External, cancellationToken))
                throw new OperationCanceledException("Auto-switched to external mesh peer.");

            if (winner is null)
            {
                _host = null;
                _isLan = false;
                var attemptList = attempts.ToList();
                var baseSummary = _tokenRevoked
                    ? Localizer.Get(LocKeys.Remote_TokenRevoked)
                    : Localizer.Get(LocKeys.Remote_Unreachable, _config.ServerName);
                _lastDiagnostics = ErrorDiagnostics.FormatDetails(
                    operation: "探测服务器地址 (GET /api/v1/status)",
                    target: _config.ServerName,
                    attempts: attemptList);
                SetStatus(ConnectionStatus.Offline);
                throw new PhotoSourceException($"{baseSummary}\n{_lastDiagnostics}");
            }

            _lastDiagnostics = null;
            _host = winner;
            _isLan = IsLanHost(winner) || lanHosts.Contains(winner, StringComparer.OrdinalIgnoreCase);
            lock (_configGate)
            {
                _config.SyncActiveServerToken();
                if (!string.Equals(winner, _config.LastHost, StringComparison.OrdinalIgnoreCase))
                {
                    _config.LastHost = winner;
                    _saveConfig();
                }
            }

            SetStatus(ConnectionStatus.Connected);
            return winner;
        }
        finally
        {
            _selectGate.Release();
        }
    }

    public static bool IsLanHost(string hostPort)
    {
        if (string.IsNullOrWhiteSpace(hostPort))
            return false;
        var trimmed = hostPort.Trim();
        string host;
        if (trimmed.StartsWith('['))
        {
            var end = trimmed.IndexOf(']');
            host = end > 1 ? trimmed[1..end] : "";
        }
        else
        {
            var colon = trimmed.LastIndexOf(':');
            host = colon > 0 && trimmed.IndexOf(':') == colon ? trimmed[..colon] : trimmed;
        }

        if (host.Length == 0)
            return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!IPAddress.TryParse(host, out var ip))
            return false;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip))
            return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                   || (b[0] == 172 && b[1] is >= 16 and <= 31)
                   || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 169 && b[1] == 254)
                   || (b[0] == 100 && b[1] is >= 64 and <= 127);
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            return ip.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;
        }

        return false;
    }

    private static (List<string> LanHosts, List<string> ExternalHosts) PartitionHosts(RemoteConfig config)
    {
        var explicitLan = new HashSet<string>(config.LanHosts ?? [], StringComparer.OrdinalIgnoreCase);
        var lan = new List<string>();
        var external = new List<string>();

        void Add(string? candidate)
        {
            var trimmed = candidate?.Trim();
            if (string.IsNullOrEmpty(trimmed))
                return;
            if (explicitLan.Contains(trimmed) || IsLanHost(trimmed))
            {
                if (!lan.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    lan.Add(trimmed);
            }
            else if (!external.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                external.Add(trimmed);
            }
        }

        if (!string.IsNullOrWhiteSpace(config.LastHost) && (explicitLan.Contains(config.LastHost) || IsLanHost(config.LastHost)))
            Add(config.LastHost);
        foreach (var h in config.LanHosts ?? [])
            Add(h);
        foreach (var h in config.Hosts)
            Add(h);
        if (!string.IsNullOrWhiteSpace(config.LastHost) && !explicitLan.Contains(config.LastHost) && !IsLanHost(config.LastHost))
        {
            external.RemoveAll(h => h.Equals(config.LastHost.Trim(), StringComparison.OrdinalIgnoreCase));
            external.Insert(0, config.LastHost.Trim());
        }
        Add(config.PublicHost);
        Add(config.ManualHost);
        return (lan, external);
    }

    private async Task<string?> RaceAsync(
        IReadOnlyList<string> hosts,
        HttpClient probeClient,
        int staggerMs,
        bool isLan,
        ConcurrentBag<HostAttempt>? attempts,
        CancellationToken cancellationToken)
    {
        if (hosts.Count == 0)
            return null;
        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        race.CancelAfter(TimeSpan.FromSeconds(10));
        var tasks = hosts.Select((host, index) => ProbeAsync(host, index * staggerMs, probeClient, isLan, attempts, race.Token)).ToList();
        while (tasks.Count > 0)
        {
            var done = await Task.WhenAny(tasks);
            tasks.Remove(done);
            if (await done is { } winner)
            {
                await race.CancelAsync();
                return winner;
            }
        }

        return null;
    }

    private async Task<string?> ProbeAsync(
        string host,
        int delayMs,
        HttpClient probeClient,
        bool isLan,
        ConcurrentBag<HostAttempt>? attempts,
        CancellationToken cancellationToken)
    {
        try
        {
            if (delayMs > 0)
                await Task.Delay(delayMs, cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/api/v1/status");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.Token);
            using var response = await probeClient.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                _tokenRevoked = true;
                Log.ZLogWarning($"{host} refused this computer's token");
            }
            if (!response.IsSuccessStatusCode)
            {
                string? detail = null;
                try { detail = ErrorDiagnostics.ExtractHttpErrorDetail(await response.Content.ReadAsStringAsync(cancellationToken)); }
                catch { }
                var reason = detail is { Length: > 0 } ? $"HTTP {(int)response.StatusCode}: {detail}" : $"HTTP {(int)response.StatusCode}";
                attempts?.Add(new HostAttempt(host, isLan, reason));
                return null;
            }
            try
            {
                var status = await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.ServerStatus, cancellationToken);
                if (status is not null)
                    UpdateAdvertisedAddresses(status.LanHosts, status.PublicHost);
                var stopToken = _stop.Token;
                _ = Task.Run(() => GossipMeshAsync(host, stopToken), stopToken);
            }
            catch
            {
                // Older servers may omit LanHosts/PublicHost; the connection still succeeded.
            }

            return host;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            attempts?.Add(new HostAttempt(host, isLan, ErrorDiagnostics.DescribeException(ex)));
            return null;
        }
    }

    public Task RefreshMeshAsync(CancellationToken cancellationToken = default)
    {
        var host = _host;
        return string.IsNullOrEmpty(host) ? Task.CompletedTask : GossipMeshAsync(host, cancellationToken);
    }

    private async Task GossipMeshAsync(string host, CancellationToken cancellationToken)
    {
        string meshId, token, deviceId;
        List<MeshPeerDto> localDir;
        List<MeshRevocationDto> localRevoked;
        lock (_configGate)
        {
            meshId = _config.MeshId ?? "";
            token = _config.Token;
            deviceId = _config.DeviceId;
            if (string.IsNullOrEmpty(token))
                return;
            localDir = _config.MeshServers.Select(s => new MeshPeerDto(
                s.DeviceId, s.Name, "windows", "server", s.Fingerprint, [.. s.LanHosts],
                string.IsNullOrEmpty(s.PublicHost) ? null : s.PublicHost, s.UpdatedAtMs,
                string.IsNullOrEmpty(s.IntroducedBy) ? null : s.IntroducedBy)).ToList();
            localRevoked = [.. _config.MeshRevoked];
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/api/v1/mesh/gossip")
            {
                Content = JsonContent.Create(
                    new MeshGossipRequest(meshId, localDir, localRevoked, deviceId, Environment.MachineName),
                    ApiJsonContext.Default.MeshGossipRequest),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await _probeClient.SendAsync(req, cancellationToken);
            if (!resp.IsSuccessStatusCode)
                return;
            var gossip = await resp.Content.ReadFromJsonAsync(ApiJsonContext.Default.MeshGossipResponse, cancellationToken);
            if (gossip is null)
                return;
            lock (_configGate)
            {
                if (_config.MergeMeshDirectory(gossip.MeshId, gossip.MeshKey, gossip.Directory, gossip.Revoked, gossip.ServerName))
                    _saveConfig();
            }
        }
        catch
        {
            // Older servers may not support mesh gossip yet.
        }
    }

    private void UpdateAdvertisedAddresses(IReadOnlyList<string>? lanHosts, string? publicHost)
    {
        var nextLan = lanHosts?.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var nextPublic = publicHost?.Trim();
        lock (_configGate)
        {
            var changed = false;
            if (nextLan is not null && !nextLan.SequenceEqual(_config.LanHosts ?? [], StringComparer.OrdinalIgnoreCase))
            {
                _config.LanHosts = nextLan;
                changed = true;
            }

            if (nextPublic is not null && !string.Equals(nextPublic, _config.PublicHost, StringComparison.OrdinalIgnoreCase))
            {
                _config.PublicHost = nextPublic;
                changed = true;
            }

            if (changed)
                _saveConfig();
        }
    }

    /// <summary>
    /// Sends a request built for the current address, with the token. When the address stops
    /// answering (left home, server restarted) the addresses are raced once more and the request
    /// is sent again. While known to be offline it fails at once.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(Func<string, HttpRequestMessage> build,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, CancellationToken cancellationToken = default)
    {
        if (_host is null && _status == ConnectionStatus.Offline)
        {
            var baseMsg = _tokenRevoked
                ? Localizer.Get(LocKeys.Remote_TokenRevoked)
                : Localizer.Get(LocKeys.Remote_Unreachable, _config.ServerName);
            var diag = _lastDiagnostics;
            throw new PhotoSourceException(string.IsNullOrWhiteSpace(diag) ? baseMsg : $"{baseMsg}\n{diag}");
        }
        var host = _host ?? await SelectHostAsync(force: false, cancellationToken);
        var (response, retryable, firstError, reqDesc) = await TrySendToAsync(host, build, completion, cancellationToken);
        if (response is not null)
            return response;
        if (!retryable)
        {
            Reconnect();
            throw new PhotoSourceException(ErrorDiagnostics.Format(
                summary: Localizer.Get(LocKeys.Remote_Unreachable, _config.ServerName),
                operation: $"请求远端接口 ({reqDesc})",
                error: firstError,
                target: _config.ServerName,
                host: host), firstError);
        }

        string next;
        try
        {
            next = await SelectHostAsync(force: true, cancellationToken);
        }
        catch (PhotoSourceException) when (firstError is not null)
        {
            throw new PhotoSourceException(ErrorDiagnostics.Format(
                summary: Localizer.Get(LocKeys.Remote_Unreachable, _config.ServerName),
                operation: $"请求远端接口 ({reqDesc})",
                error: firstError,
                target: _config.ServerName,
                host: host,
                extra: string.IsNullOrWhiteSpace(_lastDiagnostics) ? null : [("重连探测", _lastDiagnostics!)]), firstError);
        }

        return await SendToAsync(next, build, completion, cancellationToken);
    }

    private static bool IsIdempotent(HttpMethod method) =>
        method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Put || method == HttpMethod.Options;

    private async Task<(HttpResponseMessage? Response, bool Retryable, Exception? Error, string RequestDesc)> TrySendToAsync(
        string host,
        Func<string, HttpRequestMessage> build,
        HttpCompletionOption completion,
        CancellationToken cancellationToken)
    {
        using var request = build($"https://{host}");
        var retryable = IsIdempotent(request.Method);
        var reqDesc = $"{request.Method} {request.RequestUri?.AbsolutePath ?? "/"}";
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.Token);
        try
        {
            var response = await Client.SendAsync(request, completion, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                response.Dispose();
                throw new PhotoSourceException(ErrorDiagnostics.Format(
                    summary: Localizer.Get(LocKeys.Remote_TokenRevoked),
                    operation: $"请求远端接口 ({reqDesc})",
                    target: _config.ServerName,
                    host: host,
                    extra: [("响应", "HTTP 401 Unauthorized")]));
            }

            return (response, retryable, null, reqDesc);
        }
        catch (HttpRequestException ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (retryable)
                return (null, true, ex, reqDesc);
            Reconnect();
            throw new PhotoSourceException(ErrorDiagnostics.Format(
                summary: Localizer.Get(LocKeys.Remote_Unreachable, _config.ServerName),
                operation: $"请求远端接口 ({reqDesc})",
                error: ex,
                target: _config.ServerName,
                host: host), ex);
        }
    }

    private async Task<HttpResponseMessage> SendToAsync(string host, Func<string, HttpRequestMessage> build, HttpCompletionOption completion,
        CancellationToken cancellationToken)
    {
        using var request = build($"https://{host}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.Token);
        var response = await Client.SendAsync(request, completion, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            throw new PhotoSourceException(Localizer.Get(LocKeys.Remote_TokenRevoked));
        }

        return response;
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        StatusChanged = null;
        AutoSwitchRequested = null;
        _stop.Cancel();
        Client.Dispose();
        _lanProbeClient.Dispose();
        _probeClient.Dispose();
    }
}
