using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dapper;
using JeekPhoto.Client;
using JeekPhoto.Client.Remote;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Content;
using JeekPhoto.Core.People;
using JeekPhoto.Core.Security;
using JeekPhoto.Core.Sync;
using JeekTools.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using NetVips;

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
            Assert.Equal("direct", peerAOnB.Source);
            Assert.Equal(serverA.Mesh.MeshId, serverB.Mesh.MeshId);

            // 2) PC-C pairs ONLY with PC-B (never directly with PC-A).
            var offerB = serverB.CreatePairingOffer([$"127.0.0.1:{serverB.Port}"]);
            var peerBOnC = await serverC.MeshSync.PairWithServerAsync(offerB.Uri);
            Assert.Equal(serverB.Mesh.DeviceId, peerBOnC.DeviceId);
            Assert.Equal(serverA.Mesh.MeshId, serverC.Mesh.MeshId);

            // PC-C should have auto-discovered PC-A via mesh gossip (no per-device sync toggle required!).
            var discoveredAOnC = serverC.Mesh.GetPeer(serverA.Mesh.DeviceId);
            Assert.NotNull(discoveredAOnC);
            Assert.Equal("mesh", discoveredAOnC.Source);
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

            // 4) Trigger sync directly without any per-device sync toggle (PC-B is offline!).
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

    [Fact]
    public async Task Desktop_mesh_pairing_propagates_existing_phones_new_phones_renames_and_mesh_key_upgrade()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-phones-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        PhotoServer? serverC = null;
        try
        {
            serverA = await StartTestServerAsync(root.FullName, "PC-A");
            serverB = await StartTestServerAsync(root.FullName, "PC-B");
            serverC = await StartTestServerAsync(root.FullName, "PC-C");

            // 1) Phone-1 pairs directly with PC-A; Phone-2 pairs directly with PC-B (two independent meshes!).
            var phone1Pair = await PairPhoneAsync(serverA, "phone-one-id", "Pixel-A");
            var phone2Pair = await PairPhoneAsync(serverB, "phone-two-id", "Pixel-B");
            Assert.NotEqual(phone1Pair.MeshId, phone2Pair.MeshId);

            // 2) PC-B pairs with PC-A -> meshes merge into PC-A's MeshId/MeshKey.
            var offerA = serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]);
            await serverB.MeshSync.PairWithServerAsync(offerA.Uri);

            // Both desktops automatically inherit each other's paired phone (no per-device sync toggle).
            var phone1OnB = serverB.Devices.List().FirstOrDefault(d => d.Id == "phone-one-id");
            Assert.NotNull(phone1OnB);
            Assert.Equal("phone", phone1OnB.Role);
            Assert.Equal("mesh", phone1OnB.Source);
            Assert.Equal("Pixel-A", phone1OnB.Name);

            var phone2OnA = serverA.Devices.List().FirstOrDefault(d => d.Id == "phone-two-id");
            Assert.NotNull(phone2OnA);
            Assert.Equal("phone", phone2OnA.Role);
            Assert.Equal("mesh", phone2OnA.Source);
            Assert.Equal("Pixel-B", phone2OnA.Name);

            // 3) Phone-1 authenticates directly to PC-B via MeshTrust without re-pairing.
            var phone1AuthB = await MeshAuthPhoneAsync(serverB, "phone-one-id", "Pixel-A", phone1Pair.MeshKey!);
            Assert.NotEmpty(phone1AuthB.Token);
            Assert.NotNull(serverB.Devices.Authenticate(phone1AuthB.Token, "127.0.0.1"));
            // Server directory returned to phone contains only desktop servers (PC-A & PC-B), not other phones.
            Assert.All(phone1AuthB.MeshDirectory, entry => Assert.Equal("server", entry.Role));
            Assert.Contains(phone1AuthB.MeshDirectory, e => e.DeviceId == serverA.Mesh.DeviceId && e.Fingerprint == serverA.CertificateFingerprint);
            Assert.Contains(phone1AuthB.MeshDirectory, e => e.DeviceId == serverB.Mesh.DeviceId && e.Fingerprint == serverB.CertificateFingerprint);

            // 4) PC-C joins PC-A (knows only PC-A's MeshKey, NOT PC-B's old MeshKey).
            var offerAForC = serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]);
            await serverC.MeshSync.PairWithServerAsync(offerAForC.Uri);
            // Propagate PC-C from PC-A to PC-B deterministically.
            await serverA.MeshSync.GossipAllPeersAsync(waitIfBusy: true);

            // Phone-2 (holding PC-B's OLD MeshId/MeshKey) gossips with PC-B using its existing Bearer token:
            // PC-B accepts the old MeshId, returns ALL desktop servers (A, B, C) and upgrades Phone-2 to the merged MeshKey!
            var gossipForPhone2 = await GossipAsClientAsync(serverB, phone2Pair.Token, phone2Pair.MeshId!, "phone-two-id", "Pixel-B");
            Assert.Equal(serverA.Mesh.MeshId, gossipForPhone2.MeshId);
            Assert.True(MeshTrust.IsValidHex64(gossipForPhone2.MeshKey));
            Assert.Contains(gossipForPhone2.Directory, e => e.DeviceId == serverA.Mesh.DeviceId);
            Assert.Contains(gossipForPhone2.Directory, e => e.DeviceId == serverB.Mesh.DeviceId);
            Assert.Contains(gossipForPhone2.Directory, e => e.DeviceId == serverC.Mesh.DeviceId);

            // Phone-2 now connects directly to PC-C using the upgraded MeshKey without scanning any QR code!
            var phone2AuthC = await MeshAuthPhoneAsync(serverC, "phone-two-id", "Pixel-B", gossipForPhone2.MeshKey!);
            Assert.NotNull(serverC.Devices.Authenticate(phone2AuthC.Token, "127.0.0.1"));

            // 5) New phone pairs with PC-A later, and Phone-1 is renamed on PC-A -> gossip propagates to PC-B.
            await PairPhoneAsync(serverA, "phone-three-id", "Pixel-New");
            Assert.True(serverA.Devices.Rename("phone-one-id", "Pixel-A-Renamed"));
            await serverA.MeshSync.GossipAllPeersAsync(waitIfBusy: true);

            var phone3OnB = serverB.Devices.List().FirstOrDefault(d => d.Id == "phone-three-id");
            Assert.NotNull(phone3OnB);
            Assert.Equal("Pixel-New", phone3OnB.Name);

            var renamedPhone1OnB = serverB.Devices.List().FirstOrDefault(d => d.Id == "phone-one-id");
            Assert.NotNull(renamedPhone1OnB);
            Assert.Equal("Pixel-A-Renamed", renamedPhone1OnB.Name);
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
    public async Task Revocation_propagates_across_desktops_and_removes_untrusted_phone_and_server()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-revoke-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        PhotoServer? serverC = null;
        try
        {
            serverA = await StartTestServerAsync(root.FullName, "PC-A");
            serverB = await StartTestServerAsync(root.FullName, "PC-B");
            serverC = await StartTestServerAsync(root.FullName, "PC-C");

            var phone1 = await PairPhoneAsync(serverA, "phone-revoke-target", "Pixel-Revoke");
            var phone2 = await PairPhoneAsync(serverA, "phone-observer", "Pixel-Observer");

            await serverB.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);
            await serverC.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);

            var phone1AuthB = await MeshAuthPhoneAsync(serverB, "phone-revoke-target", "Pixel-Revoke", phone1.MeshKey!);
            Assert.NotNull(serverB.Devices.Authenticate(phone1AuthB.Token, "127.0.0.1"));

            // 1) Revoke Phone-1 on PC-B -> propagate to PC-A.
            Assert.True(serverB.RevokeDevice("phone-revoke-target"));
            await serverB.MeshSync.GossipAllPeersAsync(waitIfBusy: true);

            Assert.Null(serverB.Devices.Authenticate(phone1AuthB.Token, "127.0.0.1"));
            Assert.Null(serverA.Devices.Authenticate(phone1.Token, "127.0.0.1"));
            Assert.True(serverA.Mesh.IsRevoked("phone-revoke-target"));

            // Subsequent mesh challenge for revoked phone must be rejected (403).
            using var clientA = CreatePinnedTestClient(serverA.CertificateFingerprint);
            using var challengeResp = await clientA.PostAsJsonAsync(
                $"https://127.0.0.1:{serverA.Port}/api/v1/mesh/challenge",
                new MeshChallengeRequest("phone-revoke-target"),
                ApiJsonContext.Default.MeshChallengeRequest);
            Assert.Equal(HttpStatusCode.Forbidden, challengeResp.StatusCode);

            // 2) Revoke desktop server PC-C on PC-A -> PC-B and Phone-Observer drop PC-C and receive its tombstone.
            Assert.True(serverA.RevokeDevice(serverC.Mesh.DeviceId));
            await serverA.MeshSync.GossipAllPeersAsync(waitIfBusy: true);
            Assert.Null(serverB.Mesh.GetPeer(serverC.Mesh.DeviceId));
            Assert.True(serverB.Mesh.IsRevoked(serverC.Mesh.DeviceId));

            var observerGossip = await GossipAsClientAsync(serverA, phone2.Token, phone2.MeshId!, "phone-observer", "Pixel-Observer");
            Assert.DoesNotContain(observerGossip.Directory, e => e.DeviceId == serverC.Mesh.DeviceId);
            Assert.Contains(observerGossip.Revoked, r => r.DeviceId == serverC.Mesh.DeviceId);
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
    public async Task Mesh_gossip_rejects_forged_fingerprints_pin_hijacking_and_unauthorized_injections()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-security-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        try
        {
            serverA = await StartTestServerAsync(root.FullName, "PC-A");
            serverB = await StartTestServerAsync(root.FullName, "PC-B");
            await serverB.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var originalPinB = serverB.CertificateFingerprint;
            var attackerPin = new string('f', 64);

            // 1) Direct MeshStore validation rejects empty/malformed server pin, malformed phone pin, and pin hijacking.
            var forgedEntries = new List<MeshPeerDto>
            {
                // Empty fingerprint on server
                new("forged-empty-pin", "BadPC1", "windows", "server", "", ["127.0.0.1:59991"], null, nowMs + 1000),
                // Malformed (non-64 hex) fingerprint on server
                new("forged-bad-pin", "BadPC2", "windows", "server", "not-a-valid-sha256", ["127.0.0.1:59992"], null, nowMs + 1000),
                // Valid pin but no valid host:port
                new("forged-no-host", "BadPC3", "windows", "server", attackerPin, ["not a host"], null, nowMs + 1000),
                // Malformed non-empty fingerprint on phone
                new("forged-phone-pin", "BadPhone", "android", "phone", "xyz-invalid", [], null, nowMs + 1000),
                // Pin hijacking attempt against existing PC-B with newer timestamp
                new(serverB.Mesh.DeviceId, "Hijacked-PC-B", "windows", "server", attackerPin, ["127.0.0.1:59999"], null, nowMs + 5000),
            };
            var (discovered, trustedClients, _, _) = serverA.Mesh.MergeGossip(forgedEntries, null, "untrusted");
            Assert.Empty(discovered);
            Assert.DoesNotContain(trustedClients, c => c.DeviceId == "forged-phone-pin");
            Assert.Null(serverA.Mesh.GetPeer("forged-empty-pin"));
            Assert.Null(serverA.Mesh.GetPeer("forged-bad-pin"));
            Assert.Null(serverA.Mesh.GetPeer("forged-no-host"));
            Assert.Equal(originalPinB, serverA.Mesh.GetPeer(serverB.Mesh.DeviceId)!.Fingerprint);

            // 2) Unauthenticated / wrong MeshId gossip requests are rejected (401 / 403).
            using var clientA = CreatePinnedTestClient(serverA.CertificateFingerprint);
            using (var unauth = await clientA.PostAsJsonAsync(
                $"https://127.0.0.1:{serverA.Port}/api/v1/mesh/gossip",
                new MeshGossipRequest(serverA.Mesh.MeshId, [], []),
                ApiJsonContext.Default.MeshGossipRequest))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
            }

            var phone = await PairPhoneAsync(serverA, "phone-sec-test", "Pixel-Sec");
            using (var wrongMeshReq = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{serverA.Port}/api/v1/mesh/gossip")
            {
                Content = JsonContent.Create(new MeshGossipRequest(new string('0', 32), [], []), ApiJsonContext.Default.MeshGossipRequest),
            })
            {
                wrongMeshReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phone.Token);
                using var wrongMeshResp = await clientA.SendAsync(wrongMeshReq);
                Assert.Equal(HttpStatusCode.Forbidden, wrongMeshResp.StatusCode);
            }

            // 3) Authenticated phone CANNOT inject rogue server, rogue phone, or rogue revocation into server's mesh.
            using (var injectReq = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{serverA.Port}/api/v1/mesh/gossip")
            {
                Content = JsonContent.Create(
                    new MeshGossipRequest(
                        serverA.Mesh.MeshId,
                        Directory:
                        [
                            new MeshPeerDto("rogue-server-id", "RoguePC", "windows", "server", attackerPin, ["127.0.0.1:59998"], null, nowMs + 5000),
                            new MeshPeerDto("rogue-phone-id", "RoguePhone", "android", "phone", "", [], null, nowMs + 5000),
                        ],
                        Revoked: [new MeshRevocationDto(serverB.Mesh.DeviceId, nowMs + 5000)]),
                    ApiJsonContext.Default.MeshGossipRequest),
            })
            {
                injectReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phone.Token);
                using var injectResp = await clientA.SendAsync(injectReq);
                Assert.Equal(HttpStatusCode.OK, injectResp.StatusCode);
            }
            Assert.Null(serverA.Mesh.GetPeer("rogue-server-id"));
            Assert.DoesNotContain(serverA.Devices.List(), d => d.Id == "rogue-phone-id");
            Assert.False(serverA.Mesh.IsRevoked(serverB.Mesh.DeviceId));
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task Legacy_and_keyless_clients_bootstrap_mesh_key_via_gossip_without_repairing()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-legacy-key-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        try
        {
            serverA = await StartTestServerAsync(root.FullName, "PC-A");
            serverB = await StartTestServerAsync(root.FullName, "PC-B");
            await serverB.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);

            // Simulate a phone paired before Mesh existed (valid Bearer token + legacy 8-char deviceId, no meshId/meshKey).
            var (legacyDevice, legacyToken) = serverA.Devices.AddOrAuthorize("GVlP1Ygx", "Legacy-Phone", source: "direct", role: "phone");
            using var clientA = CreatePinnedTestClient(serverA.CertificateFingerprint);

            // 1) Empty meshId bootstrap succeeds for authenticated non-server clients and returns meshId + meshKey + servers.
            var bootstrap = await GossipAsClientAsync(serverA, legacyToken, "", legacyDevice.Id, legacyDevice.Name);
            Assert.Equal(serverA.Mesh.MeshId, bootstrap.MeshId);
            Assert.True(MeshTrust.IsValidHex64(bootstrap.MeshKey));
            Assert.Contains(bootstrap.Directory, d => d.DeviceId == serverB.Mesh.DeviceId && d.Role == "server");

            // 2) A client that already learned current MeshId (e.g., via SSE) without MeshKey also recovers MeshKey on gossip.
            var recovery = await GossipAsClientAsync(serverA, legacyToken, serverA.Mesh.MeshId, legacyDevice.Id, legacyDevice.Name);
            Assert.Equal(serverA.Mesh.MeshId, recovery.MeshId);
            Assert.Equal(bootstrap.MeshKey, recovery.MeshKey);

            // 3) Using the recovered MeshKey, the legacy phone switches directly to PC-B without re-pairing!
            var authB = await MeshAuthPhoneAsync(serverB, legacyDevice.Id, legacyDevice.Name, recovery.MeshKey!);
            Assert.Equal(legacyDevice.Id, authB.DeviceId);
            Assert.False(string.IsNullOrWhiteSpace(authB.Token));

            // 4) Server role caller with empty MeshId is still rejected (403).
            var (_, serverToken) = serverA.Devices.AddOrAuthorize(MeshTrust.GenerateIdHex(), "Rogue-Server", source: "direct", role: "server");
            using (var emptyServerReq = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{serverA.Port}/api/v1/mesh/gossip")
            {
                Content = JsonContent.Create(new MeshGossipRequest("", [], []), ApiJsonContext.Default.MeshGossipRequest),
            })
            {
                emptyServerReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", serverToken);
                using var emptyServerResp = await clientA.SendAsync(emptyServerReq);
                Assert.Equal(HttpStatusCode.Forbidden, emptyServerResp.StatusCode);
            }

            // 5) Revoked phone with empty MeshId is still rejected (403).
            serverA.Mesh.RecordRevocation(legacyDevice.Id);
            using (var revokedReq = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{serverA.Port}/api/v1/mesh/gossip")
            {
                Content = JsonContent.Create(new MeshGossipRequest("", [], []), ApiJsonContext.Default.MeshGossipRequest),
            })
            {
                revokedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", legacyToken);
                using var revokedResp = await clientA.SendAsync(revokedReq);
                Assert.Equal(HttpStatusCode.Forbidden, revokedResp.StatusCode);
            }
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task MeshAutoSwitch_switches_to_lan_peer_reuses_cached_token_and_respects_manual_pin()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-autoswitch-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        try
        {
            serverA = await StartTestServerAsync(root.FullName, "HomePC");
            serverB = await StartTestServerAsync(root.FullName, "OfficePC");
            await serverB.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);

            var viewerConfig = await Pairing.PairAsync(
                PairingLink.Parse(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri)!,
                "Laptop-Viewer");
            var originalTokenA = viewerConfig.Token;

            // Verify LAN vs External candidate partitioning.
            var officePeer = Assert.Single(MeshAutoSwitch.OtherMeshPeers(viewerConfig));
            Assert.Equal(serverB.Mesh.DeviceId, officePeer.DeviceId);
            officePeer.PublicHost = "home.example.com:52187";
            Assert.Contains($"127.0.0.1:{serverB.Port}", MeshAutoSwitch.PeerCandidatesForTier(officePeer, MeshFallbackTier.Lan));
            Assert.DoesNotContain("home.example.com:52187", MeshAutoSwitch.PeerCandidatesForTier(officePeer, MeshFallbackTier.Lan));
            Assert.Equal(["home.example.com:52187"], MeshAutoSwitch.PeerCandidatesForTier(officePeer, MeshFallbackTier.External));
            officePeer.PublicHost = "";

            // 1) Auto-switch to OfficePC on LAN when no cached token exists for OfficePC yet (uses meshKey).
            var switchedToOffice = await MeshAutoSwitch.TryFindReachablePeerAsync(
                viewerConfig,
                MeshFallbackTier.Lan,
                "Laptop-Viewer",
                discoverLanServers: _ => Task.FromResult<IReadOnlyList<LanDiscoveredServer>>([]));
            Assert.NotNull(switchedToOffice);
            Assert.Equal(serverB.Mesh.DeviceId, switchedToOffice!.ServerDeviceId);
            Assert.Equal($"127.0.0.1:{serverB.Port}", switchedToOffice.LastHost);

            // 2) Auto-switch back to HomePC on LAN reuses HomePC's cached token (no token rotation).
            var switchedBackHome = await MeshAutoSwitch.TryFindReachablePeerAsync(
                switchedToOffice,
                MeshFallbackTier.Lan,
                "Laptop-Viewer",
                discoverLanServers: _ => Task.FromResult<IReadOnlyList<LanDiscoveredServer>>([]));
            Assert.NotNull(switchedBackHome);
            Assert.Equal(serverA.Mesh.DeviceId, switchedBackHome!.ServerDeviceId);
            Assert.Equal(originalTokenA, switchedBackHome.Token);

            // 3) Manual pin blocks auto-switching while HomePC is unreachable; unpinned connection auto-switches to OfficePC.
            await serverA.DisposeAsync();
            serverA = null;
            var deadHomeConfig = new RemoteConfig
            {
                ServerName = "HomePC",
                Hosts = ["127.0.0.1:1"],
                LanHosts = ["127.0.0.1:1"],
                Fingerprint = viewerConfig.Fingerprint,
                DeviceId = viewerConfig.DeviceId,
                ServerDeviceId = viewerConfig.ServerDeviceId,
                MeshId = viewerConfig.MeshId,
                MeshKey = viewerConfig.MeshKey,
                MeshServers = [.. switchedToOffice.MeshServers],
                Token = originalTokenA,
            };

            var pinnedAutoSwitched = false;
            using (var pinnedConn = new ServerConnection(deadHomeConfig, () => { }, manualPinnedForCurrentNetwork: true))
            {
                pinnedConn.AutoSwitchRequested += _ => pinnedAutoSwitched = true;
                await Assert.ThrowsAsync<PhotoSourceException>(() => pinnedConn.SelectHostAsync(force: true, CancellationToken.None));
                Assert.False(pinnedAutoSwitched);
            }

            var autoSwitchedTcs = new TaskCompletionSource<RemoteConfig>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var autoConn = new ServerConnection(deadHomeConfig, () => { }, manualPinnedForCurrentNetwork: false))
            {
                autoConn.AutoSwitchRequested += next => autoSwitchedTcs.TrySetResult(next);
                var winner = await autoSwitchedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(serverB.Mesh.DeviceId, winner.ServerDeviceId);
            }
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task Mesh_sse_events_pushes_new_desktop_servers_and_device_revocation()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-sse-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        try
        {
            serverA = await StartTestServerAsync(root.FullName, "PC-A");
            serverB = await StartTestServerAsync(root.FullName, "PC-B");
            var phone = await PairPhoneAsync(serverA, "phone-sse-id", "Pixel-SSE");

            using var clientA = CreatePinnedTestClient(serverA.CertificateFingerprint);
            clientA.Timeout = Timeout.InfiniteTimeSpan;
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{serverA.Port}/api/v1/mesh/events");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phone.Token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var resp = await clientA.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(cts.Token));

            // 1) Initial SSE mesh snapshot contains PC-A.
            var (evt1, data1) = await ReadSseEventAsync(reader, cts.Token);
            Assert.Equal("mesh", evt1);
            using (var doc1 = JsonDocument.Parse(data1))
            {
                var dir = doc1.RootElement.GetProperty("directory").EnumerateArray().ToList();
                Assert.Single(dir);
                Assert.Equal(serverA.Mesh.DeviceId, dir[0].GetProperty("deviceId").GetString());
            }

            // 2) PC-B connects to PC-A -> SSE pushes updated mesh containing BOTH PC-A and PC-B.
            await serverB.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);
            var foundServerB = false;
            for (var i = 0; i < 5 && !foundServerB; i++)
            {
                var (evt, data) = await ReadSseEventAsync(reader, cts.Token);
                if (evt == "mesh")
                {
                    using var doc = JsonDocument.Parse(data);
                    foundServerB = doc.RootElement.GetProperty("directory").EnumerateArray()
                        .Any(e => e.GetProperty("deviceId").GetString() == serverB.Mesh.DeviceId
                                  && e.GetProperty("fingerprint").GetString() == serverB.CertificateFingerprint);
                }
            }
            Assert.True(foundServerB, "Expected SSE mesh event containing newly paired PC-B.");

            // 3) Revoking the phone pushes a "revoked" event and terminates the stream.
            Assert.True(serverA.RevokeDevice("phone-sse-id"));
            var sawRevoked = false;
            for (var i = 0; i < 5 && !sawRevoked; i++)
            {
                var (evt, _) = await ReadSseEventAsync(reader, cts.Token);
                if (evt == "revoked")
                    sawRevoked = true;
            }
            Assert.True(sawRevoked, "Expected SSE revoked event when phone is revoked.");
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task Desktop_root_sync_strictly_excludes_nested_phone_directories_without_false_prefix_matches_and_avoids_duplicate_index()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-root-exclude-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        try
        {
            var appA = Path.Combine(root.FullName, "PC-A");
            var appB = Path.Combine(root.FullName, "PC-B");
            var rootA = Path.Combine(appA, "Photos");
            var rootB = Path.Combine(appB, "Photos");
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);

            // Boundary safety unit assertions on ServerSettings.IsRelativePathExcluded.
            var testExcluded = new[] { "手机照片", "Mobile/Pixel" };
            Assert.True(ServerSettings.IsRelativePathExcluded("手机照片/IMG_001.jpg", testExcluded));
            Assert.True(ServerSettings.IsRelativePathExcluded(@"手机照片\sub\IMG_002.jpg", testExcluded));
            Assert.True(ServerSettings.IsRelativePathExcluded("mobile/pixel/IMG_003.jpg", testExcluded));
            Assert.False(ServerSettings.IsRelativePathExcluded("手机照片备份/IMG_004.jpg", testExcluded));
            Assert.False(ServerSettings.IsRelativePathExcluded("Mobile/Pixel2/IMG_005.jpg", testExcluded));
            Assert.False(ServerSettings.IsRelativePathExcluded("2026/0101.Trip/IMG_006.jpg", testExcluded));

            var customPhoneADir = Path.Combine(rootA, "PhoneCustom", "Pixel");
            WriteTestJpeg(Path.Combine(rootA, "2026", "0101.Trip", "ROOT_001.jpg"), new DateTime(2026, 1, 1, 10, 0, 0), 40, 80, 200);
            // Sibling prefix directory MUST NOT be excluded!
            WriteTestJpeg(Path.Combine(rootA, "手机照片备份", "KEEP_PREFIX.jpg"), new DateTime(2026, 1, 2, 10, 0, 0), 80, 160, 120);
            // Default nested phone folders + custom nested phone folder MUST be excluded from root sync & PhotoLibrary!
            WriteTestJpeg(Path.Combine(rootA, ServerSettings.DefaultPhonePhotosFolderName, "PHONE_DEFAULT.jpg"), new DateTime(2026, 1, 3, 10, 0, 0), 220, 60, 60);
            WriteTestJpeg(Path.Combine(rootA, ServerSettings.DefaultPhoneScreenshotsFolderName, "SHOT_DEFAULT.jpg"), new DateTime(2026, 1, 4, 10, 0, 0), 60, 220, 60);
            WriteTestJpeg(Path.Combine(customPhoneADir, "PHONE_CUSTOM.jpg"), new DateTime(2026, 1, 5, 10, 0, 0), 200, 200, 60);

            var portA = GetFreeTcpPort();
            var settingsA = new ServerSettings
            {
                PhotoRoot = rootA,
                PhoneSyncEnabled = true,
                ServerName = "PC-A",
                Port = portA,
                LanHost = $"127.0.0.1:{portA}",
                ServerEnabled = true,
                DeviceSyncFolders =
                [
                    new DeviceSyncConfig { DeviceId = "phone-pixel", PhotosDirectory = customPhoneADir },
                    new DeviceSyncConfig
                    {
                        DeviceId = "phone-default",
                        PhotosDirectory = Path.Combine(rootA, ServerSettings.DefaultPhonePhotosFolderName),
                        ScreenshotsDirectory = Path.Combine(rootA, ServerSettings.DefaultPhoneScreenshotsFolderName),
                    },
                ],
            };
            var portB = GetFreeTcpPort();
            var settingsB = new ServerSettings
            {
                PhotoRoot = rootB,
                PhoneSyncEnabled = true,
                ServerName = "PC-B",
                Port = portB,
                LanHost = $"127.0.0.1:{portB}",
                ServerEnabled = true,
            };

            serverA = new PhotoServer(new AppPaths(appA), settingsA, portA);
            serverA.Devices.AddOrAuthorize("phone-pixel", "Pixel 10", role: "phone");
            await serverA.StartAsync();
            await serverA.RescanAsync();
            await serverA.SyncedPhones.RefreshAsync();

            serverB = new PhotoServer(new AppPaths(appB), settingsB, portB);
            await serverB.StartAsync();
            await serverB.RescanAsync();

            // 1) Local index on PC-A: PhotoLibrary excludes nested phone folders -> exactly 2 main items, zero duplicates!
            var mainDaysA = serverA.Library!.GetDays(favoritesOnly: false);
            Assert.Equal(2, mainDaysA.Sum(d => d.Count));
            var syncedPixelItems = serverA.SyncedPhones.GetAllMedia("phone-pixel", SyncCategory.Photos);
            Assert.NotNull(syncedPixelItems);
            Assert.Single(syncedPixelItems!);

            // 2) RootSync manifest on PC-A strictly excludes all nested phone folders while preserving sibling prefix folder.
            var manifestA = serverA.RootSync.GetManifest(forceRefresh: true);
            Assert.Contains(manifestA.Files, f => f.FileName.Equals("2026/0101.Trip/ROOT_001.jpg", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(manifestA.Files, f => f.FileName.Equals("手机照片备份/KEEP_PREFIX.jpg", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(manifestA.Files, f => f.FileName.Contains("PHONE_DEFAULT.jpg", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(manifestA.Files, f => f.FileName.Contains("SHOT_DEFAULT.jpg", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(manifestA.Files, f => f.FileName.Contains("PHONE_CUSTOM.jpg", StringComparison.OrdinalIgnoreCase));

            // 3) Pair PC-B with PC-A -> automatic bidirectional PhotoRoot sync transfers non-phone files ONLY.
            await serverB.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);

            Assert.True(File.Exists(Path.Combine(rootB, "2026", "0101.Trip", "ROOT_001.jpg")));
            Assert.True(File.Exists(Path.Combine(rootB, "手机照片备份", "KEEP_PREFIX.jpg")));
            Assert.False(File.Exists(Path.Combine(rootB, ServerSettings.DefaultPhonePhotosFolderName, "PHONE_DEFAULT.jpg")));
            Assert.False(File.Exists(Path.Combine(rootB, ServerSettings.DefaultPhoneScreenshotsFolderName, "SHOT_DEFAULT.jpg")));
            Assert.False(File.Exists(Path.Combine(rootB, "PhoneCustom", "Pixel", "PHONE_CUSTOM.jpg")));

            // 4) Delete propagation on PhotoRoot propagates root deletion without touching nested phone folders.
            var rootBFile = Path.Combine(rootB, "2026", "0101.Trip", "ROOT_001.jpg");
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Delete(rootBFile);
                    break;
                }
                catch (IOException) when (attempt < 20)
                {
                    await Task.Delay(50);
                }
            }
            await serverB.MeshSync.SyncPeerAsync(serverA.Mesh.DeviceId, waitIfBusy: true);
            Assert.False(File.Exists(Path.Combine(rootA, "2026", "0101.Trip", "ROOT_001.jpg")));
            // Nested phone photos remain intact on PC-A!
            Assert.True(File.Exists(Path.Combine(rootA, ServerSettings.DefaultPhonePhotosFolderName, "PHONE_DEFAULT.jpg")));
            Assert.True(File.Exists(Path.Combine(customPhoneADir, "PHONE_CUSTOM.jpg")));
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task Database_auto_sync_from_full_pc_to_rootless_phone_only_pc_enables_people_view_without_corrupting_full_pc()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-dbsync-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        try
        {
            var appA = Path.Combine(root.FullName, "PC-A");
            var appB = Path.Combine(root.FullName, "PC-B");
            var rootA = Path.Combine(appA, "PhotoRootA");
            var phoneDirA = Path.Combine(rootA, ServerSettings.DefaultPhonePhotosFolderName);
            // PC-B has NO PhotoRoot and stores the same phone's synced photos in a completely different local path!
            var phoneDirB = Path.Combine(appB, "StandalonePhoneOnly", "MyPixelCamera");

            WriteTestJpeg(Path.Combine(rootA, "2026", "0101.Family", "LIB_MOM.jpg"), new DateTime(2026, 1, 1, 9, 0, 0), 200, 100, 100);
            WriteTestJpeg(Path.Combine(rootA, "2026", "0101.Family", "LIB_DAD.jpg"), new DateTime(2026, 1, 1, 10, 0, 0), 100, 100, 200);
            WriteTestJpeg(Path.Combine(phoneDirA, "IMG_PHONE_MOM.jpg"), new DateTime(2026, 12, 10, 9, 0, 0), 220, 120, 120);
            WriteTestJpeg(Path.Combine(phoneDirA, "IMG_PHONE_DAD.jpg"), new DateTime(2026, 12, 10, 10, 0, 0), 120, 120, 220);

            Directory.CreateDirectory(phoneDirB);
            File.Copy(Path.Combine(phoneDirA, "IMG_PHONE_MOM.jpg"), Path.Combine(phoneDirB, "IMG_PHONE_MOM.jpg"));
            File.Copy(Path.Combine(phoneDirA, "IMG_PHONE_DAD.jpg"), Path.Combine(phoneDirB, "IMG_PHONE_DAD.jpg"));
            File.SetLastWriteTimeUtc(Path.Combine(phoneDirB, "IMG_PHONE_MOM.jpg"), File.GetLastWriteTimeUtc(Path.Combine(phoneDirA, "IMG_PHONE_MOM.jpg")));
            File.SetLastWriteTimeUtc(Path.Combine(phoneDirB, "IMG_PHONE_DAD.jpg"), File.GetLastWriteTimeUtc(Path.Combine(phoneDirA, "IMG_PHONE_DAD.jpg")));

            var portA = GetFreeTcpPort();
            var settingsA = new ServerSettings
            {
                PhotoRoot = rootA,
                PhoneSyncEnabled = true,
                DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "phone-shared-1", PhotosDirectory = phoneDirA }],
                ServerName = "PC-A-Full",
                Port = portA,
                LanHost = $"127.0.0.1:{portA}",
                ServerEnabled = true,
            };

            var portB = GetFreeTcpPort();
            var settingsB = new ServerSettings
            {
                PhotoRoot = "", // Rootless! Phone sync only!
                PhoneSyncEnabled = true,
                DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "phone-shared-1", PhotosDirectory = phoneDirB }],
                ServerName = "PC-B-PhoneOnly",
                Port = portB,
                LanHost = $"127.0.0.1:{portB}",
                ServerEnabled = true,
            };

            serverA = new PhotoServer(new AppPaths(appA), settingsA, portA);
            var (phoneOnA, _) = serverA.Devices.AddOrAuthorize("phone-shared-1", "Pixel Family", role: "phone");
            await serverA.StartAsync();
            await serverA.RescanAsync();
            await serverA.SyncedPhones.RefreshAsync();

            // Seed PC-A database: Favorites, CLIP vectors, Faces & People (for both PhotoRoot and Phone photos).
            serverA.Favorites.Set(@"2026\0101.Family\LIB_MOM.jpg", true);
            serverA.Library!.ReloadFavorites();

            var libMomId = serverA.Library.Database.Open().ExecuteScalar<long>(
                "SELECT id FROM media WHERE rel_path = '2026\\0101.Family\\LIB_MOM.jpg' COLLATE NOCASE");
            var libDadId = serverA.Library.Database.Open().ExecuteScalar<long>(
                "SELECT id FROM media WHERE rel_path = '2026\\0101.Family\\LIB_DAD.jpg' COLLATE NOCASE");
            var libMomRec = serverA.Library.GetMediaRecord(libMomId)!;
            var libDadRec = serverA.Library.GetMediaRecord(libDadId)!;

            var phoneItemsA = serverA.SyncedPhones.GetAllMedia(phoneOnA.Id, SyncCategory.Photos)!;
            var phoneMomA = phoneItemsA.Single(i => serverA.SyncedPhones.GetMediaDetail(i.Id)!.FileName == "IMG_PHONE_MOM.jpg");
            var phoneDadA = phoneItemsA.Single(i => serverA.SyncedPhones.GetMediaDetail(i.Id)!.FileName == "IMG_PHONE_DAD.jpg");
            var phoneMomRecA = serverA.SyncedPhones.GetMediaRecord(phoneMomA.Id)!;
            var phoneDadRecA = serverA.SyncedPhones.GetMediaRecord(phoneDadA.Id)!;

            var momEmb = MakeNormalizedHalfBytes(FaceModel.Dimensions, 1);
            var dadEmb = MakeNormalizedHalfBytes(FaceModel.Dimensions, 2);

            using (var conn = serverA.Library.Database.Open())
            {
                var fLibMom = conn.ExecuteScalar<long>(
                    "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@M, 0.2, 0.2, 0.3, 0.3, 0.96, 90, @E, 1) RETURNING id",
                    new { M = libMomId, E = momEmb });
                var fPhoneMom = conn.ExecuteScalar<long>(
                    "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@M, 0.25, 0.25, 0.3, 0.3, 0.95, 85, @E, @C) RETURNING id",
                    new { M = phoneMomA.Id, E = momEmb, C = fLibMom });
                conn.Execute("UPDATE faces SET cluster = @C WHERE id = @C", new { C = fLibMom });

                var fLibDad = conn.ExecuteScalar<long>(
                    "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@M, 0.15, 0.15, 0.3, 0.3, 0.96, 92, @E, 1) RETURNING id",
                    new { M = libDadId, E = dadEmb });
                var fPhoneDad = conn.ExecuteScalar<long>(
                    "INSERT INTO faces(media_id, x, y, w, h, score, size, embedding, cluster) VALUES (@M, 0.3, 0.3, 0.3, 0.3, 0.94, 88, @E, @C) RETURNING id",
                    new { M = phoneDadA.Id, E = dadEmb, C = fLibDad });
                conn.Execute("UPDATE faces SET cluster = @C WHERE id = @C", new { C = fLibDad });

                conn.Execute("INSERT OR REPLACE INTO face_scans(media_id, thumb_stamp, image_rev, face_count) VALUES (@M, @S, 0, 1)",
                    new[]
                    {
                        new { M = libMomId, S = libMomRec.Mtime },
                        new { M = libDadId, S = libDadRec.Mtime },
                        new { M = phoneMomA.Id, S = phoneMomRecA.Mtime },
                        new { M = phoneDadA.Id, S = phoneDadRecA.Mtime },
                    });
                conn.Execute("INSERT OR REPLACE INTO content_vectors(media_id, thumb_stamp, image_rev, vector) VALUES (@M, @S, 0, @V)",
                    new { M = phoneMomA.Id, S = phoneMomRecA.Mtime, V = MakeNormalizedHalfBytes(ClipModel.Dimensions, 5) });
            }

            // Name Mom (both root + phone FaceRef) and Dad (ONLY root FaceRef in People.json; phone photo belongs via cluster/embedding!).
            var canonicalPhoneMomPath = SyncedPhoneLibrary.CanonicalFacePathOf(phoneOnA.Id, SyncCategory.Photos, "IMG_PHONE_MOM.jpg");
            serverA.PeopleStore.Update(list =>
            {
                list.Add(new PersonRecord
                {
                    Id = "person-mom",
                    Name = "妈妈",
                    Faces =
                    [
                        new FaceRef(@"2026\0101.Family\LIB_MOM.jpg", 0.2f, 0.2f, 0.3f, 0.3f),
                        new FaceRef(canonicalPhoneMomPath, 0.25f, 0.25f, 0.3f, 0.3f),
                    ],
                });
                list.Add(new PersonRecord
                {
                    Id = "person-dad",
                    Name = "爸爸",
                    Faces =
                    [
                        new FaceRef(@"2026\0101.Family\LIB_DAD.jpg", 0.15f, 0.15f, 0.3f, 0.3f),
                    ],
                });
                return true;
            });
            serverA.People!.Load();
            Assert.Equal(2, serverA.Api.GetPersonMedia("person-mom")!.Count);
            Assert.Equal(2, serverA.Api.GetPersonMedia("person-dad")!.Count);

            // Start PC-B (no PhotoRoot, no ONNX models, phone photos only in different path).
            serverB = new PhotoServer(new AppPaths(appB), settingsB, portB);
            await serverB.StartAsync();
            await serverB.RescanAsync();
            Assert.False(serverB.IsPhotoRootConfigured);

            // Pair PC-B with PC-A -> automatically propagates trusted phone + syncs database (no per-device toggle)!
            await serverB.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);
            await serverB.SyncedPhones.RefreshAsync();
            // Materialize synced faces now that phone photos on PC-B are indexed (and sync once more bidirectionally).
            await serverB.MeshSync.SyncPeerAsync(serverA.Mesh.DeviceId, waitIfBusy: true);

            // 1) PC-B has People available even with no PhotoRoot and no ONNX face model!
            var peopleOnB = serverB.Api.GetPeople();
            Assert.True(peopleOnB.Available);
            var momOnB = Assert.Single(peopleOnB.People, p => p.Name == "妈妈");
            var dadOnB = Assert.Single(peopleOnB.People, p => p.Name == "爸爸");
            Assert.Equal(1, momOnB.Count);
            Assert.Equal(1, dadOnB.Count);

            var momMediaB = serverB.Api.GetPersonMedia(momOnB.Id)!;
            var dadMediaB = serverB.Api.GetPersonMedia(dadOnB.Id)!;
            Assert.Single(momMediaB);
            Assert.True(momMediaB[0].Id < 0);
            Assert.Equal("IMG_PHONE_MOM.jpg", serverB.Api.GetMediaDetail(momMediaB[0].Id)!.FileName);

            Assert.Single(dadMediaB);
            Assert.True(dadMediaB[0].Id < 0);
            Assert.Equal("IMG_PHONE_DAD.jpg", serverB.Api.GetMediaDetail(dadMediaB[0].Id)!.FileName);

            // Face avatar thumbnail renders cleanly on PC-B from the local synced phone photo!
            var faceThumbB = await serverB.Api.RenderFaceThumbAsync(momOnB.CoverFaceId, CancellationToken.None);
            Assert.NotNull(faceThumbB);
            Assert.NotEmpty(faceThumbB!.Value.Bytes);

            // Synced CLIP vector also materialized on PC-B.
            Assert.True(serverB.Content!.HasVector(momMediaB[0].Id));

            // 2) Reverse sync from rootless PC-B back to full PC-A MUST NOT destroy or wipe PC-A's PhotoRoot database records!
            await serverB.MeshSync.SyncPeerAsync(serverA.Mesh.DeviceId, waitIfBusy: true);
            await serverA.MeshSync.SyncPeerAsync(serverB.Mesh.DeviceId, waitIfBusy: true);

            Assert.Contains(@"2026\0101.Family\LIB_MOM.jpg", serverA.Favorites.Paths());
            Assert.Contains(serverA.PeopleStore.Snapshot().Single(p => p.Id == "person-mom").Faces,
                f => f.Path.Equals(@"2026\0101.Family\LIB_MOM.jpg", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(serverA.PeopleStore.Snapshot().Single(p => p.Id == "person-dad").Faces,
                f => f.Path.Equals(@"2026\0101.Family\LIB_DAD.jpg", StringComparison.OrdinalIgnoreCase));
            serverA.People.Load();
            Assert.Equal(2, serverA.Api.GetPersonMedia("person-mom")!.Count);
            Assert.Equal(2, serverA.Api.GetPersonMedia("person-dad")!.Count);

            // 3) Rootless PC-B did not pull irrelevant PhotoRoot content vectors/media meta, and persisted sync cursors.
            Assert.True(File.Exists(Path.Combine(appB, "Data", "MeshSyncCursors.json")));
            using (var connB = serverB.Library!.Database.Open())
            {
                Assert.Equal(0, connB.ExecuteScalar<long>("SELECT COUNT(*) FROM mesh_media_meta"));
                Assert.Equal(0, connB.ExecuteScalar<long>("SELECT COUNT(*) FROM mesh_content_records WHERE media_key NOT LIKE 'phone%'"));
                Assert.Equal(1, connB.ExecuteScalar<long>("SELECT COUNT(*) FROM mesh_content_records WHERE media_key LIKE 'phone%'"));
            }
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task Gossip_ignores_timestamp_only_bumps_and_keeps_self_timestamp_stable()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-gossip-stable-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        try
        {
            serverA = await StartTestServerAsync(root.FullName, "Stable-A");
            serverB = await StartTestServerAsync(root.FullName, "Stable-B");

            var self1 = serverA.MeshSync.BuildSelfEntry();
            await Task.Delay(15);
            var self2 = serverA.MeshSync.BuildSelfEntry();
            Assert.Equal(self1.UpdatedAtMs, self2.UpdatedAtMs);

            await serverB.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);

            // Merging an identical peer entry with a bumped UpdatedAtMs must NOT mark storeChanged or trigger a gossip storm.
            var bumpedSelfA = self1 with { UpdatedAtMs = self1.UpdatedAtMs + 60_000 };
            var (_, _, _, changedAfterTimestampBump) = serverB.Mesh.MergeGossip([bumpedSelfA], null, "Stable-A");
            Assert.False(changedAfterTimestampBump);

            // Substantive rename DOES mark storeChanged.
            var renamedSelfA = bumpedSelfA with { Name = "Stable-A-Renamed" };
            var (_, _, _, changedAfterRename) = serverB.Mesh.MergeGossip([renamedSelfA], null, "Stable-A");
            Assert.True(changedAfterRename);
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task Incremental_paginated_db_sync_backfills_root_when_peer_enables_photo_root()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-scope-upgrade-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        try
        {
            var appA = Path.Combine(root.FullName, "PC-A");
            var appB = Path.Combine(root.FullName, "PC-B");
            var rootA = Path.Combine(appA, "PhotoRootA");
            var rootB = Path.Combine(appB, "PhotoRootB");

            WriteTestJpeg(Path.Combine(rootA, "2026", "0202.Trip", "ROOT_ONLY.jpg"), new DateTime(2026, 2, 2, 10, 0, 0), 80, 140, 200);

            var portA = GetFreeTcpPort();
            serverA = new PhotoServer(new AppPaths(appA), new ServerSettings
            {
                PhotoRoot = rootA,
                ServerName = "PC-A-Source",
                Port = portA,
                LanHost = $"127.0.0.1:{portA}",
                ServerEnabled = true,
            }, portA);
            await serverA.StartAsync();
            await serverA.RescanAsync();

            var libId = serverA.Library!.Database.Open().ExecuteScalar<long>(
                "SELECT id FROM media WHERE rel_path = '2026\\0202.Trip\\ROOT_ONLY.jpg' COLLATE NOCASE");
            var libRec = serverA.Library.GetMediaRecord(libId)!;
            using (var connA = serverA.Library.Database.Open())
            {
                connA.Execute("INSERT OR REPLACE INTO content_vectors(media_id, thumb_stamp, image_rev, vector) VALUES (@M, @S, 0, @V)",
                    new { M = libId, S = libRec.Mtime, V = MakeNormalizedHalfBytes(ClipModel.Dimensions, 3) });
            }

            var portB = GetFreeTcpPort();
            serverB = new PhotoServer(new AppPaths(appB), new ServerSettings
            {
                PhotoRoot = "",
                ServerName = "PC-B-Upgradable",
                Port = portB,
                LanHost = $"127.0.0.1:{portB}",
                ServerEnabled = true,
            }, portB);
            await serverB.StartAsync();
            await serverB.RescanAsync();

            // Initially rootless -> PC-B skips PhotoRoot vectors/meta.
            await serverB.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);
            using (var connB = serverB.Library!.Database.Open())
            {
                Assert.Equal(0, connB.ExecuteScalar<long>("SELECT COUNT(*) FROM mesh_content_records"));
                Assert.Equal(0, connB.ExecuteScalar<long>("SELECT COUNT(*) FROM mesh_media_meta"));
            }

            // Now enable PhotoRoot on PC-B -> next sync widens scope from "phone" to "all" and backfills PhotoRoot records!
            var upgradedSettings = serverB.Settings.Clone();
            upgradedSettings.PhotoRoot = rootB;
            await serverB.ApplySettingsAsync(upgradedSettings);
            await serverB.MeshSync.SyncPeerAsync(serverA.Mesh.DeviceId, waitIfBusy: true);

            using (var connB = serverB.Library!.Database.Open())
            {
                Assert.Equal(1, connB.ExecuteScalar<long>("SELECT COUNT(*) FROM mesh_content_records WHERE media_key = '2026\\0202.Trip\\ROOT_ONLY.jpg' COLLATE NOCASE"));
                Assert.Equal(1, connB.ExecuteScalar<long>("SELECT COUNT(*) FROM mesh_media_meta WHERE media_key = '2026\\0202.Trip\\ROOT_ONLY.jpg' COLLATE NOCASE"));
            }
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task Desktop_shared_phone_folder_sync_bidirectionally_syncs_matching_phone_category_across_different_local_paths_and_isolates_others()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-phone-sync-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        try
        {
            var appA = Path.Combine(root.FullName, "PC-A");
            var appB = Path.Combine(root.FullName, "PC-B");
            var rootA = Path.Combine(appA, "PhotoRootA");
            // PC-A places phone-1 Photos inside PhotoRootA (excluded from PhotoRoot sync), while PC-B is rootless and uses a completely different local path!
            var phone1PhotosA = Path.Combine(rootA, "Phone1Cam");
            var phone1ShotsA = Path.Combine(appA, "Phone1Shots");
            var phone2PhotosA = Path.Combine(appA, "Phone2Cam");
            var phone1PhotosB = Path.Combine(appB, "OfficeBackup", "MyPixelPhotos");
            var phone3PhotosB = Path.Combine(appB, "Phone3Cam");

            var sharedTime = new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc).ToLocalTime();
            WriteTestJpeg(Path.Combine(phone1PhotosA, "IMG_SHARED_SAME.jpg"), sharedTime, 120, 120, 120);
            Directory.CreateDirectory(phone1PhotosB);
            File.Copy(Path.Combine(phone1PhotosA, "IMG_SHARED_SAME.jpg"), Path.Combine(phone1PhotosB, "IMG_SHARED_SAME.jpg"));
            File.SetLastWriteTimeUtc(Path.Combine(phone1PhotosB, "IMG_SHARED_SAME.jpg"), File.GetLastWriteTimeUtc(Path.Combine(phone1PhotosA, "IMG_SHARED_SAME.jpg")));

            WriteTestJpeg(Path.Combine(phone1PhotosA, "IMG_FROM_A.jpg"), new DateTime(2026, 3, 11, 10, 0, 0), 220, 50, 50);
            WriteTestJpeg(Path.Combine(phone1PhotosB, "IMG_FROM_B.jpg"), new DateTime(2026, 3, 12, 10, 0, 0), 50, 50, 220);
            WriteTestJpeg(Path.Combine(phone1ShotsA, "SHOT_ONLY_A.jpg"), new DateTime(2026, 3, 13, 10, 0, 0), 50, 220, 50);
            WriteTestJpeg(Path.Combine(phone2PhotosA, "PHONE2_ONLY_A.jpg"), new DateTime(2026, 3, 14, 10, 0, 0), 220, 220, 50);
            WriteTestJpeg(Path.Combine(phone3PhotosB, "PHONE3_ONLY_B.jpg"), new DateTime(2026, 3, 15, 10, 0, 0), 220, 50, 220);

            var portA = GetFreeTcpPort();
            var settingsA = new ServerSettings
            {
                PhotoRoot = rootA,
                PhoneSyncEnabled = true,
                ServerName = "PC-A",
                Port = portA,
                LanHost = $"127.0.0.1:{portA}",
                ServerEnabled = true,
                DeviceSyncFolders =
                [
                    new DeviceSyncConfig { DeviceId = "phone-1", PhotosDirectory = phone1PhotosA, ScreenshotsDirectory = phone1ShotsA },
                    new DeviceSyncConfig { DeviceId = "phone-2", PhotosDirectory = phone2PhotosA },
                ],
            };

            var portB = GetFreeTcpPort();
            var settingsB = new ServerSettings
            {
                PhotoRoot = "",
                PhoneSyncEnabled = true,
                ServerName = "PC-B",
                Port = portB,
                LanHost = $"127.0.0.1:{portB}",
                ServerEnabled = true,
                DeviceSyncFolders =
                [
                    new DeviceSyncConfig { DeviceId = "phone-1", PhotosDirectory = phone1PhotosB },
                    new DeviceSyncConfig { DeviceId = "phone-3", PhotosDirectory = phone3PhotosB },
                ],
            };

            serverA = new PhotoServer(new AppPaths(appA), settingsA, portA);
            serverA.Devices.AddOrAuthorize("phone-1", "Pixel One", role: "phone");
            serverA.Devices.AddOrAuthorize("phone-2", "Pixel Two", role: "phone");
            await serverA.StartAsync();
            await serverA.RescanAsync();
            await serverA.SyncedPhones.RefreshAsync();

            serverB = new PhotoServer(new AppPaths(appB), settingsB, portB);
            serverB.Devices.AddOrAuthorize("phone-3", "Pixel Three", role: "phone");
            await serverB.StartAsync();
            await serverB.SyncedPhones.RefreshAsync();

            // Pair PC-B with PC-A: gossip propagates phone-1 trust to PC-B, then shared (phone-1, Photos) syncs bidirectionally!
            await serverB.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);

            // Both desktops now hold all 3 shared (phone-1, Photos) files across their distinct local folders.
            Assert.True(File.Exists(Path.Combine(phone1PhotosA, "IMG_SHARED_SAME.jpg")));
            Assert.True(File.Exists(Path.Combine(phone1PhotosA, "IMG_FROM_A.jpg")));
            Assert.True(File.Exists(Path.Combine(phone1PhotosA, "IMG_FROM_B.jpg")));

            Assert.True(File.Exists(Path.Combine(phone1PhotosB, "IMG_SHARED_SAME.jpg")));
            Assert.True(File.Exists(Path.Combine(phone1PhotosB, "IMG_FROM_A.jpg")));
            Assert.True(File.Exists(Path.Combine(phone1PhotosB, "IMG_FROM_B.jpg")));

            // Idempotent deduplication: identical existing file produced zero conflict copies!
            Assert.Empty(Directory.GetFiles(phone1PhotosA, "*_conflict_*"));
            Assert.Empty(Directory.GetFiles(phone1PhotosB, "*_conflict_*"));

            // Strict isolation: unshared category (Screenshots) and different phones (phone-2, phone-3) never leak.
            Assert.False(File.Exists(Path.Combine(phone1PhotosB, "SHOT_ONLY_A.jpg")));
            Assert.False(File.Exists(Path.Combine(phone1PhotosB, "PHONE2_ONLY_A.jpg")));
            Assert.False(File.Exists(Path.Combine(phone3PhotosB, "PHONE2_ONLY_A.jpg")));
            Assert.False(File.Exists(Path.Combine(phone1PhotosA, "PHONE3_ONLY_B.jpg")));
            Assert.False(File.Exists(Path.Combine(phone2PhotosA, "PHONE3_ONLY_B.jpg")));

            // SyncedPhoneLibrary on PC-B immediately reconciled the synced files.
            var itemsB = serverB.SyncedPhones.GetAllMedia("phone-1", SyncCategory.Photos);
            Assert.NotNull(itemsB);
            Assert.Equal(3, itemsB!.Count);

            // Second sync from both sides is a pure no-op (anti-loop idempotency).
            await serverA.MeshSync.SyncPeerAsync(serverB.Mesh.DeviceId, waitIfBusy: true);
            await serverB.MeshSync.SyncPeerAsync(serverA.Mesh.DeviceId, waitIfBusy: true);
            Assert.Equal("已是最新", serverB.Mesh.GetPeer(serverA.Mesh.DeviceId)?.LastSyncSummary);

            // Echo suppression check: own writes and sole-peer writes do not re-trigger background sync; phone/external writes do.
            Assert.False(serverB.MeshSync.ShouldScheduleSyncForDirectoryChange(
                new SyncDirectoryChange(phone1PhotosB, 1, 2, serverB.Mesh.DeviceId, false, [], [])));
            Assert.False(serverB.MeshSync.ShouldScheduleSyncForDirectoryChange(
                new SyncDirectoryChange(phone1PhotosB, 1, 2, serverA.Mesh.DeviceId, false, [], [])));
            Assert.True(serverB.MeshSync.ShouldScheduleSyncForDirectoryChange(
                new SyncDirectoryChange(phone1PhotosB, 1, 2, "phone-1", false, [], [])));
            Assert.True(serverB.MeshSync.ShouldScheduleSyncForDirectoryChange(
                new SyncDirectoryChange(phone1PhotosB, 1, 2, null, false, [], [])));
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task Desktop_shared_phone_folder_sync_propagates_deletions_preserves_conflicts_and_resets_baseline_on_local_remap()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-phone-edge-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        try
        {
            var appA = Path.Combine(root.FullName, "PC-A");
            var appB = Path.Combine(root.FullName, "PC-B");
            var phoneDirA = Path.Combine(appA, "PhoneA");
            var phoneDirB = Path.Combine(appB, "PhoneB");
            var phoneDirBRemapped = Path.Combine(appB, "PhoneB_Remapped");
            Directory.CreateDirectory(phoneDirA);
            Directory.CreateDirectory(phoneDirB);
            Directory.CreateDirectory(phoneDirBRemapped);

            WriteTestJpeg(Path.Combine(phoneDirA, "DEL_ON_A.jpg"), new DateTime(2026, 4, 1, 9, 0, 0), 100, 100, 100);
            WriteTestJpeg(Path.Combine(phoneDirA, "DEL_ON_B.jpg"), new DateTime(2026, 4, 1, 10, 0, 0), 150, 100, 100);
            WriteTestJpeg(Path.Combine(phoneDirA, "CONFLICT.jpg"), new DateTime(2026, 4, 1, 11, 0, 0), 80, 120, 160);

            var portA = GetFreeTcpPort();
            var portB = GetFreeTcpPort();
            serverA = new PhotoServer(new AppPaths(appA), new ServerSettings
            {
                PhotoRoot = "",
                PhoneSyncEnabled = true,
                ServerName = "PC-A",
                Port = portA,
                LanHost = $"127.0.0.1:{portA}",
                ServerEnabled = true,
                DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "phone-edge", PhotosDirectory = phoneDirA }],
            }, portA);
            serverA.Devices.AddOrAuthorize("phone-edge", "Pixel Edge", role: "phone");
            await serverA.StartAsync();

            serverB = new PhotoServer(new AppPaths(appB), new ServerSettings
            {
                PhotoRoot = "",
                PhoneSyncEnabled = true,
                ServerName = "PC-B",
                Port = portB,
                LanHost = $"127.0.0.1:{portB}",
                ServerEnabled = true,
                DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "phone-edge", PhotosDirectory = phoneDirB }],
            }, portB);
            await serverB.StartAsync();

            // Initial sync establishes baselines on both peers.
            await serverB.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);
            await serverA.MeshSync.SyncPeerAsync(serverB.Mesh.DeviceId, waitIfBusy: true);
            Assert.True(File.Exists(Path.Combine(phoneDirB, "DEL_ON_A.jpg")));
            Assert.True(File.Exists(Path.Combine(phoneDirB, "DEL_ON_B.jpg")));
            Assert.True(File.Exists(Path.Combine(phoneDirB, "CONFLICT.jpg")));

            // Mutate both sides: single-sided deletions on opposite sides + concurrent conflicting edits on CONFLICT.jpg.
            DeleteWithRetry(Path.Combine(phoneDirA, "DEL_ON_A.jpg"));
            DeleteWithRetry(Path.Combine(phoneDirB, "DEL_ON_B.jpg"));
            WriteTestJpegWithSize(Path.Combine(phoneDirA, "CONFLICT.jpg"), 160, 120, new DateTime(2026, 4, 2, 12, 0, 0), 250, 40, 40);
            WriteTestJpegWithSize(Path.Combine(phoneDirB, "CONFLICT.jpg"), 192, 144, new DateTime(2026, 4, 2, 13, 0, 0), 40, 40, 250);

            await serverB.MeshSync.SyncPeerAsync(serverA.Mesh.DeviceId, waitIfBusy: true);

            // Both single-sided deletions propagated cleanly.
            Assert.False(File.Exists(Path.Combine(phoneDirA, "DEL_ON_A.jpg")));
            Assert.False(File.Exists(Path.Combine(phoneDirB, "DEL_ON_A.jpg")));
            Assert.False(File.Exists(Path.Combine(phoneDirA, "DEL_ON_B.jpg")));
            Assert.False(File.Exists(Path.Combine(phoneDirB, "DEL_ON_B.jpg")));

            // Conflict preserved without data loss on both desktops!
            Assert.True(File.Exists(Path.Combine(phoneDirA, "CONFLICT.jpg")));
            Assert.True(File.Exists(Path.Combine(phoneDirB, "CONFLICT.jpg")));
            Assert.True(File.Exists(Path.Combine(phoneDirA, "CONFLICT_conflict_1.jpg")));
            Assert.True(File.Exists(Path.Combine(phoneDirB, "CONFLICT_conflict_1.jpg")));

            // Remap PC-B's local directory to a brand new empty directory -> baseline must reset and re-download (NEVER wipe PC-A!).
            var remappedSettings = serverB.Settings.Clone();
            remappedSettings.SetDevicePhoneSyncFolders("phone-edge", phoneDirBRemapped, "");
            await serverB.ApplySettingsAsync(remappedSettings);
            await serverB.MeshSync.SyncPeerAsync(serverA.Mesh.DeviceId, waitIfBusy: true);

            Assert.True(File.Exists(Path.Combine(phoneDirA, "CONFLICT.jpg")));
            Assert.True(File.Exists(Path.Combine(phoneDirA, "CONFLICT_conflict_1.jpg")));
            Assert.True(File.Exists(Path.Combine(phoneDirBRemapped, "CONFLICT.jpg")));
            Assert.True(File.Exists(Path.Combine(phoneDirBRemapped, "CONFLICT_conflict_1.jpg")));
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task Desktop_shared_phone_folder_sync_cleans_up_on_disable_clear_revocation_and_rejects_non_servers()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-phone-cleanup-");
        PhotoServer? serverA = null;
        PhotoServer? serverB = null;
        try
        {
            var appA = Path.Combine(root.FullName, "PC-A");
            var appB = Path.Combine(root.FullName, "PC-B");
            var phoneDirA = Path.Combine(appA, "PhoneA");
            var phoneDirB = Path.Combine(appB, "PhoneB");
            Directory.CreateDirectory(phoneDirA);
            Directory.CreateDirectory(phoneDirB);

            WriteTestJpeg(Path.Combine(phoneDirA, "KEEP.jpg"), new DateTime(2026, 5, 1, 10, 0, 0), 90, 180, 90);

            var portA = GetFreeTcpPort();
            var portB = GetFreeTcpPort();
            serverA = new PhotoServer(new AppPaths(appA), new ServerSettings
            {
                PhotoRoot = "",
                PhoneSyncEnabled = true,
                ServerName = "PC-A",
                Port = portA,
                LanHost = $"127.0.0.1:{portA}",
                ServerEnabled = true,
                DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "phone-clean", PhotosDirectory = phoneDirA }],
            }, portA);
            var (_, phoneTokenA) = serverA.Devices.AddOrAuthorize("phone-clean", "Pixel Clean", role: "phone");
            await serverA.StartAsync();

            serverB = new PhotoServer(new AppPaths(appB), new ServerSettings
            {
                PhotoRoot = "",
                PhoneSyncEnabled = true,
                ServerName = "PC-B",
                Port = portB,
                LanHost = $"127.0.0.1:{portB}",
                ServerEnabled = true,
                DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "phone-clean", PhotosDirectory = phoneDirB }],
            }, portB);
            await serverB.StartAsync();

            await serverB.MeshSync.PairWithServerAsync(serverA.CreatePairingOffer([$"127.0.0.1:{serverA.Port}"]).Uri);
            await serverA.MeshSync.SyncPeerAsync(serverB.Mesh.DeviceId, waitIfBusy: true);
            Assert.True(File.Exists(Path.Combine(phoneDirB, "KEEP.jpg")));
            Assert.Equal(1, serverA.MeshSync.GetPersistedPhoneBaselineFolderCount());
            Assert.Equal(1, serverB.MeshSync.GetPersistedPhoneBaselineFolderCount());

            // 1) Non-server client (phone) is strictly forbidden from /api/v1/mesh/phone/* endpoints.
            using (var phoneClient = CreatePinnedTestClient(serverA.CertificateFingerprint))
            {
                phoneClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", phoneTokenA);
                using var cfgResp = await phoneClient.GetAsync($"https://127.0.0.1:{serverA.Port}/api/v1/mesh/phone/config");
                Assert.Equal(HttpStatusCode.Forbidden, cfgResp.StatusCode);
                using var manResp = await phoneClient.GetAsync($"https://127.0.0.1:{serverA.Port}/api/v1/mesh/phone/manifest?phoneDeviceId=phone-clean&category=Photos");
                Assert.Equal(HttpStatusCode.Forbidden, manResp.StatusCode);
            }

            // 2) Clearing the phone directory on PC-B stops syncing & prunes baselines on both desktops;
            //    deleting locally while unconfigured and later re-enabling does NOT delete PC-A's copy!
            var clearedB = serverB.Settings.Clone();
            clearedB.SetDevicePhoneSyncFolders("phone-clean", "", "");
            await serverB.ApplySettingsAsync(clearedB);
            Assert.Equal(0, serverB.MeshSync.GetPersistedPhoneBaselineFolderCount());

            WriteTestJpeg(Path.Combine(phoneDirA, "WHILE_CLEARED.jpg"), new DateTime(2026, 5, 2, 10, 0, 0), 180, 90, 90);
            await serverA.MeshSync.SyncPeerAsync(serverB.Mesh.DeviceId, waitIfBusy: true);
            Assert.False(File.Exists(Path.Combine(phoneDirB, "WHILE_CLEARED.jpg")));
            Assert.Equal(0, serverA.MeshSync.GetPersistedPhoneBaselineFolderCount());

            DeleteWithRetry(Path.Combine(phoneDirB, "KEEP.jpg"));
            var restoredB = serverB.Settings.Clone();
            restoredB.SetDevicePhoneSyncFolders("phone-clean", phoneDirB, "");
            await serverB.ApplySettingsAsync(restoredB);
            await serverB.MeshSync.SyncPeerAsync(serverA.Mesh.DeviceId, waitIfBusy: true);
            Assert.True(File.Exists(Path.Combine(phoneDirA, "KEEP.jpg")));
            Assert.True(File.Exists(Path.Combine(phoneDirB, "KEEP.jpg")));
            Assert.True(File.Exists(Path.Combine(phoneDirB, "WHILE_CLEARED.jpg")));

            // 3) Disabling PhoneSyncEnabled on PC-B stops syncing, rejects manifest with 409, and prunes baselines.
            var disabledB = serverB.Settings.Clone();
            disabledB.PhoneSyncEnabled = false;
            await serverB.ApplySettingsAsync(disabledB);
            Assert.Equal(0, serverB.MeshSync.GetPersistedPhoneBaselineFolderCount());
            Assert.False(serverB.MeshSync.GetLocalPhoneSyncConfig().PhoneSyncEnabled);

            var reenabledB = serverB.Settings.Clone();
            reenabledB.PhoneSyncEnabled = true;
            await serverB.ApplySettingsAsync(reenabledB);
            await serverB.MeshSync.SyncPeerAsync(serverA.Mesh.DeviceId, waitIfBusy: true);
            Assert.Equal(1, serverB.MeshSync.GetPersistedPhoneBaselineFolderCount());

            // 4) Revoking phone-clean propagates across desktops, prunes baselines on both, rejects peer phone requests with 403,
            //    and stops further syncing even while folder paths remain in Settings.
            Assert.True(serverA.RevokeDevice("phone-clean"));
            Assert.Equal(0, serverA.MeshSync.GetPersistedPhoneBaselineFolderCount());
            await serverA.MeshSync.SyncPeerAsync(serverB.Mesh.DeviceId, waitIfBusy: true);
            Assert.Equal(0, serverB.MeshSync.GetPersistedPhoneBaselineFolderCount());

            WriteTestJpeg(Path.Combine(phoneDirA, "AFTER_REVOKE.jpg"), new DateTime(2026, 5, 3, 10, 0, 0), 40, 40, 40);
            await serverA.MeshSync.SyncPeerAsync(serverB.Mesh.DeviceId, waitIfBusy: true);
            Assert.False(File.Exists(Path.Combine(phoneDirB, "AFTER_REVOKE.jpg")));

            var peerTokenToB = serverA.Mesh.GetPeerToken(serverB.Mesh.DeviceId);
            using (var serverClient = CreatePinnedTestClient(serverB.CertificateFingerprint))
            {
                serverClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", peerTokenToB);
                using var revokedResp = await serverClient.GetAsync($"https://127.0.0.1:{serverB.Port}/api/v1/mesh/phone/manifest?phoneDeviceId=phone-clean&category=Photos");
                Assert.Equal(HttpStatusCode.Forbidden, revokedResp.StatusCode);
            }
        }
        finally
        {
            if (serverA is not null) await serverA.DisposeAsync();
            if (serverB is not null) await serverB.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task Desktop_shared_phone_folder_sync_degrades_gracefully_with_older_desktop_peer_returning_404()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-phone-compat-");
        PhotoServer? serverA = null;
        WebApplication? legacyPeer = null;
        try
        {
            var appA = Path.Combine(root.FullName, "PC-A");
            var phoneDirA = Path.Combine(appA, "PhoneA");
            WriteTestJpeg(Path.Combine(phoneDirA, "COMPAT.jpg"), new DateTime(2026, 6, 1, 10, 0, 0), 100, 150, 200);

            var portA = GetFreeTcpPort();
            serverA = new PhotoServer(new AppPaths(appA), new ServerSettings
            {
                PhotoRoot = "",
                PhoneSyncEnabled = true,
                ServerName = "PC-A-New",
                Port = portA,
                LanHost = $"127.0.0.1:{portA}",
                ServerEnabled = true,
                DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "phone-compat", PhotosDirectory = phoneDirA }],
            }, portA);
            serverA.Devices.AddOrAuthorize("phone-compat", "Pixel Compat", role: "phone");
            await serverA.StartAsync();

            // Spin up a minimal HTTPS peer simulating an older JeekPhoto server that has gossip/sync/root endpoints
            // but does NOT implement /api/v1/mesh/phone/config (returns 404).
            var legacyCert = ServerCertificate.LoadOrCreate(Path.Combine(root.FullName, "legacy.pfx"));
            var legacyFp = ServerCertificate.Fingerprint(legacyCert);
            var legacyPort = GetFreeTcpPort();
            var legacyDeviceId = "legacy-desktop-0001";
            var (_, meshId, _, _) = serverA.Mesh.GetIdentity();
            var phoneConfigHit = false;

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k =>
                k.Listen(IPAddress.Loopback, legacyPort, o => o.UseHttps(legacyCert)));
            legacyPeer = builder.Build();

            legacyPeer.MapPost("/api/v1/mesh/gossip", () =>
                Results.Json(new MeshGossipResponse(
                    MeshId: meshId,
                    ServerDeviceId: legacyDeviceId,
                    ServerName: "PC-Legacy",
                    Directory: [],
                    Revoked: []), ApiJsonContext.Default.MeshGossipResponse));
            legacyPeer.MapPost("/api/v1/mesh/sync/journal", () =>
                Results.Json(new MeshJournalSyncResponse([], [], 0, 0, PhotoRootConfigured: false), ApiJsonContext.Default.MeshJournalSyncResponse));
            legacyPeer.MapPost("/api/v1/mesh/sync/db/pull", () =>
                Results.Json(new MeshDbSyncPullResponse(HasMore: false), ApiJsonContext.Default.MeshDbSyncPullResponse));
            legacyPeer.MapPost("/api/v1/mesh/sync/db/push", () =>
                Results.Json(new MeshDbSyncBatchResponse(0), ApiJsonContext.Default.MeshDbSyncBatchResponse));
            legacyPeer.MapGet("/api/v1/mesh/root/config", () =>
                Results.Json(new MeshRootSyncConfigResponse(false, "", false, 0, false), ApiJsonContext.Default.MeshRootSyncConfigResponse));
            legacyPeer.MapGet("/api/v1/mesh/phone/config", () =>
            {
                phoneConfigHit = true;
                return Results.StatusCode(StatusCodes.Status404NotFound);
            });

            await legacyPeer.StartAsync();

            serverA.Mesh.UpsertDirectPeer(
                new MeshPeerDto(
                    DeviceId: legacyDeviceId,
                    Name: "PC-Legacy",
                    Platform: "windows",
                    Role: "server",
                    Fingerprint: legacyFp,
                    LanHosts: [$"127.0.0.1:{legacyPort}"],
                    UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                token: "legacy-token-ok",
                lastHost: $"127.0.0.1:{legacyPort}");

            var ok = await serverA.MeshSync.SyncPeerAsync(legacyDeviceId, waitIfBusy: true);
            Assert.True(ok);
            Assert.True(phoneConfigHit);
            Assert.Null(serverA.Mesh.GetPeer(legacyDeviceId)?.LastError);
            Assert.True(File.Exists(Path.Combine(phoneDirA, "COMPAT.jpg")));
        }
        finally
        {
            if (legacyPeer is not null) await legacyPeer.DisposeAsync();
            if (serverA is not null) await serverA.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task SyncAllPeers_caller_cancellation_does_not_record_last_error()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-cancel-");
        PhotoServer? serverA = null;
        WebApplication? slowPeer = null;
        try
        {
            var appA = Path.Combine(root.FullName, "PC-A");
            var portA = GetFreeTcpPort();
            serverA = new PhotoServer(new AppPaths(appA), new ServerSettings
            {
                PhotoRoot = "",
                PhoneSyncEnabled = false,
                ServerName = "PC-A",
                Port = portA,
                LanHost = $"127.0.0.1:{portA}",
                ServerEnabled = true,
            }, portA);
            await serverA.StartAsync();

            var peerCert = ServerCertificate.LoadOrCreate(Path.Combine(root.FullName, "slow.pfx"));
            var peerFp = ServerCertificate.Fingerprint(peerCert);
            var peerPort = GetFreeTcpPort();
            var peerDeviceId = "slow-desktop-0001";
            var (_, meshId, _, _) = serverA.Mesh.GetIdentity();
            var journalReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k =>
                k.Listen(IPAddress.Loopback, peerPort, o => o.UseHttps(peerCert)));
            slowPeer = builder.Build();

            slowPeer.MapPost("/api/v1/mesh/gossip", () =>
                Results.Json(new MeshGossipResponse(
                    MeshId: meshId,
                    ServerDeviceId: peerDeviceId,
                    ServerName: "PC-Slow",
                    Directory: [],
                    Revoked: []), ApiJsonContext.Default.MeshGossipResponse));
            slowPeer.MapPost("/api/v1/mesh/sync/journal", async (CancellationToken ct) =>
            {
                journalReached.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return Results.Json(new MeshJournalSyncResponse([], [], 0, 0, PhotoRootConfigured: false), ApiJsonContext.Default.MeshJournalSyncResponse);
            });

            await slowPeer.StartAsync();

            serverA.Mesh.UpsertDirectPeer(
                new MeshPeerDto(
                    DeviceId: peerDeviceId,
                    Name: "PC-Slow",
                    Platform: "windows",
                    Role: "server",
                    Fingerprint: peerFp,
                    LanHosts: [$"127.0.0.1:{peerPort}"],
                    UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                token: "slow-token-ok",
                lastHost: $"127.0.0.1:{peerPort}");
            serverA.Mesh.UpdatePeerSyncResult(peerDeviceId, DateTimeOffset.UtcNow, "已是最新", error: null);

            using var cts = new CancellationTokenSource();
            var syncTask = serverA.MeshSync.SyncAllPeersAsync(waitIfBusy: true, cts.Token);
            await journalReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cts.Cancel();

            var (synced, failed) = await syncTask;
            Assert.Equal(0, synced);
            Assert.Equal(0, failed);

            var peer = serverA.Mesh.GetPeer(peerDeviceId);
            Assert.NotNull(peer);
            Assert.Null(peer!.LastError);
            Assert.Equal("已是最新", peer.LastSyncSummary);
        }
        finally
        {
            if (slowPeer is not null) await slowPeer.DisposeAsync();
            if (serverA is not null) await serverA.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task SyncAllPeers_dispose_during_inflight_sync_does_not_persist_last_error()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-dispose-");
        PhotoServer? serverA = null;
        WebApplication? slowPeer = null;
        try
        {
            var appA = Path.Combine(root.FullName, "PC-A");
            var portA = GetFreeTcpPort();
            serverA = new PhotoServer(new AppPaths(appA), new ServerSettings
            {
                PhotoRoot = "",
                PhoneSyncEnabled = false,
                ServerName = "PC-A",
                Port = portA,
                LanHost = $"127.0.0.1:{portA}",
                ServerEnabled = true,
            }, portA);
            await serverA.StartAsync();

            var peerCert = ServerCertificate.LoadOrCreate(Path.Combine(root.FullName, "slow2.pfx"));
            var peerFp = ServerCertificate.Fingerprint(peerCert);
            var peerPort = GetFreeTcpPort();
            var peerDeviceId = "slow-desktop-0002";
            var (_, meshId, _, _) = serverA.Mesh.GetIdentity();
            var journalReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k =>
                k.Listen(IPAddress.Loopback, peerPort, o => o.UseHttps(peerCert)));
            slowPeer = builder.Build();

            slowPeer.MapPost("/api/v1/mesh/gossip", () =>
                Results.Json(new MeshGossipResponse(
                    MeshId: meshId,
                    ServerDeviceId: peerDeviceId,
                    ServerName: "PC-Slow-2",
                    Directory: [],
                    Revoked: []), ApiJsonContext.Default.MeshGossipResponse));
            slowPeer.MapPost("/api/v1/mesh/sync/journal", async (CancellationToken ct) =>
            {
                journalReached.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return Results.Json(new MeshJournalSyncResponse([], [], 0, 0, PhotoRootConfigured: false), ApiJsonContext.Default.MeshJournalSyncResponse);
            });

            await slowPeer.StartAsync();

            serverA.Mesh.UpsertDirectPeer(
                new MeshPeerDto(
                    DeviceId: peerDeviceId,
                    Name: "PC-Slow-2",
                    Platform: "windows",
                    Role: "server",
                    Fingerprint: peerFp,
                    LanHosts: [$"127.0.0.1:{peerPort}"],
                    UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                token: "slow-token-ok",
                lastHost: $"127.0.0.1:{peerPort}");
            serverA.Mesh.UpdatePeerSyncResult(peerDeviceId, DateTimeOffset.UtcNow, "已是最新", error: null);

            // Simulate manual sync without caller cancellation token interrupted by app shutdown/update.
            var syncTask = serverA.MeshSync.SyncAllPeersAsync(waitIfBusy: true);
            await journalReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            serverA.MeshSync.Dispose();

            var (synced, failed) = await syncTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, synced);
            Assert.Equal(0, failed);

            // Reload Mesh.json from disk to verify persisted state was not polluted with LastError.
            var persisted = new MeshStore(new AppPaths(appA).MeshFile);
            var peer = persisted.GetPeer(peerDeviceId);
            Assert.NotNull(peer);
            Assert.Null(peer!.LastError);
            Assert.Equal("已是最新", peer.LastSyncSummary);
        }
        finally
        {
            if (slowPeer is not null) await slowPeer.DisposeAsync();
            if (serverA is not null) await serverA.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    [Fact]
    public async Task Desktop_shared_phone_folder_sync_skips_download_when_file_arrived_concurrently_and_persists_partial_baseline()
    {
        var root = Directory.CreateTempSubdirectory("jeekphoto-mesh-phone-dedup-");
        PhotoServer? serverA = null;
        WebApplication? peer = null;
        try
        {
            var appA = Path.Combine(root.FullName, "PC-A");
            var phoneDirA = Path.Combine(appA, "PhoneA");
            var upload1Path = Path.Combine(phoneDirA, "UP1.jpg");
            var upload2Path = Path.Combine(phoneDirA, "UP2.jpg");
            var concurrentPath = Path.Combine(phoneDirA, "ARRIVED.jpg");
            WriteTestJpeg(upload1Path, new DateTime(2026, 6, 1, 10, 0, 0), 80, 120, 160);
            WriteTestJpeg(upload2Path, new DateTime(2026, 6, 1, 10, 1, 0), 90, 130, 170);

            var stagedArrived = Path.Combine(root.FullName, "ARRIVED_STAGE.jpg");
            WriteTestJpeg(stagedArrived, new DateTime(2026, 6, 1, 10, 2, 0), 100, 140, 180);
            var arrivedInfo = new FileInfo(stagedArrived);
            var arrivedMtimeMs = new DateTimeOffset(arrivedInfo.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();

            var portA = GetFreeTcpPort();
            serverA = new PhotoServer(new AppPaths(appA), new ServerSettings
            {
                PhotoRoot = "",
                PhoneSyncEnabled = true,
                ServerName = "PC-A",
                Port = portA,
                LanHost = $"127.0.0.1:{portA}",
                ServerEnabled = true,
                DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "phone-dedup", PhotosDirectory = phoneDirA }],
            }, portA);
            serverA.Devices.AddOrAuthorize("phone-dedup", "Pixel Dedup", role: "phone");
            await serverA.StartAsync();

            var peerCert = ServerCertificate.LoadOrCreate(Path.Combine(root.FullName, "peer.pfx"));
            var peerFp = ServerCertificate.Fingerprint(peerCert);
            var peerPort = GetFreeTcpPort();
            var peerDeviceId = "peer-dedup-0001";
            var (_, meshId, _, _) = serverA.Mesh.GetIdentity();
            var downloadHits = 0;
            var uploadCount = 0;
            using var cancelSecondUploadCts = new CancellationTokenSource();
            var cancelOnSecondUpload = false;

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k =>
                k.Listen(IPAddress.Loopback, peerPort, o => o.UseHttps(peerCert)));
            peer = builder.Build();

            peer.MapPost("/api/v1/mesh/gossip", () =>
                Results.Json(new MeshGossipResponse(
                    MeshId: meshId,
                    ServerDeviceId: peerDeviceId,
                    ServerName: "PC-Peer",
                    Directory: [],
                    Revoked: []), ApiJsonContext.Default.MeshGossipResponse));
            peer.MapPost("/api/v1/mesh/sync/journal", () =>
                Results.Json(new MeshJournalSyncResponse([], [], 0, 0, PhotoRootConfigured: false), ApiJsonContext.Default.MeshJournalSyncResponse));
            peer.MapPost("/api/v1/mesh/sync/db/pull", () =>
                Results.Json(new MeshDbSyncPullResponse(HasMore: false), ApiJsonContext.Default.MeshDbSyncPullResponse));
            peer.MapPost("/api/v1/mesh/sync/db/push", () =>
                Results.Json(new MeshDbSyncBatchResponse(0), ApiJsonContext.Default.MeshDbSyncBatchResponse));
            peer.MapGet("/api/v1/mesh/root/config", () =>
                Results.Json(new MeshRootSyncConfigResponse(false, "", false, 0, false), ApiJsonContext.Default.MeshRootSyncConfigResponse));
            peer.MapGet("/api/v1/mesh/phone/config", () =>
                Results.Json(new MeshPhoneSyncConfigResponse(true, [
                    new MeshPhoneSyncFolderConfig("phone-dedup", SyncCategory.Photos, "REMOTE_DIR_KEY", DirectoryExists: true, Revision: 1, MarkerValid: true)
                ]), ApiJsonContext.Default.MeshPhoneSyncConfigResponse));
            peer.MapGet("/api/v1/mesh/phone/manifest", () =>
            {
                // Simulate the peer concurrently pushing ARRIVED.jpg into phoneDirA right after PC-A already took its local manifest.
                if (!File.Exists(concurrentPath))
                {
                    File.Copy(stagedArrived, concurrentPath);
                    File.SetLastWriteTimeUtc(concurrentPath, arrivedInfo.LastWriteTimeUtc);
                }
                return Results.Json(new MeshPhoneSyncManifestResponse(
                    "phone-dedup",
                    SyncCategory.Photos,
                    "REMOTE_DIR_KEY",
                    [new SyncFileEntry("ARRIVED.jpg", arrivedInfo.Length, arrivedMtimeMs)],
                    Revision: 1), ApiJsonContext.Default.MeshPhoneSyncManifestResponse);
            });
            peer.MapPost("/api/v1/mesh/phone/upload", async (string fileName, long? lastModifiedMs, HttpContext ctx) =>
            {
                uploadCount++;
                if (cancelOnSecondUpload && uploadCount >= 2)
                {
                    cancelSecondUploadCts.Cancel();
                    await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted);
                }
                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
                return Results.Json(new SyncUploadResponse(fileName, ms.Length, lastModifiedMs ?? 0, uploadCount), ApiJsonContext.Default.SyncUploadResponse);
            });
            peer.MapGet("/api/v1/mesh/phone/download", () =>
            {
                Interlocked.Increment(ref downloadHits);
                return Results.File(stagedArrived, "image/jpeg");
            });

            await peer.StartAsync();

            serverA.Mesh.UpsertDirectPeer(
                new MeshPeerDto(
                    DeviceId: peerDeviceId,
                    Name: "PC-Peer",
                    Platform: "windows",
                    Role: "server",
                    Fingerprint: peerFp,
                    LanHosts: [$"127.0.0.1:{peerPort}"],
                    UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                token: "dedup-token-ok",
                lastHost: $"127.0.0.1:{peerPort}");

            // Step 1: Verify concurrent arrival skips /phone/download and records ARRIVED.jpg in baseline.
            var (syncedFirst, failedFirst) = await serverA.MeshSync.SyncAllPeersAsync(waitIfBusy: true);
            Assert.Equal(1, syncedFirst);
            Assert.Equal(0, failedFirst);
            Assert.Equal(0, downloadHits);
            var baselinesAfterFirst = await File.ReadAllTextAsync(new AppPaths(appA).MeshPhoneBaselinesFile);
            Assert.Contains("ARRIVED.jpg", baselinesAfterFirst, StringComparison.OrdinalIgnoreCase);

            // Step 2: Add two more files and cancel mid-batch on the 2nd upload; verify the 1st upload is still persisted in baseline.
            WriteTestJpeg(Path.Combine(phoneDirA, "UP3.jpg"), new DateTime(2026, 6, 1, 10, 3, 0), 110, 150, 190);
            WriteTestJpeg(Path.Combine(phoneDirA, "UP4.jpg"), new DateTime(2026, 6, 1, 10, 4, 0), 120, 160, 200);
            uploadCount = 0;
            cancelOnSecondUpload = true;
            var (synced, failed) = await serverA.MeshSync.SyncAllPeersAsync(waitIfBusy: true, cancelSecondUploadCts.Token);
            Assert.Equal(0, synced);
            Assert.Equal(0, failed);
            Assert.Equal(0, downloadHits);
            Assert.Null(serverA.Mesh.GetPeer(peerDeviceId)?.LastError);

            var baselinesJson = await File.ReadAllTextAsync(new AppPaths(appA).MeshPhoneBaselinesFile);
            Assert.Contains("UP3.jpg", baselinesJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("UP4.jpg", baselinesJson, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (peer is not null) await peer.DisposeAsync();
            if (serverA is not null) await serverA.DisposeAsync();
            try { root.Delete(true); } catch { }
        }
    }

    private static void DeleteWithRetry(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static void WriteTestJpegWithSize(string path, int width, int height, DateTime localTime, byte r, byte g, byte b)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var img = Image.Black(width, height, bands: 3).Linear([1, 1, 1], [r, g, b]).Cast(Enums.BandFormat.Uchar);
        img.Jpegsave(path, q: 90);
        File.SetLastWriteTimeUtc(path, localTime.ToUniversalTime());
    }

    private static void WriteTestJpeg(string path, DateTime localTime, byte r, byte g, byte b)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var img = Image.Black(128, 96, bands: 3).Linear([1, 1, 1], [r, g, b]).Cast(Enums.BandFormat.Uchar);
        img.Jpegsave(path, q: 90);
        File.SetLastWriteTimeUtc(path, localTime.ToUniversalTime());
    }

    private static byte[] MakeNormalizedHalfBytes(int dim, int hotIndex)
    {
        var floats = new float[dim];
        floats[hotIndex] = 1f;
        var half = new Half[dim];
        TensorPrimitives.ConvertToHalf(floats, half);
        return MemoryMarshal.AsBytes(half.AsSpan()).ToArray();
    }

    private static async Task<(string Event, string Data)> ReadSseEventAsync(StreamReader reader, CancellationToken ct)
    {
        var evt = "";
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) return ("eof", "");
            if (line.StartsWith("event:", StringComparison.Ordinal))
                evt = line["event:".Length..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
                return (evt, line["data:".Length..].Trim());
        }
        return ("timeout", "");
    }

    private static HttpClient CreatePinnedTestClient(string fingerprint)
    {
        var handler = TlsPinning.CreatePinnedHttpHandler(fingerprint, connectTimeout: TimeSpan.FromSeconds(5));
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    private static async Task<PairResponse> PairPhoneAsync(PhotoServer server, string deviceId, string deviceName)
    {
        var offer = server.CreatePairingOffer([$"127.0.0.1:{server.Port}"]);
        var link = MeshSyncService.ParsePairingUri(offer.Uri);
        using var client = CreatePinnedTestClient(server.CertificateFingerprint);
        using var resp = await client.PostAsJsonAsync(
            $"https://127.0.0.1:{server.Port}/api/v1/pair",
            new PairRequest(link.Code, deviceName, DeviceId: deviceId, Platform: "android", Role: "phone"),
            ApiJsonContext.Default.PairRequest);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync(ApiJsonContext.Default.PairResponse))!;
    }

    private static async Task<MeshAuthResponse> MeshAuthPhoneAsync(PhotoServer server, string deviceId, string deviceName, string meshKey)
    {
        using var client = CreatePinnedTestClient(server.CertificateFingerprint);
        using var challengeResp = await client.PostAsJsonAsync(
            $"https://127.0.0.1:{server.Port}/api/v1/mesh/challenge",
            new MeshChallengeRequest(deviceId),
            ApiJsonContext.Default.MeshChallengeRequest);
        challengeResp.EnsureSuccessStatusCode();
        var challenge = (await challengeResp.Content.ReadFromJsonAsync(ApiJsonContext.Default.MeshChallengeResponse))!;
        var proof = MeshTrust.ComputeAuthProof(meshKey, challenge.Nonce, deviceId, server.CertificateFingerprint, service: MeshSyncService.ServiceName);

        using var authResp = await client.PostAsJsonAsync(
            $"https://127.0.0.1:{server.Port}/api/v1/mesh/auth",
            new MeshAuthRequest(deviceId, deviceName, challenge.Nonce, proof, Platform: "android", Role: "phone"),
            ApiJsonContext.Default.MeshAuthRequest);
        authResp.EnsureSuccessStatusCode();
        return (await authResp.Content.ReadFromJsonAsync(ApiJsonContext.Default.MeshAuthResponse))!;
    }

    private static async Task<MeshGossipResponse> GossipAsClientAsync(PhotoServer server, string token, string meshId, string deviceId, string deviceName)
    {
        using var client = CreatePinnedTestClient(server.CertificateFingerprint);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{server.Port}/api/v1/mesh/gossip")
        {
            Content = JsonContent.Create(new MeshGossipRequest(meshId, [], [], deviceId, deviceName), ApiJsonContext.Default.MeshGossipRequest),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await client.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync(ApiJsonContext.Default.MeshGossipResponse))!;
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
