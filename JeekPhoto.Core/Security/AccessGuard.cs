using System.Collections.Concurrent;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Security;

/// <summary>
/// Bans addresses that keep failing: wrong pairing codes, or requests without a valid token.
/// Tokens cannot be guessed, so this mostly keeps scanners from wasting work and filling logs.
/// </summary>
public sealed class AccessGuard
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(AccessGuard));

    private readonly ConcurrentDictionary<string, Record> _records = new();
    private long _lastSweepUtcTicks;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan BanTime = TimeSpan.FromHours(1);
    public static readonly TimeSpan MeshChallengeWindow = TimeSpan.FromMinutes(1);
    public const int MaxPairingFailures = 5;
    public const int MaxUnauthorized = 30;
    public const int MaxMeshChallengesPerMinute = 20;

    private sealed class Record
    {
        public DateTimeOffset WindowStart;
        public int PairingFailures;
        public int Unauthorized;
        public DateTimeOffset BannedUntil;
        public DateTimeOffset MeshChallengeWindowStart;
        public int MeshChallengeCount;
    }

    public bool IsBanned(string address)
    {
        if (!_records.TryGetValue(address, out var record))
            return false;
        lock (record)
            return record.BannedUntil > DateTimeOffset.Now;
    }

    public bool TryAllowMeshChallenge(string address)
    {
        if (System.Net.IPAddress.TryParse(address, out var ip) && System.Net.IPAddress.IsLoopback(ip))
            return true;
        var now = DateTimeOffset.Now;
        var record = _records.GetOrAdd(address, _ => new Record { WindowStart = now, MeshChallengeWindowStart = now });
        bool allowed;
        lock (record)
        {
            if (now - record.MeshChallengeWindowStart > MeshChallengeWindow)
            {
                record.MeshChallengeWindowStart = now;
                record.MeshChallengeCount = 0;
            }

            if (record.MeshChallengeCount >= MaxMeshChallengesPerMinute)
            {
                allowed = false;
            }
            else
            {
                record.MeshChallengeCount++;
                allowed = true;
            }
        }

        SweepIfNeeded(now);
        return allowed;
    }

    public void PairingFailed(string address) => Fail(address, pairing: true);

    public void Unauthorized(string address) => Fail(address, pairing: false);

    private void Fail(string address, bool pairing)
    {
        // Requests from this computer itself (Debug MCP self tests) are never banned.
        if (System.Net.IPAddress.TryParse(address, out var ip) && System.Net.IPAddress.IsLoopback(ip))
            return;
        var now = DateTimeOffset.Now;
        var record = _records.GetOrAdd(address, _ => new Record { WindowStart = now });
        lock (record)
        {
            if (now - record.WindowStart > Window)
            {
                record.WindowStart = now;
                record.PairingFailures = 0;
                record.Unauthorized = 0;
            }

            if (pairing)
                record.PairingFailures++;
            else
                record.Unauthorized++;

            if (record.PairingFailures >= MaxPairingFailures || record.Unauthorized >= MaxUnauthorized)
            {
                record.BannedUntil = now + BanTime;
                Log.ZLogWarning($"Banned {address} for {BanTime.TotalMinutes} minutes ({record.PairingFailures} pairing failures, {record.Unauthorized} unauthorized requests)");
            }
        }

        SweepIfNeeded(now);
    }

    private void SweepIfNeeded(DateTimeOffset now)
    {
        if (_records.Count <= 10000)
            return;

        var nowUtcTicks = now.UtcTicks;
        var lastSweep = Interlocked.Read(ref _lastSweepUtcTicks);
        if (nowUtcTicks - lastSweep >= TimeSpan.TicksPerMinute
            && Interlocked.CompareExchange(ref _lastSweepUtcTicks, nowUtcTicks, lastSweep) == lastSweep)
        {
            foreach (var (key, stale) in _records)
            {
                bool expired;
                lock (stale)
                    expired = stale.BannedUntil < now
                              && now - stale.WindowStart > Window
                              && now - stale.MeshChallengeWindowStart > MeshChallengeWindow;
                if (expired)
                    _records.TryRemove(key, out _);
            }
        }
    }
}
