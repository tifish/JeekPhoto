using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace JeekPhoto.Core.Security;

public sealed record DownloadLink(string Token, DateTimeOffset ExpiresAt);

/// <summary>
/// Temporary links to the app's download page, so a phone without the app can install it by
/// scanning a QR code. From the LAN the page is always open; from the internet only through a
/// link made in the management window, valid for <see cref="Lifetime"/>. Like device tokens,
/// only hashes are stored, so the file does not hold usable links.
/// </summary>
public sealed class DownloadLinks(string file)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private readonly Lock _lock = new();
    private Dictionary<string, DateTimeOffset>? _links;

    public DownloadLink Create()
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var link = new DownloadLink(token, DateTimeOffset.Now + Lifetime);
        lock (_lock)
        {
            var links = Load();
            links[Hash(token)] = link.ExpiresAt;
            Save(links);
        }

        return link;
    }

    public bool IsValid(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 64)
            return false;
        lock (_lock)
            return Load().TryGetValue(Hash(token), out var expiresAt) && expiresAt > DateTimeOffset.Now;
    }

    /// <summary>Addresses of the home network (and this computer), which may open the page without a link.</summary>
    public static bool IsLocal(IPAddress? address)
    {
        if (address is null)
            return false;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal;
        var b = address.GetAddressBytes();
        return b[0] == 10
               || (b[0] == 172 && b[1] is >= 16 and <= 31)
               || (b[0] == 192 && b[1] == 168)
               || (b[0] == 169 && b[1] == 254);
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private Dictionary<string, DateTimeOffset> Load()
    {
        if (_links is not null)
            return _links;
        try
        {
            _links = File.Exists(file)
                ? JsonSerializer.Deserialize(File.ReadAllText(file), CoreJsonContext.Default.DictionaryStringDateTimeOffset) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _links = [];
        }

        return _links;
    }

    private void Save(Dictionary<string, DateTimeOffset> links)
    {
        foreach (var expired in links.Where(l => l.Value <= DateTimeOffset.Now).Select(l => l.Key).ToList())
            links.Remove(expired);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(links, CoreJsonContext.Default.DictionaryStringDateTimeOffset));
        File.Move(temp, file, overwrite: true);
    }
}
