using System.Net;
using System.Net.Http.Json;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Remote;

/// <summary>Exchanges the one-time code of a pairing link for this computer's own token.</summary>
public static class Pairing
{
    public static async Task<RemoteConfig> PairAsync(PairingLink link, string deviceName, CancellationToken cancellationToken = default)
    {
        using var client = new HttpClient(ServerConnection.CreateHandler(link.Fingerprint, TimeSpan.FromSeconds(5)))
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        Exception? lastError = null;
        // Try LAN addresses first so pairing on the same LAN never touches the external network.
        var orderedHosts = link.Hosts
            .OrderByDescending(ServerConnection.IsLanHost)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var host in orderedHosts)
        {
            try
            {
                using var response = await client.PostAsJsonAsync(
                    $"https://{host}/api/v1/pair",
                    new PairRequest(link.Code, deviceName),
                    ApiJsonContext.Default.PairRequest,
                    cancellationToken);
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    throw new PhotoSourceException("配对码已失效或已被使用，请在电脑上重新生成。");
                if (!response.IsSuccessStatusCode)
                {
                    lastError = new HttpRequestException($"HTTP {(int)response.StatusCode} from {host}");
                    continue;
                }

                var paired = await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.PairResponse, cancellationToken)
                             ?? throw new HttpRequestException("Empty answer");
                var lanHosts = paired.LanHosts?.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                               ?? orderedHosts.Where(ServerConnection.IsLanHost).ToList();
                var publicHost = paired.PublicHost?.Trim() ?? orderedHosts.FirstOrDefault(h => !ServerConnection.IsLanHost(h)) ?? "";
                return new RemoteConfig
                {
                    ServerName = paired.ServerName.Length > 0 ? paired.ServerName : link.ServerName,
                    Hosts = [host, .. orderedHosts.Where(h => !h.Equals(host, StringComparison.OrdinalIgnoreCase))],
                    LanHosts = lanHosts,
                    PublicHost = publicHost,
                    LastHost = host,
                    Fingerprint = link.Fingerprint,
                    DeviceId = paired.DeviceId,
                    Token = paired.Token,
                };
            }
            catch (PhotoSourceException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
            }
        }

        throw new PhotoSourceException($"连接不上服务器（{string.Join("、", link.Hosts)}）：{lastError?.Message ?? "未知错误"}");
    }
}
