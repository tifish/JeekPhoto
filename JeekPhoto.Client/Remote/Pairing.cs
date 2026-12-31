using System.Net;
using System.Net.Http.Json;
using Jeek.Avalonia.Localization;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekTools.Sync;

namespace JeekPhoto.Client.Remote;

/// <summary>Exchanges the one-time code of a pairing link for this computer's own token.</summary>
public static class Pairing
{
    public static async Task<RemoteConfig> PairAsync(
        PairingLink link,
        string deviceName,
        string? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedDeviceId = MeshTrust.IsValidDeviceId(deviceId) ? deviceId!.Trim() : null;
        using var client = new HttpClient(ServerConnection.CreateHandler(link.Fingerprint, TimeSpan.FromSeconds(5)))
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        var attempts = new List<HostAttempt>();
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
                    new PairRequest(link.Code, deviceName, DeviceId: normalizedDeviceId, Platform: "windows", Role: "viewer"),
                    ApiJsonContext.Default.PairRequest,
                    cancellationToken);
                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    var detail = ErrorDiagnostics.ExtractHttpErrorDetail(await response.Content.ReadAsStringAsync(cancellationToken));
                    throw new PhotoSourceException(ErrorDiagnostics.Format(
                        summary: Localizer.Get(LocKeys.Pair_CodeExpired),
                        operation: "配对 (POST /api/v1/pair)",
                        target: link.ServerName,
                        host: host,
                        extra: [("响应", detail is { Length: > 0 } ? $"HTTP 403: {detail}" : "HTTP 403")]));
                }
                if (!response.IsSuccessStatusCode)
                {
                    var detail = ErrorDiagnostics.ExtractHttpErrorDetail(await response.Content.ReadAsStringAsync(cancellationToken));
                    attempts.Add(new HostAttempt(host, ServerConnection.IsLanHost(host), detail is { Length: > 0 } ? $"HTTP {(int)response.StatusCode}: {detail}" : $"HTTP {(int)response.StatusCode}"));
                    continue;
                }

                var paired = await response.Content.ReadFromJsonAsync(ApiJsonContext.Default.PairResponse, cancellationToken)
                             ?? throw new HttpRequestException("Empty answer");
                var lanHosts = paired.LanHosts?.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                               ?? orderedHosts.Where(ServerConnection.IsLanHost).ToList();
                var publicHost = paired.PublicHost?.Trim() ?? orderedHosts.FirstOrDefault(h => !ServerConnection.IsLanHost(h)) ?? "";
                var config = new RemoteConfig
                {
                    ServerName = paired.ServerName.Length > 0 ? paired.ServerName : link.ServerName,
                    Hosts = [host, .. orderedHosts.Where(h => !h.Equals(host, StringComparison.OrdinalIgnoreCase))],
                    LanHosts = lanHosts,
                    PublicHost = publicHost,
                    LastHost = host,
                    Fingerprint = link.Fingerprint,
                    DeviceId = paired.DeviceId,
                    ServerDeviceId = paired.ServerDeviceId ?? "",
                    Token = paired.Token,
                };
                config.MergeMeshDirectory(paired.MeshId, paired.MeshKey, paired.MeshDirectory, paired.MeshRevoked, config.ServerName);
                if (!string.IsNullOrEmpty(config.ServerDeviceId))
                {
                    var currentEntry = config.MeshServers.FirstOrDefault(s => string.Equals(s.DeviceId, config.ServerDeviceId, StringComparison.Ordinal));
                    if (currentEntry is not null)
                    {
                        currentEntry.Source = "direct";
                        currentEntry.Token = paired.Token;
                    }
                }
                return config;
            }
            catch (PhotoSourceException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                attempts.Add(new HostAttempt(host, ServerConnection.IsLanHost(host), ErrorDiagnostics.DescribeException(ex)));
            }
        }

        throw new PhotoSourceException(ErrorDiagnostics.Format(
            summary: Localizer.Get(LocKeys.Pair_ConnectFailed, string.Join(AppLocalization.ListSeparator, link.Hosts), attempts.LastOrDefault()?.Reason ?? Localizer.Get(LocKeys.Common_UnknownError)),
            operation: "配对 (POST /api/v1/pair)",
            target: link.ServerName,
            attempts: attempts));
    }

    /// <summary>
    /// Automatically authenticates to another server in the same mesh without re-pairing,
    /// using POST /api/v1/mesh/challenge + POST /api/v1/mesh/auth over pinned TLS.
    /// </summary>
    public static Task<RemoteConfig> MeshSwitchAsync(
        RemoteConfig current,
        RemoteMeshServer target,
        string deviceName,
        CancellationToken cancellationToken = default)
    {
        var orderedHosts = target.AllHosts
            .OrderByDescending(ServerConnection.IsLanHost)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return MeshSwitchOnHostsAsync(
            current,
            target,
            orderedHosts,
            deviceName,
            connectTimeout: TimeSpan.FromSeconds(5),
            requestTimeout: TimeSpan.FromSeconds(15),
            cancellationToken);
    }

    internal static async Task<RemoteConfig> MeshSwitchOnHostsAsync(
        RemoteConfig current,
        RemoteMeshServer target,
        IReadOnlyList<string> orderedHosts,
        string deviceName,
        TimeSpan connectTimeout,
        TimeSpan requestTimeout,
        CancellationToken cancellationToken = default)
    {
        if (!MeshTrust.IsValidHex64(current.MeshKey))
            throw new PhotoSourceException(Localizer.Get(LocKeys.Pair_MeshNoKey));
        if (!MeshTrust.IsValidHex64(target.Fingerprint) || orderedHosts.Count == 0)
            throw new PhotoSourceException(Localizer.Get(LocKeys.Pair_MeshInvalidTarget));

        current.SyncActiveServerToken();
        var deviceId = MeshTrust.IsValidDeviceId(current.DeviceId) ? current.DeviceId : MeshTrust.GenerateIdHex();

        using var client = new HttpClient(ServerConnection.CreateHandler(target.Fingerprint, connectTimeout))
        {
            Timeout = requestTimeout,
        };
        var attempts = new List<HostAttempt>();
        foreach (var host in orderedHosts)
        {
            try
            {
                using var challengeResp = await client.PostAsJsonAsync(
                    $"https://{host}/api/v1/mesh/challenge",
                    new MeshChallengeRequest(deviceId),
                    ApiJsonContext.Default.MeshChallengeRequest,
                    cancellationToken);
                if (challengeResp.StatusCode == HttpStatusCode.Forbidden)
                {
                    var detail = ErrorDiagnostics.ExtractHttpErrorDetail(await challengeResp.Content.ReadAsStringAsync(cancellationToken));
                    throw new PhotoSourceException(ErrorDiagnostics.Format(
                        summary: Localizer.Get(LocKeys.Pair_MeshRevoked),
                        operation: "切换目标电脑 (POST /api/v1/mesh/challenge)",
                        target: target.Name,
                        host: host,
                        extra: [("响应", detail is { Length: > 0 } ? $"HTTP 403: {detail}" : "HTTP 403")]));
                }
                if (!challengeResp.IsSuccessStatusCode)
                {
                    var detail = ErrorDiagnostics.ExtractHttpErrorDetail(await challengeResp.Content.ReadAsStringAsync(cancellationToken));
                    attempts.Add(new HostAttempt(host, ServerConnection.IsLanHost(host), detail is { Length: > 0 } ? $"challenge HTTP {(int)challengeResp.StatusCode}: {detail}" : $"challenge HTTP {(int)challengeResp.StatusCode}"));
                    continue;
                }

                var challenge = await challengeResp.Content.ReadFromJsonAsync(ApiJsonContext.Default.MeshChallengeResponse, cancellationToken)
                                ?? throw new HttpRequestException("Empty mesh challenge");
                var proof = MeshTrust.ComputeAuthProof(current.MeshKey, challenge.Nonce, deviceId, target.Fingerprint, service: "jeekphoto");

                using var authResp = await client.PostAsJsonAsync(
                    $"https://{host}/api/v1/mesh/auth",
                    new MeshAuthRequest(deviceId, deviceName, challenge.Nonce, proof, Platform: "windows", Role: "viewer"),
                    ApiJsonContext.Default.MeshAuthRequest,
                    cancellationToken);
                if (authResp.StatusCode == HttpStatusCode.Forbidden)
                {
                    var detail = ErrorDiagnostics.ExtractHttpErrorDetail(await authResp.Content.ReadAsStringAsync(cancellationToken));
                    throw new PhotoSourceException(ErrorDiagnostics.Format(
                        summary: Localizer.Get(LocKeys.Pair_MeshAuthDenied),
                        operation: "切换目标电脑 (POST /api/v1/mesh/auth)",
                        target: target.Name,
                        host: host,
                        extra: [("响应", detail is { Length: > 0 } ? $"HTTP 403: {detail}" : "HTTP 403")]));
                }
                if (!authResp.IsSuccessStatusCode)
                {
                    var detail = ErrorDiagnostics.ExtractHttpErrorDetail(await authResp.Content.ReadAsStringAsync(cancellationToken));
                    attempts.Add(new HostAttempt(host, ServerConnection.IsLanHost(host), detail is { Length: > 0 } ? $"auth HTTP {(int)authResp.StatusCode}: {detail}" : $"auth HTTP {(int)authResp.StatusCode}"));
                    continue;
                }

                var authed = await authResp.Content.ReadFromJsonAsync(ApiJsonContext.Default.MeshAuthResponse, cancellationToken)
                             ?? throw new HttpRequestException("Empty mesh auth response");
                var lanHosts = authed.LanHosts.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var pub = authed.PublicHost?.Trim() ?? "";
                var next = new RemoteConfig
                {
                    ServerName = authed.ServerName.Length > 0 ? authed.ServerName : target.Name,
                    Hosts = [host, .. orderedHosts.Where(h => !h.Equals(host, StringComparison.OrdinalIgnoreCase))],
                    LanHosts = lanHosts,
                    PublicHost = pub,
                    LastHost = host,
                    Fingerprint = target.Fingerprint.ToUpperInvariant(),
                    DeviceId = authed.DeviceId,
                    ServerDeviceId = authed.ServerDeviceId,
                    CacheLimitGb = current.CacheLimitGb,
                    Language = current.Language,
                    Theme = current.Theme,
                    MeshId = current.MeshId,
                    MeshKey = current.MeshKey,
                    MeshServers = [.. current.MeshServers],
                    MeshRevoked = [.. current.MeshRevoked],
                    Token = authed.Token,
                };
                next.MergeMeshDirectory(authed.MeshId, MeshTrust.IsValidHex64(authed.MeshKey) ? authed.MeshKey : current.MeshKey, authed.MeshDirectory, authed.MeshRevoked, next.ServerName);
                var entry = next.MeshServers.FirstOrDefault(s => string.Equals(s.DeviceId, next.ServerDeviceId, StringComparison.Ordinal));
                if (entry is not null)
                    entry.Token = authed.Token;
                return next;
            }
            catch (PhotoSourceException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                attempts.Add(new HostAttempt(host, ServerConnection.IsLanHost(host), ErrorDiagnostics.DescribeException(ex)));
            }
        }

        throw new PhotoSourceException(ErrorDiagnostics.Format(
            summary: Localizer.Get(LocKeys.Pair_MeshConnectFailed, target.Name, attempts.LastOrDefault()?.Reason ?? Localizer.Get(LocKeys.Common_UnknownError)),
            operation: "切换目标电脑 (Mesh 鉴权)",
            target: target.Name,
            attempts: attempts));
    }
}
