using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Core.Security;

public sealed record LanPairingSessionSnapshot(
    string SessionId,
    string DeviceName,
    string? RequestedDeviceId,
    string Platform,
    string Role,
    string RemoteAddress,
    string Code,
    IReadOnlyList<string> Choices,
    string Status,
    string? Reason,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string? ApprovedDeviceId = null,
    string? ApprovedDeviceName = null);

public sealed record LanPairStartOutcome(
    LanPairingSessionSnapshot? Session,
    string? PollSecret,
    int ErrorStatusCode = 0,
    string? ErrorMessage = null);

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
/// Manages short-lived LAN 2-digit confirmation pairing sessions.
/// The phone initiates a LAN pairing request and receives a CSPRNG 2-digit number (10-99);
/// the desktop displays 3 distinct 2-digit choices (1 correct + 2 decoys). Picking the right
/// number immediately authorizes the device; picking wrong, rejecting, cancelling, or timing out
/// invalidates the session (single-shot, no retry on the same session) and notifies both sides.
/// </summary>
public sealed class LanPairingService
{
    public const string StatusPending = "pending";
    public const string StatusApproved = "approved";
    public const string StatusRejected = "rejected";
    public const string StatusExpired = "expired";
    public const string StatusCancelled = "cancelled";

    public const string ReasonWrongCode = "wrong_code";
    public const string ReasonUserRejected = "user_rejected";

    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan ApprovedClaimLifetime = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(10);
    public const int MaxRequestsPerWindow = 10;
    public const int MaxFailuresPerWindow = 5;

    private readonly Func<LanPairingSessionSnapshot, (PairedDevice Device, PairResponse Response)> _authorizeDevice;
    private readonly TimeSpan _lifetime;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly object _gate = new();
    private readonly Dictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RateRecord> _rateLimits = new(StringComparer.Ordinal);

    public LanPairingService(
        Func<LanPairingSessionSnapshot, (PairedDevice Device, PairResponse Response)> authorizeDevice,
        TimeSpan? lifetime = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _authorizeDevice = authorizeDevice;
        _lifetime = lifetime ?? DefaultLifetime;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public event Action<LanPairingSessionSnapshot>? SessionRequested;

    public event Action<LanPairingSessionSnapshot>? SessionUpdated;

    private sealed class SessionEntry
    {
        public required string SessionId { get; init; }
        public required string PollSecret { get; init; }
        public required string DeviceName { get; init; }
        public string? RequestedDeviceId { get; init; }
        public required string Platform { get; init; }
        public required string Role { get; init; }
        public required string RemoteAddress { get; init; }
        public required string Code { get; init; }
        public required IReadOnlyList<string> Choices { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
        public string Status { get; set; } = StatusPending;
        public string? Reason { get; set; }
        public DateTimeOffset? DecidedAt { get; set; }
        public PairResponse? PendingResponse { get; set; }
        public bool Claimed { get; set; }
        public string? ApprovedDeviceId { get; set; }
        public string? ApprovedDeviceName { get; set; }
        public TaskCompletionSource<bool> DecidedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LanPairingSessionSnapshot ToSnapshot() => new(
            SessionId,
            DeviceName,
            RequestedDeviceId,
            Platform,
            Role,
            RemoteAddress,
            Code,
            Choices,
            Status,
            Reason,
            CreatedAt,
            ExpiresAt,
            ApprovedDeviceId,
            ApprovedDeviceName);
    }

    private sealed class RateRecord
    {
        public DateTimeOffset WindowStart;
        public int Requests;
        public int Failures;
        public DateTimeOffset BlockedUntil;
    }

    /// <summary>Default desktop sync directories ("桌面\照片" and "桌面\截图").</summary>
    public static (string PhotosDirectory, string ScreenshotsDirectory) GetDefaultDesktopSyncFolders()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktop))
            desktop = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return (Path.Combine(desktop, "照片"), Path.Combine(desktop, "截图"));
    }

    public LanPairingSessionSnapshot? GetActivePendingSession()
    {
        LanPairingSessionSnapshot? expiredToNotify = null;
        LanPairingSessionSnapshot? pending = null;
        lock (_gate)
        {
            SweepLocked(ref expiredToNotify);
            pending = _sessions.Values
                .Where(s => s.Status == StatusPending)
                .OrderByDescending(s => s.CreatedAt)
                .FirstOrDefault()
                ?.ToSnapshot();
        }
        if (expiredToNotify is not null)
            SessionUpdated?.Invoke(expiredToNotify);
        return pending;
    }

    public LanPairingSessionSnapshot? GetSession(string sessionId)
    {
        LanPairingSessionSnapshot? expiredToNotify = null;
        LanPairingSessionSnapshot? result = null;
        lock (_gate)
        {
            SweepLocked(ref expiredToNotify);
            if (_sessions.TryGetValue(sessionId, out var entry))
                result = entry.ToSnapshot();
        }
        if (expiredToNotify is not null)
            SessionUpdated?.Invoke(expiredToNotify);
        return result;
    }

    public LanPairStartOutcome StartSession(
        string deviceName,
        string? requestedDeviceId,
        string? platform,
        string? role,
        string remoteAddress)
    {
        var now = _utcNow();
        var cleanAddress = string.IsNullOrWhiteSpace(remoteAddress) ? "unknown" : remoteAddress.Trim();
        var cleanName = SanitizeDeviceName(deviceName);
        var cleanRole = role is "phone" or "viewer" ? role : "phone";
        var cleanPlatform = string.IsNullOrWhiteSpace(platform)
            ? (cleanRole == "phone" ? "android" : "windows")
            : platform.Trim()[..Math.Min(platform.Trim().Length, 24)];

        if (!TryConsumeRequestQuota(cleanAddress, now))
            return new LanPairStartOutcome(null, null, 429, "Too many LAN pairing requests.");

        LanPairingSessionSnapshot? replacedSnapshot = null;
        LanPairingSessionSnapshot? expiredSnapshot = null;
        SessionEntry created;
        lock (_gate)
        {
            SweepLocked(ref expiredSnapshot);

            var existingPending = _sessions.Values.FirstOrDefault(s => s.Status == StatusPending);
            if (existingPending is not null)
            {
                if (!string.Equals(existingPending.RemoteAddress, cleanAddress, StringComparison.OrdinalIgnoreCase))
                    return new LanPairStartOutcome(null, null, 409, "Another LAN pairing confirmation is already in progress.");

                existingPending.Status = StatusCancelled;
                existingPending.DecidedAt = now;
                existingPending.DecidedSignal.TrySetResult(true);
                replacedSnapshot = existingPending.ToSnapshot();
            }

            var (code, choices) = GenerateCodeAndChoices();
            created = new SessionEntry
            {
                SessionId = DeviceStore.Base64Url(RandomNumberGenerator.GetBytes(16)),
                PollSecret = DeviceStore.Base64Url(RandomNumberGenerator.GetBytes(32)),
                DeviceName = cleanName,
                RequestedDeviceId = string.IsNullOrWhiteSpace(requestedDeviceId) ? null : requestedDeviceId.Trim(),
                Platform = cleanPlatform,
                Role = cleanRole,
                RemoteAddress = cleanAddress,
                Code = code,
                Choices = choices,
                CreatedAt = now,
                ExpiresAt = now + _lifetime,
            };
            _sessions[created.SessionId] = created;
        }

        if (expiredSnapshot is not null)
            SessionUpdated?.Invoke(expiredSnapshot);
        if (replacedSnapshot is not null)
            SessionUpdated?.Invoke(replacedSnapshot);

        var snapshot = created.ToSnapshot();
        SessionRequested?.Invoke(snapshot);
        return new LanPairStartOutcome(snapshot, created.PollSecret);
    }

    public async Task<LanPairPollResult?> WaitStatusAsync(
        string sessionId,
        string pollSecret,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(pollSecret))
            return null;

        Task<bool>? waitTask = null;
        DateTimeOffset expiresAt;
        LanPairingSessionSnapshot? expiredToNotify = null;

        lock (_gate)
        {
            SweepLocked(ref expiredToNotify);
            if (!_sessions.TryGetValue(sessionId, out var entry) || !SecretEquals(entry.PollSecret, pollSecret))
                return null;

            if (entry.Status != StatusPending)
                return BuildPollResultLocked(entry);

            expiresAt = entry.ExpiresAt;
            waitTask = entry.DecidedSignal.Task;
        }

        if (expiredToNotify is not null)
            SessionUpdated?.Invoke(expiredToNotify);

        var remaining = expiresAt - _utcNow();
        var actualWait = remaining < waitTimeout ? remaining : waitTimeout;
        if (actualWait > TimeSpan.Zero && waitTask is not null)
        {
            try
            {
                await waitTask.WaitAsync(actualWait, cancellationToken);
            }
            catch (TimeoutException)
            {
                // Return current status on poll interval timeout.
            }
            catch (OperationCanceledException)
            {
                throw;
            }
        }

        expiredToNotify = null;
        LanPairPollResult? result;
        lock (_gate)
        {
            SweepLocked(ref expiredToNotify);
            if (!_sessions.TryGetValue(sessionId, out var entry) || !SecretEquals(entry.PollSecret, pollSecret))
                result = null;
            else
                result = BuildPollResultLocked(entry);
        }

        if (expiredToNotify is not null)
            SessionUpdated?.Invoke(expiredToNotify);
        return result;
    }

    public LanPairDecisionResult SelectChoice(string sessionId, string chosenCode)
    {
        var now = _utcNow();
        var cleanChoice = (chosenCode ?? "").Trim();
        LanPairingSessionSnapshot? expiredToNotify = null;
        LanPairingSessionSnapshot? updatedSnapshot = null;
        SessionEntry? entryToAuthorize = null;
        LanPairingSessionSnapshot? snapshotForAuth = null;

        lock (_gate)
        {
            SweepLocked(ref expiredToNotify);
            if (!_sessions.TryGetValue(sessionId, out var entry))
                return new LanPairDecisionResult(false, StatusExpired, "not_found");

            if (entry.Status != StatusPending)
                return new LanPairDecisionResult(false, entry.Status, entry.Reason);

            if (SecretEquals(entry.Code, cleanChoice))
            {
                entryToAuthorize = entry;
                snapshotForAuth = entry.ToSnapshot();
            }
            else
            {
                entry.Status = StatusRejected;
                entry.Reason = ReasonWrongCode;
                entry.DecidedAt = now;
                entry.DecidedSignal.TrySetResult(true);
                RecordFailure(entry.RemoteAddress, now);
                updatedSnapshot = entry.ToSnapshot();
            }
        }

        if (expiredToNotify is not null)
            SessionUpdated?.Invoke(expiredToNotify);

        if (entryToAuthorize is not null && snapshotForAuth is not null)
        {
            var (device, response) = _authorizeDevice(snapshotForAuth);
            lock (_gate)
            {
                if (entryToAuthorize.Status != StatusPending)
                    return new LanPairDecisionResult(false, entryToAuthorize.Status, entryToAuthorize.Reason);

                entryToAuthorize.Status = StatusApproved;
                entryToAuthorize.Reason = null;
                entryToAuthorize.DecidedAt = _utcNow();
                entryToAuthorize.PendingResponse = response;
                entryToAuthorize.ApprovedDeviceId = device.Id;
                entryToAuthorize.ApprovedDeviceName = device.Name;
                entryToAuthorize.DecidedSignal.TrySetResult(true);
                updatedSnapshot = entryToAuthorize.ToSnapshot();
            }

            if (updatedSnapshot is not null)
                SessionUpdated?.Invoke(updatedSnapshot);
            return new LanPairDecisionResult(true, StatusApproved, null, device);
        }

        if (updatedSnapshot is not null)
            SessionUpdated?.Invoke(updatedSnapshot);
        return new LanPairDecisionResult(false, StatusRejected, ReasonWrongCode);
    }

    public bool Reject(string sessionId, string reason = ReasonUserRejected)
    {
        var now = _utcNow();
        LanPairingSessionSnapshot? expiredToNotify = null;
        LanPairingSessionSnapshot? updatedSnapshot = null;

        lock (_gate)
        {
            SweepLocked(ref expiredToNotify);
            if (!_sessions.TryGetValue(sessionId, out var entry) || entry.Status != StatusPending)
            {
                updatedSnapshot = null;
            }
            else
            {
                entry.Status = StatusRejected;
                entry.Reason = reason;
                entry.DecidedAt = now;
                entry.DecidedSignal.TrySetResult(true);
                RecordFailure(entry.RemoteAddress, now);
                updatedSnapshot = entry.ToSnapshot();
            }
        }

        if (expiredToNotify is not null)
            SessionUpdated?.Invoke(expiredToNotify);
        if (updatedSnapshot is not null)
        {
            SessionUpdated?.Invoke(updatedSnapshot);
            return true;
        }
        return false;
    }

    public bool Cancel(string sessionId, string pollSecret)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(pollSecret))
            return false;

        var now = _utcNow();
        LanPairingSessionSnapshot? expiredToNotify = null;
        LanPairingSessionSnapshot? updatedSnapshot = null;

        lock (_gate)
        {
            SweepLocked(ref expiredToNotify);
            if (_sessions.TryGetValue(sessionId, out var entry)
                && SecretEquals(entry.PollSecret, pollSecret)
                && entry.Status == StatusPending)
            {
                entry.Status = StatusCancelled;
                entry.DecidedAt = now;
                entry.DecidedSignal.TrySetResult(true);
                updatedSnapshot = entry.ToSnapshot();
            }
        }

        if (expiredToNotify is not null)
            SessionUpdated?.Invoke(expiredToNotify);
        if (updatedSnapshot is not null)
        {
            SessionUpdated?.Invoke(updatedSnapshot);
            return true;
        }
        return false;
    }

    public void ResetRateLimits() => _rateLimits.Clear();

    private LanPairPollResult? BuildPollResultLocked(SessionEntry entry)
    {
        if (entry.Status == StatusApproved)
        {
            if (entry.Claimed || entry.PendingResponse is null)
                return null;

            var pairing = entry.PendingResponse;
            entry.PendingResponse = null;
            entry.Claimed = true;
            return new LanPairPollResult(StatusApproved, null, entry.ExpiresAt, pairing);
        }

        return new LanPairPollResult(entry.Status, entry.Reason, entry.ExpiresAt, Pairing: null);
    }

    private void SweepLocked(ref LanPairingSessionSnapshot? expiredPending)
    {
        var now = _utcNow();
        List<string>? toRemove = null;
        foreach (var (id, entry) in _sessions)
        {
            if (entry.Status == StatusPending && now >= entry.ExpiresAt)
            {
                entry.Status = StatusExpired;
                entry.DecidedAt = now;
                entry.DecidedSignal.TrySetResult(true);
                expiredPending = entry.ToSnapshot();
            }
            else if (entry.Status != StatusPending)
            {
                var retention = entry.Status == StatusApproved && !entry.Claimed
                    ? ApprovedClaimLifetime
                    : TimeSpan.FromMinutes(2);
                if (entry.DecidedAt is { } decided && now - decided > retention)
                {
                    entry.PendingResponse = null;
                    (toRemove ??= []).Add(id);
                }
            }
        }

        if (toRemove is not null)
        {
            foreach (var id in toRemove)
                _sessions.Remove(id);
        }
    }

    private bool TryConsumeRequestQuota(string address, DateTimeOffset now)
    {
        var record = _rateLimits.GetOrAdd(address, _ => new RateRecord { WindowStart = now });
        lock (record)
        {
            if (now < record.BlockedUntil)
                return false;
            if (now - record.WindowStart > RateLimitWindow)
            {
                record.WindowStart = now;
                record.Requests = 0;
                record.Failures = 0;
            }

            if (record.Requests >= MaxRequestsPerWindow)
            {
                record.BlockedUntil = now + RateLimitWindow;
                return false;
            }

            record.Requests++;
            return true;
        }
    }

    private void RecordFailure(string address, DateTimeOffset now)
    {
        var record = _rateLimits.GetOrAdd(address, _ => new RateRecord { WindowStart = now });
        lock (record)
        {
            if (now - record.WindowStart > RateLimitWindow)
            {
                record.WindowStart = now;
                record.Requests = 0;
                record.Failures = 0;
            }

            if (++record.Failures >= MaxFailuresPerWindow)
                record.BlockedUntil = now + RateLimitWindow;
        }
    }

    private static (string Code, IReadOnlyList<string> Choices) GenerateCodeAndChoices()
    {
        var codeInt = RandomNumberGenerator.GetInt32(10, 100);
        var set = new HashSet<int> { codeInt };
        while (set.Count < 3)
            set.Add(RandomNumberGenerator.GetInt32(10, 100));

        var list = set.Select(n => n.ToString("D2")).ToArray();
        // Fisher-Yates shuffle using CSPRNG
        for (var i = list.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }

        return (codeInt.ToString("D2"), list);
    }

    private static string SanitizeDeviceName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0)
            return "未知设备";
        return trimmed.Length > 60 ? trimmed[..60] : trimmed;
    }

    private static bool SecretEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}
