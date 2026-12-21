using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using JeekPhoto.Client;
using JeekPhoto.Client.Remote;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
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

            // Both desktops automatically inherit each other's paired phone with SyncEnabled=false!
            var phone1OnB = serverB.Devices.List().FirstOrDefault(d => d.Id == "phone-one-id");
            Assert.NotNull(phone1OnB);
            Assert.Equal("phone", phone1OnB.Role);
            Assert.Equal("mesh", phone1OnB.Source);
            Assert.False(phone1OnB.SyncEnabled);
            Assert.Equal("Pixel-A", phone1OnB.Name);

            var phone2OnA = serverA.Devices.List().FirstOrDefault(d => d.Id == "phone-two-id");
            Assert.NotNull(phone2OnA);
            Assert.Equal("phone", phone2OnA.Role);
            Assert.Equal("mesh", phone2OnA.Source);
            Assert.False(phone2OnA.SyncEnabled);
            Assert.Equal("Pixel-B", phone2OnA.Name);

            // 3) Phone-1 authenticates directly to PC-B via MeshTrust without re-pairing, keeping SyncEnabled=false.
            var phone1AuthB = await MeshAuthPhoneAsync(serverB, "phone-one-id", "Pixel-A", phone1Pair.MeshKey!);
            Assert.NotEmpty(phone1AuthB.Token);
            Assert.NotNull(serverB.Devices.Authenticate(phone1AuthB.Token, "127.0.0.1"));
            var phone1OnBAfterAuth = serverB.Devices.List().First(d => d.Id == "phone-one-id");
            Assert.False(phone1OnBAfterAuth.SyncEnabled);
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
            Assert.False(phone3OnB.SyncEnabled);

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
