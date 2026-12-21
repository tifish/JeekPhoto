using JeekPhoto.Core.Api;
using JeekTools.Sync;

namespace JeekPhoto.Core.Security;

public sealed record LanPairPollResult(
    string Status,
    string? Reason,
    DateTimeOffset ExpiresAt,
    PairResponse? Pairing = null);

public sealed record LanPairDecisionResult(
    bool Approved,
    string Status,
    string? Reason,
    PairedDevice? Device = null);

/// <summary>
/// JeekPhoto adapter over the shared <see cref="LanPairingManager{TDevice,TPayload}"/> state machine.
/// </summary>
public sealed class LanPairingService
{
    public const string StatusPending = LanPairingManager<PairedDevice, PairResponse>.StatusPending;
    public const string StatusApproved = LanPairingManager<PairedDevice, PairResponse>.StatusApproved;
    public const string StatusRejected = LanPairingManager<PairedDevice, PairResponse>.StatusRejected;
    public const string StatusExpired = LanPairingManager<PairedDevice, PairResponse>.StatusExpired;
    public const string StatusCancelled = LanPairingManager<PairedDevice, PairResponse>.StatusCancelled;

    public const string ReasonWrongCode = LanPairingManager<PairedDevice, PairResponse>.ReasonWrongCode;
    public const string ReasonUserRejected = LanPairingManager<PairedDevice, PairResponse>.ReasonUserRejected;

    public static readonly TimeSpan DefaultLifetime = LanPairingManager<PairedDevice, PairResponse>.DefaultLifetime;
    public static readonly TimeSpan ApprovedClaimLifetime = LanPairingManager<PairedDevice, PairResponse>.ApprovedClaimLifetime;
    public static readonly TimeSpan RateLimitWindow = LanPairingManager<PairedDevice, PairResponse>.RateLimitWindow;
    public const int MaxRequestsPerWindow = LanPairingManager<PairedDevice, PairResponse>.MaxRequestsPerWindow;
    public const int MaxFailuresPerWindow = LanPairingManager<PairedDevice, PairResponse>.MaxFailuresPerWindow;

    private readonly LanPairingManager<PairedDevice, PairResponse> _inner;

    public LanPairingService(
        Func<LanPairingSessionSnapshot, (PairedDevice Device, PairResponse Response)> authorizeDevice,
        TimeSpan? lifetime = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _inner = new LanPairingManager<PairedDevice, PairResponse>(
            snapshot =>
            {
                var (device, response) = authorizeDevice(snapshot);
                return new LanPairAuthorization<PairedDevice, PairResponse>(device, device.Id, device.Name, response);
            },
            lifetime,
            utcNow);
    }

    public event Action<LanPairingSessionSnapshot>? SessionRequested
    {
        add => _inner.SessionRequested += value;
        remove => _inner.SessionRequested -= value;
    }

    public event Action<LanPairingSessionSnapshot>? SessionUpdated
    {
        add => _inner.SessionUpdated += value;
        remove => _inner.SessionUpdated -= value;
    }

    /// <summary>
    /// Default phone sync folders: "&lt;PhotoRoot&gt;\手机照片" and "&lt;PhotoRoot&gt;\手机截图" when a root
    /// directory is configured, falling back to the user's Desktop otherwise.
    /// </summary>
    public static (string PhotosDirectory, string ScreenshotsDirectory) GetDefaultSyncFolders(string? photoRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(photoRoot))
            return ServerSettings.GetDefaultPhoneSyncFolders(photoRoot);

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktop))
            desktop = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return (
            Path.Combine(desktop, ServerSettings.DefaultPhonePhotosFolderName),
            Path.Combine(desktop, ServerSettings.DefaultPhoneScreenshotsFolderName));
    }

    public LanPairingSessionSnapshot? GetActivePendingSession() => _inner.GetActivePendingSession();

    public LanPairingSessionSnapshot? GetSession(string sessionId) => _inner.GetSession(sessionId);

    public LanPairStartOutcome StartSession(
        string deviceName,
        string? requestedDeviceId,
        string? platform,
        string? role,
        string remoteAddress) =>
        _inner.StartSession(deviceName, requestedDeviceId, platform, role, remoteAddress);

    public async Task<LanPairPollResult?> WaitStatusAsync(
        string sessionId,
        string pollSecret,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken)
    {
        var result = await _inner.WaitStatusAsync(sessionId, pollSecret, waitTimeout, cancellationToken);
        return result is null ? null : new LanPairPollResult(result.Status, result.Reason, result.ExpiresAt, result.Payload);
    }

    public LanPairDecisionResult SelectChoice(string sessionId, string chosenCode)
    {
        var result = _inner.SelectChoice(sessionId, chosenCode);
        return new LanPairDecisionResult(result.Approved, result.Status, result.Reason, result.Device);
    }

    public bool Reject(string sessionId, string reason = ReasonUserRejected) => _inner.Reject(sessionId, reason);

    public bool Cancel(string sessionId, string pollSecret) => _inner.Cancel(sessionId, pollSecret);

    public void ResetRateLimits() => _inner.ResetRateLimits();
}
