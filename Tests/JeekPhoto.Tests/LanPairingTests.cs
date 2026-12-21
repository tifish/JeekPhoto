using System.Net;
using System.Net.Sockets;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Security;
using JeekTools.Sync;

namespace JeekPhoto.Tests;

public class LanPairingTests
{
    private static readonly string SampleFingerprint = new('A', 64);

    private static (LanPairingService Service, DeviceStore Devices, string Path) CreateService(
        TimeSpan? lifetime = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"jeekphoto-lanpair-{Guid.NewGuid():N}.json");
        var devices = new DeviceStore(path);
        var service = new LanPairingService(
            authorizeDevice: session =>
            {
                var (dev, token) = devices.AddOrAuthorize(session.RequestedDeviceId, session.DeviceName, role: session.Role);
                return (dev, new PairResponse(dev.Id, token, "Test-PC", ["192.168.1.10:52443"], null, "srv-1"));
            },
            lifetime: lifetime,
            utcNow: utcNow);
        return (service, devices, path);
    }

    private static int GetFreeUdpPort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }

    [Fact]
    public async Task LanDiscoveryBeacon_answers_discover_and_fp_probe()
    {
        var port = GetFreeUdpPort();
        using var beacon = new LanDiscoveryBeacon(
            service: "jeekphoto",
            certificateFingerprint: SampleFingerprint,
            getAdvertisement: () => ("srv-id-123", "LivingRoom-PC", 52443, ["192.168.1.20:52443"]),
            discoveryPort: port);
        beacon.Start();

        var discovered = await LanDiscoveryBeacon.DiscoverAsync(
            service: "jeekphoto",
            timeout: TimeSpan.FromSeconds(2),
            discoveryPort: port,
            targetAddress: IPAddress.Loopback);
        Assert.Single(discovered);
        Assert.Equal("srv-id-123", discovered[0].ServerId);
        Assert.Equal("LivingRoom-PC", discovered[0].Name);
        Assert.Equal(SampleFingerprint, discovered[0].Fingerprint);
        Assert.Equal(52443, discovered[0].Port);
        Assert.Contains("192.168.1.20:52443", discovered[0].Hosts);

        // Wrong service must not answer.
        var wrongService = await LanDiscoveryBeacon.DiscoverAsync(
            service: "jeekmusic",
            timeout: TimeSpan.FromMilliseconds(250),
            discoveryPort: port,
            targetAddress: IPAddress.Loopback);
        Assert.Empty(wrongService);

        // Existing paired probe still requires matching fingerprint prefix.
        var wrongProbe = await LanDiscoveryBeacon.ProbeAsync(
            service: "jeekphoto",
            fingerprintPrefix: "bbbbbbbbbbbbbbbb",
            timeout: TimeSpan.FromMilliseconds(250),
            discoveryPort: port,
            targetAddress: IPAddress.Loopback);
        Assert.Null(wrongProbe);

        var okProbe = await LanDiscoveryBeacon.ProbeAsync(
            service: "jeekphoto",
            fingerprintPrefix: SampleFingerprint[..16],
            timeout: TimeSpan.FromSeconds(2),
            discoveryPort: port,
            targetAddress: IPAddress.Loopback);
        Assert.NotNull(okProbe);
        Assert.Equal("LivingRoom-PC", okProbe!.Name);
    }

    [Fact]
    public async Task LanPairing_approves_on_matching_choice_and_returns_token_once()
    {
        var (service, devices, path) = CreateService();
        try
        {
            var start = service.StartSession("Pixel 10", null, "android", "phone", "192.168.1.50");
            Assert.Equal(0, start.ErrorStatusCode);
            Assert.NotNull(start.Session);
            Assert.NotNull(start.PollSecret);

            var session = start.Session!;
            Assert.Equal(2, session.Code.Length);
            Assert.InRange(int.Parse(session.Code), 10, 99);
            Assert.Equal(3, session.Choices.Count);
            Assert.Equal(3, session.Choices.Distinct().Count());
            Assert.Contains(session.Code, session.Choices);
            Assert.All(session.Choices, c => Assert.InRange(int.Parse(c), 10, 99));

            // Wrong pollSecret cannot read status.
            Assert.Null(await service.WaitStatusAsync(session.SessionId, "wrong-secret", TimeSpan.FromMilliseconds(50), CancellationToken.None));

            var decision = service.SelectChoice(session.SessionId, session.Code);
            Assert.True(decision.Approved);
            Assert.Equal(LanPairingService.StatusApproved, decision.Status);
            Assert.NotNull(decision.Device);

            var poll1 = await service.WaitStatusAsync(session.SessionId, start.PollSecret!, TimeSpan.FromMilliseconds(100), CancellationToken.None);
            Assert.NotNull(poll1);
            Assert.Equal(LanPairingService.StatusApproved, poll1!.Status);
            Assert.NotNull(poll1.Pairing);
            Assert.NotNull(devices.Authenticate(poll1.Pairing!.Token, "192.168.1.50"));

            // Token is one-time claim only: second poll returns null.
            var poll2 = await service.WaitStatusAsync(session.SessionId, start.PollSecret!, TimeSpan.FromMilliseconds(50), CancellationToken.None);
            Assert.Null(poll2);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task LanPairing_wrong_choice_immediately_rejects_without_retry()
    {
        var (service, _, path) = CreateService();
        try
        {
            var start = service.StartSession("Pixel 10", null, "android", "phone", "192.168.1.51");
            var session = start.Session!;
            var decoy = session.Choices.First(c => c != session.Code);

            var wrong = service.SelectChoice(session.SessionId, decoy);
            Assert.False(wrong.Approved);
            Assert.Equal(LanPairingService.StatusRejected, wrong.Status);
            Assert.Equal(LanPairingService.ReasonWrongCode, wrong.Reason);

            // Second attempt with the real code must still fail (single-shot).
            var retry = service.SelectChoice(session.SessionId, session.Code);
            Assert.False(retry.Approved);
            Assert.Equal(LanPairingService.StatusRejected, retry.Status);

            var poll = await service.WaitStatusAsync(session.SessionId, start.PollSecret!, TimeSpan.FromMilliseconds(50), CancellationToken.None);
            Assert.NotNull(poll);
            Assert.Equal(LanPairingService.StatusRejected, poll!.Status);
            Assert.Equal(LanPairingService.ReasonWrongCode, poll.Reason);
            Assert.Null(poll.Pairing);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task LanPairing_expires_after_timeout_and_cancels_cleanly()
    {
        var now = DateTimeOffset.UtcNow;
        var (service, _, path) = CreateService(lifetime: TimeSpan.FromSeconds(60), utcNow: () => now);
        try
        {
            var start = service.StartSession("Pixel 10", null, "android", "phone", "192.168.1.52");
            var session = start.Session!;

            now = now.AddSeconds(61);
            var decision = service.SelectChoice(session.SessionId, session.Code);
            Assert.False(decision.Approved);
            Assert.Equal(LanPairingService.StatusExpired, decision.Status);

            var poll = await service.WaitStatusAsync(session.SessionId, start.PollSecret!, TimeSpan.FromMilliseconds(50), CancellationToken.None);
            Assert.NotNull(poll);
            Assert.Equal(LanPairingService.StatusExpired, poll!.Status);

            // Cancel flow
            var start2 = service.StartSession("Pixel 10", null, "android", "phone", "192.168.1.53");
            Assert.False(service.Cancel(start2.Session!.SessionId, "bad-secret"));
            Assert.True(service.Cancel(start2.Session.SessionId, start2.PollSecret!));
            var pollCancel = await service.WaitStatusAsync(start2.Session.SessionId, start2.PollSecret!, TimeSpan.FromMilliseconds(50), CancellationToken.None);
            Assert.Equal(LanPairingService.StatusCancelled, pollCancel!.Status);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LanPairing_conflicts_other_ip_and_rate_limits_failures()
    {
        var (service, _, path) = CreateService();
        try
        {
            var first = service.StartSession("Phone A", null, "android", "phone", "192.168.1.60");
            Assert.Equal(0, first.ErrorStatusCode);

            // Different IP gets 409 while first is pending.
            var conflict = service.StartSession("Phone B", null, "android", "phone", "192.168.1.61");
            Assert.Equal(409, conflict.ErrorStatusCode);

            // Same IP replaces its own pending session.
            var replaced = service.StartSession("Phone A", null, "android", "phone", "192.168.1.60");
            Assert.Equal(0, replaced.ErrorStatusCode);
            Assert.Equal(LanPairingService.StatusCancelled, service.GetSession(first.Session!.SessionId)!.Status);

            // Repeated rejections trigger rate limit (429).
            service.Reject(replaced.Session!.SessionId);
            for (var i = 1; i < LanPairingService.MaxFailuresPerWindow; i++)
            {
                var attempt = service.StartSession("Phone A", null, "android", "phone", "192.168.1.60");
                Assert.Equal(0, attempt.ErrorStatusCode);
                service.Reject(attempt.Session!.SessionId);
            }

            var blocked = service.StartSession("Phone A", null, "android", "phone", "192.168.1.60");
            Assert.Equal(429, blocked.ErrorStatusCode);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void DefaultSyncFolders_follow_PhotoRoot_and_fallback_to_desktop()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "JeekPhotoRootCheck");
        var (rootPhotos, rootScreenshots) = LanPairingService.GetDefaultSyncFolders(tempRoot);
        Assert.Equal(Path.Combine(tempRoot, ServerSettings.DefaultPhonePhotosFolderName), rootPhotos);
        Assert.Equal(Path.Combine(tempRoot, ServerSettings.DefaultPhoneScreenshotsFolderName), rootScreenshots);

        var (fallbackPhotos, fallbackScreenshots) = LanPairingService.GetDefaultSyncFolders("");
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        Assert.Equal(Path.Combine(desktop, ServerSettings.DefaultPhonePhotosFolderName), fallbackPhotos);
        Assert.Equal(Path.Combine(desktop, ServerSettings.DefaultPhoneScreenshotsFolderName), fallbackScreenshots);
    }
}
