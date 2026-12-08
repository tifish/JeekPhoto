using System.Net;
using System.Net.Sockets;
using JeekPhoto.Client;
using JeekPhoto.Client.Remote;
using JeekPhoto.Core;
using JeekPhoto.Core.People;
using JeekPhoto.Core.Security;
using JeekPhoto.Core.Sync;
using JeekTools.Sync;

namespace JeekPhoto.Tests;

public class MeshSyncTests
{
    [Fact]
    public void MeshTrust_isolates_services_handles_hex_case_and_prevents_challenge_replay()
    {
        var key = MeshTrust.GenerateKeyHex();
        var pinUpper = MeshTrust.GenerateKeyHex().ToUpperInvariant();
        var pinLower = pinUpper.ToLowerInvariant();
        var store = new MeshChallengeStore(TimeSpan.FromMinutes(2));

        var nonce = store.Issue("device-alpha");
        var photoProof = MeshTrust.ComputeAuthProof(key, nonce, "device-alpha", pinUpper, service: MeshSyncService.ServiceName);

        Assert.True(MeshTrust.VerifyAuthProof([key], nonce, "device-alpha", pinLower, photoProof, service: MeshSyncService.ServiceName));
        Assert.False(MeshTrust.VerifyAuthProof([key], nonce, "device-alpha", pinLower, photoProof, service: "jeekmusic"));
        Assert.False(MeshTrust.VerifyAuthProof([key], nonce, "device-other", pinLower, photoProof, service: MeshSyncService.ServiceName));

        var otherNonce = store.Issue("device-alpha");
        Assert.False(store.TryConsume("device-other", otherNonce));
        Assert.True(store.TryConsume("device-alpha", nonce));
        // Second consumption must fail (replay protection).
        Assert.False(store.TryConsume("device-alpha", nonce));
    }

    [Fact]
    public async Task Three_pc_mesh_auto_authorizes_offline_introducer_and_syncs_metadata_bidirectionally()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-3pc-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        PhotoServer? serverC = null;
        try
        {
            serverA = await StartTestServerAsync(root.FullName, "PC-A");
            serverB = await StartTestServerAsync(root.FullName, "PC-B");
            serverC = await StartTestServerAsync(root.FullName, "PC-C");

            // 1) PC-B pairs with PC-A.
            var offerA = serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]);
            var peerAOnB = await serverB.MeshSync.PairWithServerAsync(offerA.Uri);
            Assert.Equal(serverA.Mesh.DeviceId, peerAOnB.DeviceId);
            Assert.True(peerAOnB.SyncEnabled);
            Assert.Equal("direct", peerAOnB.Source);
            Assert.Equal(serverA.Mesh.MeshId, serverB.Mesh.MeshId);

            // 2) PC-C pairs ONLY with PC-B (never directly with PC-A).
            var offerB = serverB.CreatePairingOffer([$"127.0.0.1:{serverB.Port}"]);
            var peerBOnC = await serverC.MeshSync.PairWithServerAsync(offerB.Uri);
            Assert.Equal(serverB.Mesh.DeviceId, peerBOnC.DeviceId);
            Assert.Equal(serverA.Mesh.MeshId, serverC.Mesh.MeshId);

            // PC-C should have auto-discovered PC-A via mesh gossip with SyncEnabled=false and HasToken=false!
            var discoveredAOnC = serverC.Mesh.GetPeer(serverA.Mesh.DeviceId);
            Assert.NotNull(discoveredAOnC);
            Assert.Equal("mesh", discoveredAOnC.Source);
            Assert.False(discoveredAOnC.SyncEnabled);
            Assert.False(discoveredAOnC.HasToken);

            // 3) Shut down introducer PC-B completely (offline!).
            await serverB.DisposeAsync();
            serverB = null;

            // Add distinct Favorites & People on PC-A and PC-C.
            serverA.Favorites.Set(@"2026\0101.Trip\IMG_A.jpg", true);
            serverA.PeopleStore.Update(list =>
            {
                list.Add(new PersonRecord
                {
                    Id = "person-alice",
                    Name = "Alice",
                    Faces = [new FaceRef(@"2026\0101.Trip\IMG_A.jpg", 0.1f, 0.2f, 0.3f, 0.3f)],
                });
                return true;
            });
            serverC.Favorites.Set(@"2026\0202.Home\IMG_C.jpg", true);

            // 4) Enable sync with PC-A on PC-C and trigger sync (PC-B is offline!).
            Assert.True(serverC.Mesh.SetPeerSyncEnabled(serverA.Mesh.DeviceId, true));
            var synced = await serverC.MeshSync.SyncPeerAsync(serverA.Mesh.DeviceId, waitIfBusy: true);
            Assert.True(synced);

            // Verify zero-re-pair transitive auto-authorization succeeded!
            var peerAOnCAfter = serverC.Mesh.GetPeer(serverA.Mesh.DeviceId)!;
            Assert.True(peerAOnCAfter.HasToken);
            Assert.Null(peerAOnCAfter.LastError);

            var cDeviceOnA = serverA.Devices.List().FirstOrDefault(d => d.Id == serverC.Mesh.DeviceId);
            Assert.NotNull(cDeviceOnA);
            Assert.Equal("mesh", cDeviceOnA.Source);
            Assert.Equal("server", cDeviceOnA.Role);

            // Verify bidirectional Favorites & People sync!
            Assert.Contains(@"2026\0101.Trip\IMG_A.jpg", serverC.Favorites.Paths());
            Assert.Contains(@"2026\0202.Home\IMG_C.jpg", serverC.Favorites.Paths());
            Assert.Contains(@"2026\0101.Trip\IMG_A.jpg", serverA.Favorites.Paths());
            Assert.Contains(@"2026\0202.Home\IMG_C.jpg", serverA.Favorites.Paths());
            Assert.Contains(serverC.PeopleStore.Snapshot(), p => p.Id == "person-alice" && p.Name == "Alice");
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            if (serverC is not null) await serverC.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task Viewer_switches_mesh_servers_without_repairing_and_honors_revocation()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-viewer-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        try
        {
            serverA = await StartTestServerAsync(root.FullName, "PC-A");
            serverB = await StartTestServerAsync(root.FullName, "PC-B");

            // Connect PC-A and PC-B into one mesh.
            var offerAForB = serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]);
            await serverB.MeshSync.PairWithServerAsync(offerAForB.Uri);

            // Viewer pairs ONLY with PC-A.
            var offerAForViewer = serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]);
            var link = PairingLink.Parse(offerAForViewer.Uri)!;
            var viewerConfig = await Pairing.PairAsync(link, "LivingRoom-Viewer");
            Assert.Equal(serverA.Mesh.MeshId, viewerConfig.MeshId);
            Assert.True(MeshTrust.IsValidHex64(viewerConfig.MeshKey));

            var serverBEntry = viewerConfig.MeshServers.FirstOrDefault(s => s.DeviceId == serverB.Mesh.DeviceId);
            Assert.NotNull(serverBEntry);
            Assert.Equal("mesh", serverBEntry.Source);

            // PC-A goes completely offline!
            await serverA.DisposeAsync();
            serverA = null;

            // Viewer switches directly to PC-B using mesh auto-auth (no QR code, no re-pairing!).
            var switched = await Pairing.MeshSwitchAsync(viewerConfig, serverBEntry, "LivingRoom-Viewer");
            Assert.Equal(serverB.Mesh.DeviceId, switched.ServerDeviceId);
            Assert.Equal(serverB.CertificateFingerprint, switched.Fingerprint);
            Assert.NotEmpty(switched.Token);
            Assert.NotNull(serverB.Devices.Authenticate(switched.Token, "127.0.0.1"));

            // Revoke the viewer on PC-B -> token stops working and subsequent mesh switch is rejected.
            Assert.True(serverB.RevokeDevice(switched.DeviceId));
            Assert.Null(serverB.Devices.Authenticate(switched.Token, "127.0.0.1"));
            await Assert.ThrowsAsync<PhotoSourceException>(() =>
                Pairing.MeshSwitchAsync(viewerConfig, serverBEntry, "LivingRoom-Viewer"));
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    private static async Task<PhotoServer> StartTestServerAsync(string rootDir, string name)
    {
        var appDir = Path.Combine(rootDir, name);
        var photosDir = Path.Combine(appDir, "Photos");
        Directory.CreateDirectory(photosDir);
        var port = GetFreeTcpPort();
        var settings = new ServerSettings
        {
            PhotoRoot = photosDir,
            ServerName = name,
            Port = port,
            LanHost = $"127.0.0.1:{port}",
            ServerEnabled = true,
        };
        var server = new PhotoServer(new AppPaths(appDir), settings, port);
        await server.StartAsync();
        Assert.True(server.IsRunning, $"Server {name} failed to start: {server.ListenError}");
        return server;
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
