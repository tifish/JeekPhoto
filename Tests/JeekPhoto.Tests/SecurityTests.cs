using JeekPhoto.Core.Security;

namespace JeekPhoto.Tests;

public class SecurityTests
{
    [Fact]
    public void Bans_an_address_after_repeated_pairing_failures()
    {
        var guard = new AccessGuard();
        for (var i = 0; i < AccessGuard.MaxPairingFailures - 1; i++)
            guard.PairingFailed("203.0.113.7");
        Assert.False(guard.IsBanned("203.0.113.7"));
        guard.PairingFailed("203.0.113.7");
        Assert.True(guard.IsBanned("203.0.113.7"));
        Assert.False(guard.IsBanned("203.0.113.8"));
    }

    [Fact]
    public void Rate_limits_mesh_challenges_for_non_loopback_ips()
    {
        var guard = new AccessGuard();
        for (var i = 0; i < AccessGuard.MaxMeshChallengesPerMinute; i++)
            Assert.True(guard.TryAllowMeshChallenge("203.0.113.9"));
        Assert.False(guard.TryAllowMeshChallenge("203.0.113.9"));
        Assert.True(guard.TryAllowMeshChallenge("203.0.113.10"));
        for (var i = 0; i < AccessGuard.MaxMeshChallengesPerMinute + 5; i++)
            Assert.True(guard.TryAllowMeshChallenge("127.0.0.1"));
    }

    [Fact]
    public void Never_bans_loopback()
    {
        var guard = new AccessGuard();
        for (var i = 0; i < 100; i++)
            guard.PairingFailed("127.0.0.1");
        Assert.False(guard.IsBanned("127.0.0.1"));
    }

    [Fact]
    public void Pairing_codes_work_once()
    {
        var path = Path.Combine(Path.GetTempPath(), $"jeekphoto-devices-{Guid.NewGuid():N}.json");
        try
        {
            var devices = new DeviceStore(path);
            var pairing = new PairingService(devices);
            var offer = pairing.CreateOffer("Server", ["photo.example.com:52443"], "ABCD");
            var code = System.Web.HttpUtility.ParseQueryString(new Uri(offer.Uri).Query)["c"]!;

            Assert.Null(pairing.Redeem("wrong", "Phone"));
            var paired = pairing.Redeem(code, "Phone");
            Assert.NotNull(paired);
            Assert.Null(pairing.Redeem(code, "Phone again"));

            Assert.NotNull(devices.Authenticate(paired.Value.Token, "198.51.100.1"));
            Assert.DoesNotContain(paired.Value.Token, File.ReadAllText(path));

            var reloaded = new DeviceStore(path);
            Assert.NotNull(reloaded.Authenticate(paired.Value.Token, null));
            Assert.True(reloaded.Revoke(paired.Value.Device.Id));
            Assert.Null(reloaded.Authenticate(paired.Value.Token, null));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Re_pairing_with_same_device_id_rotates_token_without_duplicates()
    {
        var path = Path.Combine(Path.GetTempPath(), $"jeekphoto-devices-{Guid.NewGuid():N}.json");
        try
        {
            var devices = new DeviceStore(path);
            var pairing = new PairingService(devices);

            var offer1 = pairing.CreateOffer("Server", ["127.0.0.1:52443"], "ABCD");
            var code1 = System.Web.HttpUtility.ParseQueryString(new Uri(offer1.Uri).Query)["c"]!;
            var first = pairing.Redeem(code1, "vivo V2454DA", requestedDeviceId: "stable-phone-01", role: "phone");
            Assert.NotNull(first);

            var offer2 = pairing.CreateOffer("Server", ["127.0.0.1:52443"], "ABCD");
            var code2 = System.Web.HttpUtility.ParseQueryString(new Uri(offer2.Uri).Query)["c"]!;
            var second = pairing.Redeem(code2, "vivo V2454DA", requestedDeviceId: "stable-phone-01", role: "phone");
            Assert.NotNull(second);

            Assert.Equal("stable-phone-01", first.Value.Device.Id);
            Assert.Equal("stable-phone-01", second.Value.Device.Id);
            Assert.Single(devices.List());
            Assert.Null(devices.Authenticate(first.Value.Token, null));
            Assert.NotNull(devices.Authenticate(second.Value.Token, "192.168.1.9"));

            var reloaded = new DeviceStore(path);
            Assert.Single(reloaded.List());
            Assert.NotNull(reloaded.Authenticate(second.Value.Token, null));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Ephemeral_pairing_authenticates_and_revokes_without_persisting_or_polluting_mesh()
    {
        var dir = Directory.CreateTempSubdirectory("jeekphoto-ephemeral-");
        try
        {
            var devicesPath = Path.Combine(dir.FullName, "Devices.json");
            var meshPath = Path.Combine(dir.FullName, "Mesh.json");
            var devices = new DeviceStore(devicesPath);
            var mesh = new MeshStore(meshPath);
            var pairing = new PairingService(devices);

            // Seed one persistent viewer with ID "viewer-01" to verify ephemeral pairing never collides with it.
            var (persisted, persistedToken) = devices.AddOrAuthorize("viewer-01", "电脑 FMYPC", role: "viewer");
            Assert.Equal("viewer-01", persisted.Id);

            // Ephemeral pairing with the same requested ID gets an ephemeral-prefixed ID and never touches disk or mesh.
            var offer1 = pairing.CreateOffer("Server", ["127.0.0.1:52443"], "ABCD", ephemeral: true);
            var code1 = System.Web.HttpUtility.ParseQueryString(new Uri(offer1.Uri).Query)["c"]!;
            var ephViewer = pairing.Redeem(code1, "电脑 FMYPC", requestedDeviceId: "viewer-01", role: "viewer");
            Assert.NotNull(ephViewer);
            Assert.True(ephViewer.Value.Device.IsEphemeral);
            Assert.StartsWith("ephemeral-", ephViewer.Value.Device.Id);
            Assert.NotNull(devices.Authenticate(ephViewer.Value.Token, "127.0.0.1"));
            Assert.NotNull(devices.Authenticate(persistedToken, "127.0.0.1"));

            // Ephemeral emulator pairing with its own ID reuses that in-memory slot across re-pairs.
            var offer2 = pairing.CreateOffer("Server", ["10.0.2.2:52443"], "ABCD", ephemeral: true);
            var code2 = System.Web.HttpUtility.ParseQueryString(new Uri(offer2.Uri).Query)["c"]!;
            var ephPhone1 = pairing.Redeem(code2, "Google sdk_gphone64_x86_64", requestedDeviceId: "emu-id-01", role: "phone");
            Assert.NotNull(ephPhone1);
            Assert.True(ephPhone1.Value.Device.IsEphemeral);
            Assert.Equal("emu-id-01", ephPhone1.Value.Device.Id);

            var offer3 = pairing.CreateOffer("Server", ["10.0.2.2:52443"], "ABCD", ephemeral: true);
            var code3 = System.Web.HttpUtility.ParseQueryString(new Uri(offer3.Uri).Query)["c"]!;
            var ephPhone2 = pairing.Redeem(code3, "Google sdk_gphone64_x86_64", requestedDeviceId: "emu-id-01", role: "phone");
            Assert.NotNull(ephPhone2);
            Assert.Equal("emu-id-01", ephPhone2.Value.Device.Id);
            Assert.Null(devices.Authenticate(ephPhone1.Value.Token, null));
            Assert.NotNull(devices.Authenticate(ephPhone2.Value.Token, "127.0.0.1"));

            // Ephemeral devices are visible in-memory, excluded from Mesh directory, and absent after reload.
            Assert.Equal(3, devices.List().Count);
            mesh.SyncLocalClientDevices(devices.List(), "FMYPC");
            var selfEntry = new JeekPhoto.Core.Api.MeshPeerDto(
                DeviceId: mesh.DeviceId,
                Name: "FMYPC",
                Platform: "windows",
                Role: "server",
                Fingerprint: new string('A', 64),
                LanHosts: ["127.0.0.1:52443"],
                PublicHost: null,
                UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var dirIds = mesh.GetDirectorySnapshot(selfEntry).Select(d => d.DeviceId).ToList();
            Assert.Contains("viewer-01", dirIds);
            Assert.DoesNotContain(ephViewer.Value.Device.Id, dirIds);
            Assert.DoesNotContain("emu-id-01", dirIds);

            Assert.True(devices.Revoke("emu-id-01"));
            Assert.Null(devices.Authenticate(ephPhone2.Value.Token, null));

            var reloaded = new DeviceStore(devicesPath);
            Assert.Single(reloaded.List());
            Assert.Equal("viewer-01", reloaded.List()[0].Id);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Re_paired_device_survives_older_revocation_tombstone_in_mesh_gossip()
    {
        var dir = Directory.CreateTempSubdirectory("jeekphoto-repair-mesh-");
        try
        {
            var mesh = new MeshStore(Path.Combine(dir.FullName, "Mesh.json"));
            var revokedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 5_000;
            mesh.RecordRevocation("phone-stable-1", revokedAt);
            Assert.True(mesh.IsRevoked("phone-stable-1"));

            // User explicitly re-pairs the same phone after revocation.
            var priorRevokedAt = mesh.ClearRevocation("phone-stable-1");
            Assert.Equal(revokedAt, priorRevokedAt);
            var repairedAt = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), priorRevokedAt + 1);
            mesh.UpsertDirectoryEntry(new JeekPhoto.Core.Api.MeshPeerDto(
                DeviceId: "phone-stable-1",
                Name: "vivo V2454DA",
                Platform: "android",
                Role: "phone",
                Fingerprint: "",
                LanHosts: [],
                PublicHost: null,
                UpdatedAtMs: repairedAt,
                IntroducedBy: "FMYPC"));
            Assert.False(mesh.IsRevoked("phone-stable-1"));

            // Another PC gossips the older revocation tombstone: the newer re-pairing must win.
            var (_, trustedClients, newlyRevoked, _) = mesh.MergeGossip(
                remoteDirectory: [],
                remoteRevoked: [new JeekPhoto.Core.Api.MeshRevocationDto("phone-stable-1", revokedAt)],
                introducerName: "FENGMINGYUPC");

            Assert.DoesNotContain("phone-stable-1", newlyRevoked);
            Assert.Contains(trustedClients, c => c.DeviceId == "phone-stable-1");
            Assert.False(mesh.IsRevoked("phone-stable-1"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void RemoteConfig_client_device_id_persists_migrates_and_ignores_ephemeral_ids()
    {
        var dir = Directory.CreateTempSubdirectory("jeekphoto-client-id-");
        try
        {
            // Fresh install generates a stable 32-hex ID and reuses it across calls.
            var firstId = JeekPhoto.Client.Remote.RemoteConfig.GetOrCreateClientDeviceId(dir.FullName);
            Assert.True(JeekTools.Sync.MeshTrust.IsValidDeviceId(firstId));
            Assert.Equal(firstId, JeekPhoto.Client.Remote.RemoteConfig.GetOrCreateClientDeviceId(dir.FullName));

            // Ephemeral IDs must never overwrite the persisted client ID.
            JeekPhoto.Client.Remote.RemoteConfig.SaveClientDeviceId(dir.FullName, "ephemeral-" + firstId);
            Assert.Equal(firstId, JeekPhoto.Client.Remote.RemoteConfig.GetOrCreateClientDeviceId(dir.FullName));

            // Existing Pairing.json without ClientId.txt migrates its DeviceId.
            var migratedDir = Directory.CreateTempSubdirectory("jeekphoto-client-migrate-");
            try
            {
                var legacy = new JeekPhoto.Client.Remote.RemoteConfig
                {
                    ServerName = "FMYPC",
                    Hosts = ["127.0.0.1:52187"],
                    Fingerprint = new string('A', 64),
                    DeviceId = "e4dU0iuz",
                    Token = "test-token",
                };
                legacy.Save(JeekPhoto.Client.Remote.RemotePhotoSource.ConfigPath(migratedDir.FullName));
                Assert.Equal("e4dU0iuz", JeekPhoto.Client.Remote.RemoteConfig.GetOrCreateClientDeviceId(migratedDir.FullName));
            }
            finally
            {
                migratedDir.Delete(recursive: true);
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("192.168.1.10:52443", true)]
    [InlineData("10.0.2.2:52443", true)]
    [InlineData("172.16.0.5:52443", true)]
    [InlineData("172.31.255.1:52443", true)]
    [InlineData("127.0.0.1:52443", true)]
    [InlineData("localhost:52443", true)]
    [InlineData("nas.local:52443", true)]
    [InlineData("[::1]:52443", true)]
    [InlineData("[fe80::1]:52443", true)]
    [InlineData("[fd12:3456::1]:52443", true)]
    [InlineData("172.32.0.1:52443", false)]
    [InlineData("8.8.8.8:52443", false)]
    [InlineData("photo.example.com:52443", false)]
    public void Classifies_lan_and_public_hosts(string host, bool expectedLan)
    {
        Assert.Equal(expectedLan, PairingService.IsLanHost(host));
        Assert.Equal(expectedLan, JeekPhoto.Client.Remote.ServerConnection.IsLanHost(host));
    }

    [Fact]
    public void Pairing_offer_lists_lan_hosts_before_public_host()
    {
        var path = Path.Combine(Path.GetTempPath(), $"jeekphoto-devices-{Guid.NewGuid():N}.json");
        try
        {
            var pairing = new PairingService(new DeviceStore(path));
            var offer = pairing.CreateOffer("Server", ["photo.example.com:52443", "192.168.1.20:52443", "10.0.0.5:52443"], "ABCD");

            Assert.Equal(["192.168.1.20:52443", "10.0.0.5:52443", "photo.example.com:52443"], offer.Hosts);
            Assert.Equal(["192.168.1.20:52443", "10.0.0.5:52443"], offer.LanHosts);
            Assert.Equal("photo.example.com:52443", offer.PublicHost);

            var query = System.Web.HttpUtility.ParseQueryString(new Uri(offer.Uri).Query);
            Assert.Equal("192.168.1.20:52443,10.0.0.5:52443,photo.example.com:52443", query["h"]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Configured_lan_host_overrides_auto_detected_lan_addresses()
    {
        var settings = new JeekPhoto.Core.ServerSettings
        {
            LanHost = "192.168.1.88, 10.0.0.9:52999",
            PublicHost = "photo.example.com",
            PublicPort = 54443,
        };
        var addresses = PairingService.GetAddresses(settings, 52443);

        Assert.Equal(["192.168.1.88:52443", "10.0.0.9:52999"], addresses.LanHosts);
        Assert.Equal("photo.example.com:54443", addresses.PublicHost);
        Assert.Equal(["192.168.1.88:52443", "10.0.0.9:52999", "photo.example.com:54443"], addresses.AllHosts);
        Assert.True(PairingService.TryValidateConfiguredLanHosts(settings.LanHost, out _));
        Assert.False(PairingService.TryValidateConfiguredLanHosts("192.168.1.88:99999", out _));
    }

    [Fact]
    public void Proxy_protocol_v2_parses_ipv4_and_ipv6_and_passes_through_tls()
    {
        var tlsClientHello = new byte[] { 0x16, 0x03, 0x01, 0x00, 0x04, 0xDE, 0xAD };

        // Direct TLS ClientHello is immediately recognized as non-PROXY with 0 bytes consumed.
        var tlsSeq = new System.Buffers.ReadOnlySequence<byte>(tlsClientHello);
        Assert.Equal(ProxyProtocolV2.ParseStatus.NotProxy,
            ProxyProtocolV2.TryParse(tlsSeq, out var tlsConsumed, out var tlsIp, out _));
        Assert.Equal(tlsSeq.Start, tlsConsumed);
        Assert.Null(tlsIp);

        // IPv4 PROXY v2 header restores client IP & port and advances right to TLS ClientHello.
        var v4Header = ProxyProtocolV2.BuildHeader(
            System.Net.IPAddress.Parse("203.0.113.55"), 41234,
            System.Net.IPAddress.Parse("192.168.1.7"), 52187);
        var v4Full = v4Header.Concat(tlsClientHello).ToArray();
        var v4Seq = new System.Buffers.ReadOnlySequence<byte>(v4Full);
        Assert.Equal(ProxyProtocolV2.ParseStatus.Parsed,
            ProxyProtocolV2.TryParse(v4Seq, out var v4Consumed, out var v4Ip, out var v4Port));
        Assert.Equal("203.0.113.55", v4Ip?.ToString());
        Assert.Equal(41234, v4Port);
        Assert.Equal(tlsClientHello, System.Buffers.BuffersExtensions.ToArray(v4Seq.Slice(v4Consumed)));

        // IPv6 PROXY v2 header restores client IPv6 address.
        var v6Header = ProxyProtocolV2.BuildHeader(
            System.Net.IPAddress.Parse("2001:db8::42"), 51234,
            System.Net.IPAddress.Parse("::1"), 52187);
        var v6Seq = new System.Buffers.ReadOnlySequence<byte>(v6Header.Concat(tlsClientHello).ToArray());
        Assert.Equal(ProxyProtocolV2.ParseStatus.Parsed,
            ProxyProtocolV2.TryParse(v6Seq, out var v6Consumed, out var v6Ip, out var v6Port));
        Assert.Equal("2001:db8::42", v6Ip?.ToString());
        Assert.Equal(51234, v6Port);
        Assert.Equal(tlsClientHello, System.Buffers.BuffersExtensions.ToArray(v6Seq.Slice(v6Consumed)));

        // Partial signature requests more data instead of failing prematurely.
        var partialSeq = new System.Buffers.ReadOnlySequence<byte>(v4Header[..8]);
        Assert.Equal(ProxyProtocolV2.ParseStatus.NeedMoreData,
            ProxyProtocolV2.TryParse(partialSeq, out _, out _, out _));

        // Oversized payload length is rejected as invalid.
        var badHeader = (byte[])v4Header.Clone();
        badHeader[14] = 0xFF;
        badHeader[15] = 0xFF;
        Assert.Equal(ProxyProtocolV2.ParseStatus.Invalid,
            ProxyProtocolV2.TryParse(new System.Buffers.ReadOnlySequence<byte>(badHeader), out _, out _, out _));
    }

    [Fact]
    public async Task Proxy_protocol_v2_middleware_only_accepts_loopback_peers()
    {
        var tlsClientHello = new byte[] { 0x16, 0x03, 0x01, 0x00, 0x04, 0xDE, 0xAD };
        var header = ProxyProtocolV2.BuildHeader(
            System.Net.IPAddress.Parse("203.0.113.77"), 45678,
            System.Net.IPAddress.Parse("127.0.0.1"), 52187);

        // Loopback source IP (local frp) with PROXY v2 header is parsed and marked proxied.
        foreach (var loopback in new[]
        {
            System.Net.IPAddress.Loopback,
            System.Net.IPAddress.IPv6Loopback,
            System.Net.IPAddress.Loopback.MapToIPv6(),
        })
        {
            var proxiedCtx = new FakeConnectionContext(
                new System.Net.IPEndPoint(loopback, 12345),
                header.Concat(tlsClientHello).ToArray());
            var proxiedPayload = Array.Empty<byte>();
            await ProxyProtocolV2.HandleConnectionAsync(proxiedCtx, async ctx =>
            {
                var res = await ctx.Transport.Input.ReadAsync();
                proxiedPayload = System.Buffers.BuffersExtensions.ToArray(res.Buffer);
                ctx.Transport.Input.AdvanceTo(res.Buffer.End);
            });
            Assert.Equal("203.0.113.77", ((System.Net.IPEndPoint)proxiedCtx.RemoteEndPoint!).Address.ToString());
            Assert.Equal(45678, ((System.Net.IPEndPoint)proxiedCtx.RemoteEndPoint!).Port);
            Assert.Equal(true, proxiedCtx.Items[ProxyProtocolV2.ProxiedItemKey]);
            Assert.Equal(tlsClientHello, proxiedPayload);
        }

        // Loopback with plain TLS passes through untouched.
        var directLoopbackCtx = new FakeConnectionContext(
            new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 12345),
            tlsClientHello);
        var directLoopbackPayload = Array.Empty<byte>();
        await ProxyProtocolV2.HandleConnectionAsync(directLoopbackCtx, async ctx =>
        {
            var res = await ctx.Transport.Input.ReadAsync();
            directLoopbackPayload = System.Buffers.BuffersExtensions.ToArray(res.Buffer);
            ctx.Transport.Input.AdvanceTo(res.Buffer.End);
        });
        Assert.Equal("127.0.0.1", ((System.Net.IPEndPoint)directLoopbackCtx.RemoteEndPoint!).Address.ToString());
        Assert.False(directLoopbackCtx.Items.ContainsKey(ProxyProtocolV2.ProxiedItemKey));
        Assert.Equal(tlsClientHello, directLoopbackPayload);

        // Non-loopback source IP sending a forged PROXY v2 header is NOT parsed or trusted.
        var forgedBytes = header.Concat(tlsClientHello).ToArray();
        var remoteCtx = new FakeConnectionContext(
            new System.Net.IPEndPoint(System.Net.IPAddress.Parse("198.51.100.9"), 12345),
            forgedBytes);
        var remotePayload = Array.Empty<byte>();
        await ProxyProtocolV2.HandleConnectionAsync(remoteCtx, async ctx =>
        {
            var res = await ctx.Transport.Input.ReadAsync();
            remotePayload = System.Buffers.BuffersExtensions.ToArray(res.Buffer);
            ctx.Transport.Input.AdvanceTo(res.Buffer.End);
        });
        Assert.Equal("198.51.100.9", ((System.Net.IPEndPoint)remoteCtx.RemoteEndPoint!).Address.ToString());
        Assert.False(remoteCtx.Items.ContainsKey(ProxyProtocolV2.ProxiedItemKey));
        Assert.Equal(forgedBytes, remotePayload);
    }

    private sealed class FakeConnectionContext : Microsoft.AspNetCore.Connections.ConnectionContext
    {
        private readonly System.IO.Pipelines.Pipe _inPipe = new();
        private readonly System.IO.Pipelines.Pipe _outPipe = new();
        private readonly System.IO.Pipelines.IDuplexPipe _transport;

        public FakeConnectionContext(System.Net.EndPoint remoteEndPoint, byte[] incomingBytes)
        {
            RemoteEndPoint = remoteEndPoint;
            _inPipe.Writer.WriteAsync(incomingBytes).AsTask().GetAwaiter().GetResult();
            _inPipe.Writer.Complete();
            _transport = new DuplexPipe(_inPipe.Reader, _outPipe.Writer);
        }

        public override string ConnectionId { get; set; } = Guid.NewGuid().ToString("N");
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; } =
            new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        public override IDictionary<object, object?> Items { get; set; } = new Dictionary<object, object?>();
        public override System.IO.Pipelines.IDuplexPipe Transport
        {
            get => _transport;
            set => throw new NotSupportedException();
        }
        public override System.Net.EndPoint? RemoteEndPoint { get; set; }

        private sealed class DuplexPipe(System.IO.Pipelines.PipeReader input, System.IO.Pipelines.PipeWriter output)
            : System.IO.Pipelines.IDuplexPipe
        {
            public System.IO.Pipelines.PipeReader Input => input;
            public System.IO.Pipelines.PipeWriter Output => output;
        }
    }
}
