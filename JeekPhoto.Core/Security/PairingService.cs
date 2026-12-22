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
    private bool _ephemeral;

    public bool HasActiveCode
    {
        get
        {
            lock (_gate)
                return _code is not null && DateTimeOffset.Now < _expiresAt;
        }
    }

    public PairingOffer CreateOffer(
        string serverName,
        IReadOnlyList<string> hosts,
        string fingerprint,
        IReadOnlyList<string>? explicitLanHosts = null,
        bool ephemeral = false)
    {
        var explicitLanSet = new HashSet<string>(explicitLanHosts ?? [], StringComparer.OrdinalIgnoreCase);
        bool IsLan(string h) => explicitLanSet.Contains(h) || IsLanHost(h);
        var lanHosts = hosts.Where(IsLan).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var externalHosts = hosts.Where(h => !IsLan(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var orderedHosts = lanHosts.Concat(externalHosts).ToList();
        var code = DeviceStore.Base64Url(RandomNumberGenerator.GetBytes(16));
        var expiresAt = DateTimeOffset.Now + Lifetime;
        lock (_gate)
        {
            _code = code;
            _expiresAt = expiresAt;
            _ephemeral = ephemeral;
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
        {
            _code = null;
            _ephemeral = false;
        }
    }

    /// <summary>Consumes the active code and creates a device; null when the code is wrong or expired.</summary>
    public (PairedDevice Device, string Token)? Redeem(
        string code,
        string deviceName,
        string? requestedDeviceId = null,
        string role = "phone")
    {
        bool ephemeral;
        lock (_gate)
        {
            if (_code is null || DateTimeOffset.Now >= _expiresAt
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(code), Encoding.UTF8.GetBytes(_code)))
            {
                return null;
            }

            _code = null;
            ephemeral = _ephemeral;
            _ephemeral = false;
        }

        return devices.AddOrAuthorize(requestedDeviceId, deviceName, source: "direct", role: role, ephemeral: ephemeral);
    }

    /// <summary>
    /// Current LAN addresses (manually configured in settings, or auto-detected IPv4 addresses from
    /// active adapters with a default gateway) and the configured public host (DDNS), returned
    /// separately so clients always prefer LAN before touching the WAN.
    /// </summary>
    public static ServerAddresses GetAddresses(ServerSettings settings, int port)
    {
        var lanHosts = !string.IsNullOrWhiteSpace(settings.LanHost)
            ? ParseConfiguredLanHosts(settings.LanHost, port)
            : DetectLanHosts(port);

        var publicHost = !string.IsNullOrWhiteSpace(settings.PublicHost)
            ? FormatHostPort(settings.PublicHost, settings.PublicPort > 0 ? settings.PublicPort : port)
            : null;
        return new ServerAddresses(
            lanHosts.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            publicHost);
    }

    public static List<string> DetectLanIps()
    {
        var ips = new List<string>();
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
                    ips.Add(address.Address.ToString());
                }
            }
        }

        return ips.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> DetectLanHosts(int port) =>
        DetectLanIps().Select(ip => $"{ip}:{port}").ToList();

    public static List<string> ParseConfiguredLanHosts(string raw, int defaultPort)
    {
        var result = new List<string>();
        foreach (var part in raw.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var formatted = FormatHostPort(part, defaultPort);
            if (!string.IsNullOrEmpty(formatted))
                result.Add(formatted);
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool TryValidateConfiguredLanHosts(string raw, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        foreach (var part in raw.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleaned = StripSchemeAndSlash(part);
            if (cleaned.Length == 0 || cleaned.Any(char.IsWhiteSpace) || cleaned.Contains('/'))
            {
                error = $"内网地址格式无效：{part}";
                return false;
            }

            if (cleaned.StartsWith('['))
            {
                var close = cleaned.IndexOf(']');
                if (close <= 1)
                {
                    error = $"内网地址格式无效：{part}";
                    return false;
                }

                if (close < cleaned.Length - 1)
                {
                    if (cleaned[close + 1] != ':' || !int.TryParse(cleaned[(close + 2)..], out var p) || p is <= 0 or >= 65536)
                    {
                        error = $"内网地址端口无效：{part}";
                        return false;
                    }
                }
            }
            else
            {
                var firstColon = cleaned.IndexOf(':');
                var lastColon = cleaned.LastIndexOf(':');
                if (firstColon == 0)
                {
                    error = $"内网地址格式无效：{part}";
                    return false;
                }

                if (firstColon >= 0)
                {
                    if (firstColon == lastColon)
                    {
                        if (!int.TryParse(cleaned[(lastColon + 1)..], out var p) || p is <= 0 or >= 65536)
                        {
                            error = $"内网地址端口无效：{part}";
                            return false;
                        }
                    }
                    else if (!IPAddress.TryParse(cleaned, out var ipv6) || ipv6.AddressFamily != AddressFamily.InterNetworkV6)
                    {
                        error = $"内网地址格式无效：{part}";
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private static string FormatHostPort(string raw, int defaultPort)
    {
        var cleaned = StripSchemeAndSlash(raw);
        if (cleaned.Length == 0)
            return "";
        if (cleaned.StartsWith('['))
        {
            var close = cleaned.IndexOf(']');
            return close > 0 && close < cleaned.Length - 1 && cleaned[close + 1] == ':'
                ? cleaned
                : $"{cleaned}:{defaultPort}";
        }

        var colon = cleaned.LastIndexOf(':');
        if (colon > 0 && cleaned.IndexOf(':') == colon)
            return cleaned;
        if (IPAddress.TryParse(cleaned, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            return $"[{cleaned}]:{defaultPort}";
        return $"{cleaned}:{defaultPort}";
    }

    private static string StripSchemeAndSlash(string raw)
    {
        var text = raw.Trim();
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            text = text[8..];
        else if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            text = text[7..];
        return text.TrimEnd('/');
    }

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
            return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;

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
