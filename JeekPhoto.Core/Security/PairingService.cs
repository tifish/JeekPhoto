using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace JeekPhoto.Core.Security;

public sealed record PairingOffer(string Uri, DateTimeOffset ExpiresAt, IReadOnlyList<string> Hosts);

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
        var code = DeviceStore.Base64Url(RandomNumberGenerator.GetBytes(16));
        var expiresAt = DateTimeOffset.Now + Lifetime;
        lock (_gate)
        {
            _code = code;
            _expiresAt = expiresAt;
        }

        var uri = new StringBuilder("jeekphoto://pair?v=1")
            .Append("&n=").Append(Uri.EscapeDataString(serverName))
            .Append("&h=").Append(Uri.EscapeDataString(string.Join(',', hosts)))
            .Append("&fp=").Append(fingerprint)
            .Append("&c=").Append(code)
            .ToString();
        return new PairingOffer(uri, expiresAt, hosts);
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
    /// Addresses a phone can try, in order: the public host (DDNS) first, then this computer's
    /// LAN IPv4 addresses, so a phone at home connects directly.
    /// </summary>
    public static IReadOnlyList<string> CandidateHosts(ServerSettings settings, int port)
    {
        var hosts = new List<string>();
        if (!string.IsNullOrWhiteSpace(settings.PublicHost))
            hosts.Add($"{settings.PublicHost.Trim()}:{(settings.PublicPort > 0 ? settings.PublicPort : port)}");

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
                    hosts.Add($"{address.Address}:{port}");
                }
            }
        }

        return hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
