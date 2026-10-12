using System.Web;

namespace JeekPhoto.Client.Remote;

/// <summary>Contents of the server's pairing QR code: jeekphoto://pair?v=1&amp;n=&amp;h=&amp;fp=&amp;c=</summary>
public sealed record PairingLink(string ServerName, IReadOnlyList<string> Hosts, string Fingerprint, string Code)
{
    public static PairingLink? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != "jeekphoto" || uri.Host != "pair")
        {
            return null;
        }

        var query = HttpUtility.ParseQueryString(uri.Query);
        var hosts = (query["h"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var fingerprint = query["fp"]?.ToUpperInvariant() ?? "";
        var code = query["c"] ?? "";
        if (hosts.Length == 0 || fingerprint.Length != 64 || code.Length == 0)
            return null;
        return new PairingLink(query["n"] ?? "", hosts, fingerprint, code);
    }

    /// <summary>The first pairing link in a text (a pasted chat message, say).</summary>
    public static PairingLink? Find(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        var start = text.IndexOf("jeekphoto://pair", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return null;
        var end = start;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
            end++;
        return Parse(text[start..end]);
    }
}
