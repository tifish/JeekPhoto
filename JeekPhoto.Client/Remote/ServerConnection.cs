using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using JeekTools;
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
    private readonly SemaphoreSlim _selectGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly HttpClient _probeClient;
    private volatile string? _host;
    private ConnectionStatus _status = ConnectionStatus.Connecting;

    public ServerConnection(RemoteConfig config, Action saveConfig)
    {
        _config = config;
        _saveConfig = saveConfig;
        Client = new HttpClient(CreateHandler(config.Fingerprint, TimeSpan.FromSeconds(8)))
        {
            Timeout = Timeout.InfiniteTimeSpan,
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
        _ = Task.Run(LoopAsync);
    }

    /// <summary>One HTTP/2 connection pool for lists, images and video, pinned to the server's certificate.</summary>
    public HttpClient Client { get; }

    public RemoteConfig Config => _config;

    public string Token => _config.Token;

    public ConnectionStatus Status => _status;

    /// <summary>The address in use, "host:port".</summary>
    public string? Host => _host;

    public event Action? StatusChanged;

    /// <summary>A handler that trusts exactly the paired certificate, by its SHA-256, whatever the host name.</summary>
    public static SocketsHttpHandler CreateHandler(string fingerprint, TimeSpan connectTimeout)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = connectTimeout,
            AutomaticDecompression = DecompressionMethods.All,
            EnableMultipleHttp2Connections = true,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            certificate is not null && Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())) == fingerprint.ToUpperInvariant();
        return handler;
    }

    private void SetStatus(ConnectionStatus status)
    {
        if (_status == status)
            return;
        _status = status;
        StatusChanged?.Invoke();
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => Reconnect();

    /// <summary>Races the addresses again now (network changed, user asked).</summary>
    public void Reconnect()
    {
        _host = null;
        SetStatus(ConnectionStatus.Connecting);
        _ = Task.Run(async () =>
        {
            try
            {
                await SelectHostAsync(force: true, CancellationToken.None);
            }
            catch (Exception)
            {
                // Offline; the loop keeps trying.
            }
        });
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

        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(10_000, _stop.Token);
                if (_status == ConnectionStatus.Offline)
                    await SelectHostAsync(force: true, _stop.Token);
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

    /// <summary>The address to use; races them when there is none (or <paramref name="force"/>).</summary>
    public async Task<string> SelectHostAsync(bool force, CancellationToken cancellationToken)
    {
        await _selectGate.WaitAsync(cancellationToken);
        try
        {
            if (!force && _host is { } current)
                return current;
            SetStatus(ConnectionStatus.Connecting);
            var hosts = new[] { _config.LastHost }.Where(h => h.Length > 0).Concat(_config.AllHosts).Distinct().ToList();
            var winner = await RaceAsync(hosts, cancellationToken);
            if (winner is null)
            {
                _host = null;
                SetStatus(ConnectionStatus.Offline);
                throw new PhotoSourceException($"无法连接服务器 {_config.ServerName}");
            }

            _host = winner;
            if (winner != _config.LastHost)
            {
                _config.LastHost = winner;
                _saveConfig();
            }

            SetStatus(ConnectionStatus.Connected);
            return winner;
        }
        finally
        {
            _selectGate.Release();
        }
    }

    private async Task<string?> RaceAsync(IReadOnlyList<string> hosts, CancellationToken cancellationToken)
    {
        if (hosts.Count == 0)
            return null;
        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        race.CancelAfter(TimeSpan.FromSeconds(10));
        // Earlier addresses get a small head start, so a working LAN address wins ties.
        var attempts = hosts.Select((host, index) => ProbeAsync(host, index * 150, race.Token)).ToList();
        while (attempts.Count > 0)
        {
            var done = await Task.WhenAny(attempts);
            attempts.Remove(done);
            if (await done is { } winner)
            {
                await race.CancelAsync();
                return winner;
            }
        }

        return null;
    }

    private async Task<string?> ProbeAsync(string host, int delayMs, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delayMs, cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/api/v1/status");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.Token);
            using var response = await _probeClient.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                Log.ZLogWarning($"{host} refused this computer's token");
            return response.IsSuccessStatusCode ? host : null;
        }
        catch (Exception)
        {
            return null;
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
            throw new PhotoSourceException($"无法连接服务器 {_config.ServerName}");
        var host = _host ?? await SelectHostAsync(force: false, cancellationToken);
        try
        {
            return await SendToAsync(host, build, completion, cancellationToken);
        }
        catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested)
        {
            var next = await SelectHostAsync(force: true, cancellationToken);
            return await SendToAsync(next, build, completion, cancellationToken);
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
            throw new PhotoSourceException("服务器不再接受这台电脑（配对已被吊销），请在设置里重新配对。");
        }

        return response;
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _stop.Cancel();
        Client.Dispose();
        _probeClient.Dispose();
    }
}
