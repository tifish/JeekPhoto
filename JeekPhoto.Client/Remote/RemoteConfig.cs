using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JeekTools;

namespace JeekPhoto.Client.Remote;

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

    /// <summary>Disk cache for thumbnails and images, in GB; thumbnails get 40% of it.</summary>
    public double CacheLimitGb { get; set; } = 4;

    /// <summary>The device token, DPAPI-protected, base64.</summary>
    public string ProtectedToken { get; set; } = "";

    /// <summary>The token in clear; never written to the file.</summary>
    [JsonIgnore]
    public string Token
    {
        get
        {
            try
            {
                return ProtectedToken.Length == 0 ? ""
                    : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedToken), Entropy, DataProtectionScope.CurrentUser));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                return "";
            }
        }
        set => ProtectedToken = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser));
    }

    private static readonly byte[] Entropy = "JeekPhotoViewer.Token"u8.ToArray();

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

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SharedDataFile.WriteAllTextAtomic(path, JsonSerializer.Serialize(this, ClientJsonContext.Default.RemoteConfig));
    }
}
