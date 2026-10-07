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

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan BanTime = TimeSpan.FromHours(1);
    public const int MaxPairingFailures = 5;
    public const int MaxUnauthorized = 30;

    private sealed class Record
    {
        public DateTimeOffset WindowStart;
        public int PairingFailures;
        public int Unauthorized;
        public DateTimeOffset BannedUntil;
    }

    public bool IsBanned(string address) =>
        _records.TryGetValue(address, out var record) && record.BannedUntil > DateTimeOffset.Now;

    public void PairingFailed(string address) => Fail(address, pairing: true);

    public void Unauthorized(string address) => Fail(address, pairing: false);

    public int BannedCount => _records.Values.Count(r => r.BannedUntil > DateTimeOffset.Now);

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

        if (_records.Count > 10000)
        {
            foreach (var (key, stale) in _records)
            {
                if (stale.BannedUntil < now && now - stale.WindowStart > Window)
                    _records.TryRemove(key, out _);
            }
        }
    }
}
