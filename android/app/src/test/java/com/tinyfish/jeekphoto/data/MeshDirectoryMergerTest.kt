package com.tinyfish.jeekphoto.data

import com.tinyfish.jeekphoto.api.models.MeshPeerDto
import com.tinyfish.jeekphoto.api.models.MeshRevocationDto
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class MeshDirectoryMergerTest {
    private val pinA = "a".repeat(64)
    private val pinB = "b".repeat(64)
    private val pinC = "c".repeat(64)
    private val forgedPin = "f".repeat(64)
    private val meshId1 = "1".repeat(32)
    private val meshId2 = "2".repeat(32)
    private val meshKey2 = "e".repeat(64)

    @Test
    fun `auto merges all mesh desktop servers with default syncEnabled false for discovered peers`() {
        val now = System.currentTimeMillis()
        val result = MeshDirectoryMerger.merge(
            localDeviceId = "phone-1",
            activeServerDeviceId = "pc-a",
            activeServerFingerprint = pinA,
            existingServers = emptyList(),
            existingRevoked = emptyMap(),
            meshId = meshId1,
            meshKey = null,
            remoteDirectory = listOf(
                MeshPeerDto(
                    deviceId = "pc-a",
                    name = "PC-A",
                    platform = "windows",
                    role = "server",
                    fingerprint = pinA,
                    lanHosts = listOf("192.168.1.10:52443"),
                    publicHost = "a.example.com:52443",
                    updatedAtMs = now,
                ),
                MeshPeerDto(
                    deviceId = "pc-b",
                    name = "PC-B",
                    platform = "windows",
                    role = "server",
                    fingerprint = pinB,
                    lanHosts = listOf("192.168.1.20:52443"),
                    publicHost = null,
                    updatedAtMs = now,
                    introducedBy = "PC-A",
                ),
                // Non-server client entry must not appear in phone's desktop server list.
                MeshPeerDto(
                    deviceId = "phone-other",
                    name = "OtherPhone",
                    platform = "android",
                    role = "phone",
                    fingerprint = "",
                    lanHosts = emptyList(),
                    publicHost = null,
                    updatedAtMs = now,
                ),
            ),
            remoteRevoked = emptyList(),
            introducerName = "PC-A",
            directServerDeviceId = "pc-a",
        )

        assertEquals(2, result.servers.size)
        val serverA = result.servers.first { it.deviceId == "pc-a" }
        val serverB = result.servers.first { it.deviceId == "pc-b" }
        assertEquals("direct", serverA.source)
        assertTrue(serverA.syncEnabled)
        assertEquals("mesh", serverB.source)
        assertFalse(serverB.syncEnabled)
        assertEquals(pinB.uppercase(), serverB.fingerprint)
        assertEquals(listOf("192.168.1.20:52443"), serverB.lanHosts)
        assertFalse(result.localDeviceRevoked)
        assertFalse(result.activeServerRevoked)
    }

    @Test
    fun `rejects empty malformed fingerprints invalid hosts and pin hijacking`() {
        val now = System.currentTimeMillis()
        val existing = listOf(
            MeshServerEntry(
                deviceId = "pc-a",
                name = "PC-A",
                fingerprint = pinA.uppercase(),
                lanHosts = listOf("192.168.1.10:52443"),
                source = "direct",
                syncEnabled = true,
                updatedAtMs = now - 5_000L,
            ),
        )

        val result = MeshDirectoryMerger.merge(
            localDeviceId = "phone-1",
            activeServerDeviceId = "pc-a",
            activeServerFingerprint = pinA,
            existingServers = existing,
            existingRevoked = emptyMap(),
            meshId = "bad-mesh-id",
            meshKey = "bad-mesh-key",
            remoteDirectory = listOf(
                // Empty fingerprint
                MeshPeerDto(deviceId = "bad-empty", name = "Bad1", platform = "windows", role = "server", fingerprint = "", lanHosts = listOf("192.168.1.30:52443"), publicHost = null, updatedAtMs = now),
                // Malformed fingerprint
                MeshPeerDto(deviceId = "bad-hex", name = "Bad2", platform = "windows", role = "server", fingerprint = "zzzz", lanHosts = listOf("192.168.1.31:52443"), publicHost = null, updatedAtMs = now),
                // Missing valid host:port
                MeshPeerDto(deviceId = "bad-host", name = "Bad3", platform = "windows", role = "server", fingerprint = pinC, lanHosts = listOf("invalid host"), publicHost = null, updatedAtMs = now),
                // Pin hijacking attempt against existing PC-A with newer timestamp
                MeshPeerDto(deviceId = "pc-a", name = "Hijacked-A", platform = "windows", role = "server", fingerprint = forgedPin, lanHosts = listOf("10.0.0.99:52443"), publicHost = null, updatedAtMs = now + 10_000L),
            ),
            remoteRevoked = emptyList(),
            introducerName = "PC-A",
        )

        assertNull(result.updatedMeshId)
        assertNull(result.updatedMeshKey)
        assertEquals(1, result.servers.size)
        val serverA = result.servers.single()
        assertEquals(pinA.uppercase(), serverA.fingerprint)
        assertEquals("PC-A", serverA.name)
        assertEquals(listOf("192.168.1.10:52443"), serverA.lanHosts)
    }

    @Test
    fun `honors revocation tombstones for remote server active server and local phone`() {
        val now = System.currentTimeMillis()
        val existing = listOf(
            MeshServerEntry("pc-a", "PC-A", pinA.uppercase(), listOf("192.168.1.10:52443"), source = "direct", syncEnabled = true, updatedAtMs = now - 10_000L),
            MeshServerEntry("pc-b", "PC-B", pinB.uppercase(), listOf("192.168.1.20:52443"), source = "mesh", syncEnabled = false, updatedAtMs = now - 10_000L),
        )

        // 1) Revoke PC-B -> removed from list and stale directory entry cannot resurrect it.
        val revokedB = MeshDirectoryMerger.merge(
            localDeviceId = "phone-1",
            activeServerDeviceId = "pc-a",
            activeServerFingerprint = pinA,
            existingServers = existing,
            existingRevoked = emptyMap(),
            meshId = meshId2,
            meshKey = meshKey2,
            remoteDirectory = listOf(
                MeshPeerDto(deviceId = "pc-b", name = "PC-B", platform = "windows", role = "server", fingerprint = pinB, lanHosts = listOf("192.168.1.20:52443"), publicHost = null, updatedAtMs = now - 5_000L),
            ),
            remoteRevoked = listOf(MeshRevocationDto("pc-b", now)),
            introducerName = "PC-A",
        )
        assertEquals(1, revokedB.servers.size)
        assertEquals("pc-a", revokedB.servers.single().deviceId)
        assertTrue(revokedB.revoked.containsKey("pc-b"))
        assertEquals(meshId2, revokedB.updatedMeshId)
        assertEquals(meshKey2, revokedB.updatedMeshKey)
        assertFalse(revokedB.activeServerRevoked)
        assertFalse(revokedB.localDeviceRevoked)

        // 2) Active server PC-A revoked -> flagged so app drops untrusted connection.
        val revokedActive = MeshDirectoryMerger.merge(
            localDeviceId = "phone-1",
            activeServerDeviceId = "pc-a",
            activeServerFingerprint = pinA,
            existingServers = existing,
            existingRevoked = emptyMap(),
            meshId = meshId2,
            meshKey = null,
            remoteDirectory = emptyList(),
            remoteRevoked = listOf(MeshRevocationDto("pc-a", now)),
            introducerName = "PC-B",
        )
        assertTrue(revokedActive.activeServerRevoked)
        assertEquals(listOf("pc-b"), revokedActive.servers.map { it.deviceId })

        // 3) Local phone itself revoked -> localDeviceRevoked is true.
        val revokedPhone = MeshDirectoryMerger.merge(
            localDeviceId = "phone-1",
            activeServerDeviceId = "pc-a",
            activeServerFingerprint = pinA,
            existingServers = existing,
            existingRevoked = emptyMap(),
            meshId = meshId2,
            meshKey = null,
            remoteDirectory = emptyList(),
            remoteRevoked = listOf(MeshRevocationDto("phone-1", now)),
            introducerName = "PC-A",
        )
        assertTrue(revokedPhone.localDeviceRevoked)
    }

    @Test
    fun `preserves user enabled sync toggle across idempotent refreshes and updates newer host info`() {
        val now = System.currentTimeMillis()
        val existing = listOf(
            MeshServerEntry("pc-b", "PC-B", pinB.uppercase(), listOf("192.168.1.20:52443"), source = "mesh", syncEnabled = true, updatedAtMs = now - 5_000L),
        )

        val updated = MeshDirectoryMerger.merge(
            localDeviceId = "phone-1",
            activeServerDeviceId = "pc-a",
            activeServerFingerprint = pinA,
            existingServers = existing,
            existingRevoked = emptyMap(),
            meshId = meshId1,
            meshKey = null,
            remoteDirectory = listOf(
                MeshPeerDto(deviceId = "pc-b", name = "PC-B-Home", platform = "windows", role = "server", fingerprint = pinB, lanHosts = listOf("192.168.1.99:52443"), publicHost = "home.example.com:52443", updatedAtMs = now),
            ),
            remoteRevoked = emptyList(),
            introducerName = "PC-A",
        )

        val serverB = updated.servers.single()
        assertEquals("PC-B-Home", serverB.name)
        assertEquals(listOf("192.168.1.99:52443"), serverB.lanHosts)
        assertEquals("home.example.com:52443", serverB.publicHost)
        assertTrue("User-enabled sync toggle must be preserved", serverB.syncEnabled)
    }
}
