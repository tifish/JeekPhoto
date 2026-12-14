using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using JeekTools.Sync;

namespace JeekPhoto.Core.Security;

/// <summary>LAN server discovered via UDP <c>discover</c> probe (before pairing).</summary>
public sealed record LanDiscoveredServer(
    string Service,
    string ServerId,
    string Name,
    string Fingerprint,
    int Port,
    IReadOnlyList<string> Hosts,
    string Nonce);

/// <summary>
/// Zero-idle-traffic UDP LAN discovery responder for JeekPhoto.
/// Supports both:
/// 1) Paired-device IP recovery (<c>type="probe"</c> with <c>fpPrefix</c>, fully compatible with <see cref="LanDiscoveryBeacon"/>);
/// 2) Unpaired LAN server discovery (<c>type="discover"</c> from local LAN addresses) for 2-digit pairing.
/// </summary>
public sealed class PhotoLanDiscoveryBeacon : IDisposable
{
    public const int DefaultPort = LanDiscoveryBeacon.DefaultPort;
    public const string DefaultMulticastAddress = LanDiscoveryBeacon.DefaultMulticastAddress;

    private readonly string _service;
    private readonly string _fingerprint;
    private readonly Func<(string ServerId, string Name, int Port, IReadOnlyList<string> LanHosts)> _getAdvertisement;
    private readonly int _discoveryPort;
    private readonly int _secondaryDiscoveryPort;
    private readonly Action<string, Exception?>? _onWarning;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<UdpClient> _sockets = [];
    private readonly List<Task> _listenTasks = [];

    public PhotoLanDiscoveryBeacon(
        string service,
        string certificateFingerprint,
        Func<(string ServerId, string Name, int Port, IReadOnlyList<string> LanHosts)> getAdvertisement,
        int discoveryPort = DefaultPort,
        int secondaryDiscoveryPort = 0,
        Action<string, Exception?>? onWarning = null)
    {
        _service = service;
        _fingerprint = certificateFingerprint.Trim().ToLowerInvariant();
        _getAdvertisement = getAdvertisement;
        _discoveryPort = discoveryPort;
        _secondaryDiscoveryPort = secondaryDiscoveryPort > 0 && secondaryDiscoveryPort != discoveryPort
            ? secondaryDiscoveryPort
            : 0;
        _onWarning = onWarning;
    }

    public int DiscoveryPort => _discoveryPort;

    public int SecondaryDiscoveryPort => _secondaryDiscoveryPort;

    public bool IsListening => _sockets.Count > 0;

    public void Start()
    {
        if (_sockets.Count > 0)
            return;

        StartListener(_discoveryPort, joinMulticast: true);
        if (_secondaryDiscoveryPort > 0)
            StartListener(_secondaryDiscoveryPort, joinMulticast: false);
    }

    private void StartListener(int port, bool joinMulticast)
    {
        try
        {
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            if (joinMulticast)
            {
                try
                {
                    udp.JoinMulticastGroup(IPAddress.Parse(DefaultMulticastAddress));
                }
                catch
                {
                    // Broadcast/unicast still work even if multicast join fails on a machine with no active LAN NIC.
                }
            }

            _sockets.Add(udp);
            _listenTasks.Add(Task.Run(() => ListenLoopAsync(udp, _cts.Token)));
        }
        catch (Exception ex)
        {
            _onWarning?.Invoke($"Could not start LAN discovery beacon on UDP {port}", ex);
        }
    }

    private async Task ListenLoopAsync(UdpClient udp, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var received = await udp.ReceiveAsync(cancellationToken);
                if (received.Buffer.Length is < 2 or > 2048)
                    continue;

                var text = Encoding.UTF8.GetString(received.Buffer);
                var probe = JsonNode.Parse(text) as JsonObject;
                if (probe is null)
                    continue;

                var type = probe["type"]?.GetValue<string>() ?? "";
                var service = probe["service"]?.GetValue<string>() ?? "";
                if (!string.Equals(service, _service, StringComparison.OrdinalIgnoreCase))
                    continue;

                var nonce = probe["nonce"]?.GetValue<string>() ?? "";
                if (nonce.Length > 64)
                    nonce = nonce[..64];

                if (string.Equals(type, "probe", StringComparison.OrdinalIgnoreCase))
                {
                    var fpPrefix = (probe["fpPrefix"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
                    if (fpPrefix.Length < 8 || !_fingerprint.StartsWith(fpPrefix, StringComparison.Ordinal))
                        continue;

                    var (_, name, port, lanHosts) = _getAdvertisement();
                    var reply = BuildReplyObject("reply", serverId: null, name, port, lanHosts, nonce, includeLanPairing: false);
                    var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
                    await udp.SendAsync(bytes, received.RemoteEndPoint, cancellationToken);
                }
                else if (string.Equals(type, "discover", StringComparison.OrdinalIgnoreCase))
                {
                    if (!DownloadLinks.IsLocal(received.RemoteEndPoint.Address))
                        continue;

                    var (serverId, name, port, lanHosts) = _getAdvertisement();
                    var reply = BuildReplyObject("discover_reply", serverId, name, port, lanHosts, nonce, includeLanPairing: true);
                    var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
                    await udp.SendAsync(bytes, received.RemoteEndPoint, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Ignore malformed packets or transient socket errors.
            }
        }
    }

    private JsonObject BuildReplyObject(
        string replyType,
        string? serverId,
        string name,
        int port,
        IReadOnlyList<string> lanHosts,
        string nonce,
        bool includeLanPairing)
    {
        var hostsArray = new JsonArray();
        foreach (var h in lanHosts)
            hostsArray.Add((JsonNode?)JsonValue.Create(h));

        var reply = new JsonObject
        {
            ["type"] = replyType,
            ["service"] = _service,
            ["name"] = name,
            ["fp"] = _fingerprint,
            ["port"] = port,
            ["hosts"] = hostsArray,
            ["nonce"] = nonce,
        };
        if (!string.IsNullOrWhiteSpace(serverId))
            reply["serverId"] = serverId;
        if (includeLanPairing)
            reply["lanPairing"] = true;
        return reply;
    }

    /// <summary>Sends a LAN <c>discover</c> probe and collects matching servers (used by tests and Debug MCP).</summary>
    public static async Task<IReadOnlyList<LanDiscoveredServer>> DiscoverAsync(
        string service,
        TimeSpan timeout,
        int discoveryPort = DefaultPort,
        IPAddress? targetAddress = null,
        CancellationToken cancellationToken = default)
    {
        var nonce = Guid.NewGuid().ToString("N")[..12];
        var payload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["type"] = "discover",
            ["service"] = service,
            ["nonce"] = nonce,
        }.ToJsonString());

        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.EnableBroadcast = true;
        client.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        if (targetAddress is not null)
        {
            await client.SendAsync(payload, new IPEndPoint(targetAddress, discoveryPort), cancellationToken);
        }
        else
        {
            try { await client.SendAsync(payload, new IPEndPoint(IPAddress.Broadcast, discoveryPort), cancellationToken); } catch { }
            try { await client.SendAsync(payload, new IPEndPoint(IPAddress.Parse(DefaultMulticastAddress), discoveryPort), cancellationToken); } catch { }
        }

        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCts.CancelAfter(timeout);

        var discovered = new Dictionary<string, LanDiscoveredServer>(StringComparer.OrdinalIgnoreCase);
        while (!deadlineCts.IsCancellationRequested)
        {
            try
            {
                var received = await client.ReceiveAsync(deadlineCts.Token);
                var node = JsonNode.Parse(Encoding.UTF8.GetString(received.Buffer)) as JsonObject;
                if (node is null)
                    continue;
                if (!string.Equals(node["type"]?.GetValue<string>(), "discover_reply", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.Equals(node["service"]?.GetValue<string>(), service, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.Equals(node["nonce"]?.GetValue<string>(), nonce, StringComparison.Ordinal))
                    continue;

                var fp = (node["fp"]?.GetValue<string>() ?? "").Trim().ToUpperInvariant();
                var port = node["port"]?.GetValue<int>() ?? 0;
                if (fp.Length != 64 || port is <= 0 or > 65535)
                    continue;

                var serverId = (node["serverId"]?.GetValue<string>() ?? "").Trim();
                var name = (node["name"]?.GetValue<string>() ?? "").Trim();
                var hosts = new List<string>();
                var senderHost = $"{received.RemoteEndPoint.Address}:{port}";
                hosts.Add(senderHost);
                if (node["hosts"] is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        var h = item?.GetValue<string>()?.Trim();
                        if (!string.IsNullOrEmpty(h) && !hosts.Contains(h, StringComparer.OrdinalIgnoreCase))
                            hosts.Add(h);
                    }
                }

                var key = serverId.Length > 0 ? serverId : fp;
                discovered[key] = new LanDiscoveredServer(service, serverId, name, fp, port, hosts, nonce);
                if (targetAddress is not null)
                    break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore malformed packets.
            }
        }

        return discovered.Values.ToList();
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        foreach (var udp in _sockets)
        {
            try { udp.Dispose(); } catch { }
        }
        _sockets.Clear();
        _listenTasks.Clear();
        _cts.Dispose();
    }
}
