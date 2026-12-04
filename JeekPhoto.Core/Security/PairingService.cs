using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace JeekPhoto.Core.Security;

public sealed record ServerAddresses(IReadOnlyList<string> LanHosts, string? PublicHost)
{
    /// <summary>LAN addresses first, followed by the public address when configured.</summary>
    public IReadOnlyList<string> AllHosts =>
        PublicHost is { Length: > 0 } pub
            ? LanHosts.Concat([pub]).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : LanHosts;
}

public sealed record PairingOffer(
    string Uri,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<string> Hosts,
    IReadOnlyList<string>? LanHosts = null,
    string? PublicHost = null);

/// <summary>
/// One-time pairing codes shown as a QR code in the management window. A code is valid for ten
/// minutes and for one phone; showing a new code invalidates the previous one. The QR code also
/// carries the server addresses and the certificate fingerprint the phone pins.
/// </summary>
public sealed class PairingService(DeviceStore devices)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private string? _code;
    private DateTimeOffset _expiresAt;

    public bool HasActiveCode
    {
        get
        {
            lock (_gate)
                return _code is not null && DateTimeOffset.Now < _expiresAt;
        }
    }

    public PairingOffer CreateOffer(string serverName, IReadOnlyList<string> hosts, string fingerprint)
    {
        var lanHosts = hosts.Where(IsLanHost).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var externalHosts = hosts.Where(h => !IsLanHost(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var orderedHosts = lanHosts.Concat(externalHosts).ToList();
        var code = DeviceStore.Base64Url(RandomNumberGenerator.GetBytes(16));
        var expiresAt = DateTimeOffset.Now + Lifetime;
        lock (_gate)
        {
            _code = code;
            _expiresAt = expiresAt;
        }

        var uri = new StringBuilder("jeekphoto://pair?v=1")
            .Append("&n=").Append(Uri.EscapeDataString(serverName))
            .Append("&h=").Append(Uri.EscapeDataString(string.Join(',', orderedHosts)))
            .Append("&fp=").Append(fingerprint)
            .Append("&c=").Append(code)
            .ToString();
        return new PairingOffer(uri, expiresAt, orderedHosts, lanHosts, externalHosts.FirstOrDefault());
    }

    public void Cancel()
    {
        lock (_gate)
            _code = null;
    }

    /// <summary>Consumes the active code and creates a device; null when the code is wrong or expired.</summary>
    public (PairedDevice Device, string Token)? Redeem(string code, string deviceName)
    {
        lock (_gate)
        {
            if (_code is null || DateTimeOffset.Now >= _expiresAt
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(code), Encoding.UTF8.GetBytes(_code)))
            {
                return null;
            }

            _code = null;
        }

        return devices.Add(deviceName);
    }

    /// <summary>
    /// Current LAN IPv4 addresses (from active adapters with a default gateway) and the configured
    /// public host (DDNS), returned separately so clients always prefer LAN before touching the WAN.
    /// </summary>
    public static ServerAddresses GetAddresses(ServerSettings settings, int port)
    {
        var lanHosts = new List<string>();
        // Only adapters with a default gateway: the real LAN, not Hyper-V, WSL or VPN adapters.
        var networks = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                        && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                        && n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                                         && !g.Address.Equals(IPAddress.Any)));
        foreach (var network in networks)
        {
            foreach (var address in network.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(address.Address)
                    && !address.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                {
                    lanHosts.Add($"{address.Address}:{port}");
                }
            }
        }

        var publicHost = !string.IsNullOrWhiteSpace(settings.PublicHost)
            ? $"{settings.PublicHost.Trim()}:{(settings.PublicPort > 0 ? settings.PublicPort : port)}"
            : null;
        return new ServerAddresses(
            lanHosts.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            publicHost);
    }

    /// <summary>
    /// Addresses a phone can try, in order: this computer's LAN IPv4 addresses first, then the
    /// public host (DDNS), so a phone on the same LAN connects directly without hitting the WAN.
    /// </summary>
    public static IReadOnlyList<string> CandidateHosts(ServerSettings settings, int port) =>
        GetAddresses(settings, port).AllHosts;

    /// <summary>True when hostPort points to a local/LAN/loopback address rather than a public WAN host.</summary>
    public static bool IsLanHost(string hostPort)
    {
        if (string.IsNullOrWhiteSpace(hostPort))
            return false;
        var host = ExtractHostPart(hostPort.Trim());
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

    private static string ExtractHostPart(string hostPort)
    {
        if (hostPort.StartsWith('['))
        {
            var end = hostPort.IndexOf(']');
            return end > 1 ? hostPort[1..end] : "";
        }

        var colon = hostPort.LastIndexOf(':');
        return colon > 0 && hostPort.IndexOf(':') == colon ? hostPort[..colon] : hostPort;
    }
}
