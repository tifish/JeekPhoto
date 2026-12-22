package com.tinyfish.jeekphoto.data

import com.tinyfish.jeekphoto.net.DiscoveredLanServer
import com.tinyfish.jeekphoto.net.LanDiscovery
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.util.concurrent.atomic.AtomicInteger
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.yield
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.buildJsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class LanPairingCoordinatorTest {
    private val fpA = "A".repeat(64)
    private val fpB = "B".repeat(64)
    private val fpC = "C".repeat(64)

    private class FakeLanPairingStore(
        var pairing: PairingConfig? = null,
        var meshServers: List<MeshServerEntry> = emptyList(),
        ignoredServers: List<IgnoredLanServer> = emptyList(),
        var clientDeviceId: String = "0123456789abcdef0123456789abcdef",
    ) : LanPairingStore {
        val ignored = ignoredServers.toMutableList()

        override suspend fun currentPairing(): PairingConfig? = pairing
        override suspend fun getOrCreateClientDeviceId(): String = clientDeviceId
        override suspend fun currentMeshServers(): List<MeshServerEntry> = meshServers
        override suspend fun currentIgnoredLanServers(): List<IgnoredLanServer> = ignored.toList()
        override suspend fun ignoreLanServer(server: DiscoveredLanServer) {
            ignored.removeAll { it.matches(server.serverId, server.fingerprint) }
            ignored.add(
                IgnoredLanServer(
                    serverId = server.serverId,
                    fingerprint = server.fingerprint.uppercase(),
                    name = server.name,
                    ignoredAtMs = 1L,
                )
            )
        }

        override suspend fun clearIgnoredLanServers() {
            ignored.clear()
        }
    }

    private fun pairingA() = PairingConfig(
        serverName = "PC-A",
        hosts = listOf("192.168.1.10:52443"),
        fingerprint = fpA,
        token = "tok",
        deviceId = "dev-1",
        serverDeviceId = "srv-a",
    )

    @Test
    fun filterExcludesCurrentPairedMeshAndIgnoredServers() {
        val serverA = DiscoveredLanServer("srv-a", "PC-A", fpA, 52443, listOf("192.168.1.10:52443"))
        val serverB = DiscoveredLanServer("srv-b", "PC-B", fpB, 52443, listOf("192.168.1.11:52443"))
        val serverC = DiscoveredLanServer("srv-c", "PC-C", fpC, 52443, listOf("192.168.1.12:52443"))

        val currentPairing = PairingConfig(
            serverName = "PC-A",
            hosts = listOf("192.168.1.10:52443"),
            fingerprint = fpA,
            token = "tok",
            deviceId = "dev-1",
            serverDeviceId = "srv-a",
        )
        val mesh = listOf(
            MeshServerEntry(deviceId = "srv-b", name = "PC-B", fingerprint = fpB, lanHosts = listOf("192.168.1.11:52443")),
        )
        val ignored = listOf(
            IgnoredLanServer(serverId = "srv-c", fingerprint = fpC, name = "PC-C", ignoredAtMs = 1L),
        )

        val none = filterDiscoverableLanServers(listOf(serverA, serverB, serverC), currentPairing, mesh, ignored)
        assertTrue(none.isEmpty())

        // After clearing ignored servers, PC-C becomes discoverable again.
        val afterClear = filterDiscoverableLanServers(listOf(serverA, serverB, serverC), currentPairing, mesh, emptyList())
        assertEquals(listOf(serverC), afterClear)

        // When unpaired and not ignored, all discovered servers are eligible.
        val unpaired = filterDiscoverableLanServers(listOf(serverA, serverB), null, emptyList(), ignored)
        assertEquals(listOf(serverA, serverB), unpaired)
    }

    @Test
    fun cooldownGateThrottlesRepeatedForegroundChecksUntilElapsedOrReset() {
        var now = 10_000L
        val gate = LanDiscoveryCooldownGate(initialCooldownMs = 60_000L, clockMs = { now })

        // First foreground entry triggers a check.
        assertTrue(gate.tryAcquireAutoCheck())
        assertEquals(1, gate.checkCount)
        assertEquals(0, gate.skipCount)
        assertEquals(60_000L, gate.remainingMs())

        // Switching back to app within cooldown is throttled.
        now += 20_000L
        assertFalse(gate.tryAcquireAutoCheck())
        assertEquals(1, gate.checkCount)
        assertEquals(1, gate.skipCount)
        assertEquals(40_000L, gate.remainingMs())

        // After cooldown elapses, foreground entry checks again.
        now += 40_000L
        assertEquals(0L, gate.remainingMs())
        assertTrue(gate.tryAcquireAutoCheck())
        assertEquals(2, gate.checkCount)

        // Explicit reset (e.g. from Settings re-prompt) allows immediate check.
        now += 5_000L
        assertFalse(gate.tryAcquireAutoCheck())
        gate.reset()
        assertEquals(0L, gate.remainingMs())
        assertTrue(gate.tryAcquireAutoCheck())
        assertEquals(3, gate.checkCount)
    }

    @Test
    fun discoverLanServersParsesUdpDiscoverReply() = runBlocking {
        val responder = DatagramSocket(InetSocketAddress(InetAddress.getByName("127.0.0.1"), 0))
        val port = responder.localPort
        val serverThread = Thread {
            responder.use { sock ->
                sock.soTimeout = 2000
                val buf = ByteArray(2048)
                val req = DatagramPacket(buf, buf.size)
                try {
                    sock.receive(req)
                    val obj = Json.parseToJsonElement(String(req.data, req.offset, req.length, Charsets.UTF_8)).jsonObject
                    if (obj["type"]?.jsonPrimitive?.contentOrNull == "discover" &&
                        obj["service"]?.jsonPrimitive?.contentOrNull == LanDiscovery.SERVICE_NAME
                    ) {
                        val reply = buildJsonObject {
                            put("type", "discover_reply")
                            put("service", LanDiscovery.SERVICE_NAME)
                            put("serverId", "srv-unit-1")
                            put("name", "UnitTest-PC")
                            put("fp", fpA.lowercase())
                            put("port", 52443)
                            put("hosts", buildJsonArray { add(kotlinx.serialization.json.JsonPrimitive("192.168.1.99:52443")) })
                            put("nonce", obj["nonce"]?.jsonPrimitive?.contentOrNull.orEmpty())
                        }.toString().toByteArray(Charsets.UTF_8)
                        sock.send(DatagramPacket(reply, reply.size, req.address, req.port))
                    }
                } catch (_: Exception) {
                }
            }
        }
        serverThread.start()

        val found = LanDiscovery.discoverLanServers(
            timeoutMs = 1500,
            discoveryPort = port,
            targetAddress = InetAddress.getByName("127.0.0.1"),
        )
        serverThread.join(2000)

        assertEquals(1, found.size)
        assertEquals("srv-unit-1", found[0].serverId)
        assertEquals("UnitTest-PC", found[0].name)
        assertEquals(fpA, found[0].fingerprint)
        assertEquals(52443, found[0].port)
        assertTrue(found[0].hosts.contains("127.0.0.1:52443"))
        assertTrue(found[0].hosts.contains("192.168.1.99:52443"))
    }

    @Test
    fun foregroundSkipsAutoDiscoveryWhenAlreadyPaired() = runBlocking {
        val store = FakeLanPairingStore(pairing = pairingA())
        val serverB = DiscoveredLanServer("srv-b", "PC-B", fpB, 52443, listOf("192.168.1.11:52443"))
        val discoverCalls = AtomicInteger(0)
        val coordinator = LanPairingCoordinator(
            scope = this,
            store = store,
            isLanNetworkAvailable = { true },
            isPaired = { store.pairing != null },
            onPaired = {},
            discover = { _, _, _ ->
                discoverCalls.incrementAndGet()
                listOf(serverB)
            },
            clockMs = { 10_000L },
        )

        val triggered = coordinator.onAppForegrounded()
        coordinator.awaitScanForTesting()

        assertFalse(triggered)
        assertEquals(0, discoverCalls.get())
        assertEquals("already_paired", coordinator.lastSkipReason)
        assertEquals(0, coordinator.autoCheckCount)
        assertEquals(0, coordinator.cooldownSkipCount)
        assertEquals(0L, coordinator.cooldownRemainingMs())
        assertEquals(LanPairingUiState.Idle, coordinator.uiState.value)
    }

    @Test
    fun foregroundRunsAutoDiscoveryAfterUnpair() = runBlocking {
        val store = FakeLanPairingStore(pairing = pairingA())
        val serverB = DiscoveredLanServer("srv-b", "PC-B", fpB, 52443, listOf("192.168.1.11:52443"))
        val discoverCalls = AtomicInteger(0)
        var now = 10_000L
        val coordinator = LanPairingCoordinator(
            scope = this,
            store = store,
            isLanNetworkAvailable = { true },
            isPaired = { store.pairing != null },
            onPaired = {},
            discover = { _, _, _ ->
                discoverCalls.incrementAndGet()
                listOf(serverB)
            },
            clockMs = { now },
        )

        // While paired, foreground auto-discovery is skipped without consuming cooldown.
        assertFalse(coordinator.onAppForegrounded())
        assertEquals("already_paired", coordinator.lastSkipReason)
        assertEquals(0, discoverCalls.get())
        assertEquals(0, coordinator.autoCheckCount)

        // After unpairing, returning to foreground immediately runs auto-discovery.
        store.pairing = null
        now += 1_000L
        val triggered = coordinator.onAppForegrounded()
        assertTrue(triggered)
        assertNull(coordinator.lastSkipReason)
        assertEquals(1, coordinator.autoCheckCount)

        coordinator.awaitScanForTesting()
        assertEquals(1, discoverCalls.get())
        assertEquals(
            LanPairingUiState.PromptConnect(server = serverB, alreadyPairedOther = false),
            coordinator.uiState.value,
        )
    }

    @Test
    fun manualScanAndResetIgnoredStillWorkWhenAlreadyPaired() = runBlocking {
        val store = FakeLanPairingStore(pairing = pairingA())
        val serverA = DiscoveredLanServer("srv-a", "PC-A", fpA, 52443, listOf("192.168.1.10:52443"))
        val serverB = DiscoveredLanServer("srv-b", "PC-B", fpB, 52443, listOf("192.168.1.11:52443"))
        val discoverCalls = AtomicInteger(0)
        val coordinator = LanPairingCoordinator(
            scope = this,
            store = store,
            isLanNetworkAvailable = { true },
            isPaired = { store.pairing != null },
            onPaired = {},
            discover = { _, _, _ ->
                discoverCalls.incrementAndGet()
                listOf(serverA, serverB)
            },
            clockMs = { 10_000L },
        )

        // Manual scan works even when already paired and filters out the currently paired PC-A.
        coordinator.scanManually()
        coordinator.awaitScanForTesting()

        assertEquals(1, discoverCalls.get())
        assertEquals(0, coordinator.autoCheckCount)
        assertEquals(
            LanPairingUiState.PromptConnect(server = serverB, alreadyPairedOther = true),
            coordinator.uiState.value,
        )

        // Reject PC-B -> ignored; resetIgnoredAndRescan() clears ignored and prompts PC-B again.
        coordinator.rejectPrompt(serverB)
        yield()
        assertEquals(1, store.ignored.size)

        coordinator.resetIgnoredAndRescan()
        yield()
        coordinator.awaitScanForTesting()

        assertEquals(0, store.ignored.size)
        assertEquals(2, discoverCalls.get())
        assertEquals(
            LanPairingUiState.PromptConnect(server = serverB, alreadyPairedOther = true),
            coordinator.uiState.value,
        )
    }

    @Test
    fun stableClientDeviceIdDerivationIsDeterministicAndRejectsEphemeralIds() {
        val id1 = deriveStableClientDeviceId("abcdef0123456789")
        val id2 = deriveStableClientDeviceId("abcdef0123456789")
        val other = deriveStableClientDeviceId("fedcba9876543210")

        assertEquals(32, id1.length)
        assertEquals(id1, id2)
        assertTrue(id1 != other)
        assertTrue(isPersistableClientDeviceId(id1))
        assertTrue(isPersistableClientDeviceId("GVlP1Ygx"))
        assertFalse(isPersistableClientDeviceId("ephemeral"))
        assertFalse(isPersistableClientDeviceId("ephemeral-GVlP1Ygx"))
        assertFalse(isPersistableClientDeviceId(""))
    }
}
