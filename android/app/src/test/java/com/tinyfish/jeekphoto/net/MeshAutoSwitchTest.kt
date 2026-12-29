package com.tinyfish.jeekphoto.net

import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.data.MeshServerEntry
import com.tinyfish.jeekphoto.data.PairingConfig
import com.tinyfish.jeekphoto.data.PhotoSyncStore
import com.tinyfish.jeekphoto.data.SyncBaselineEntry
import java.io.File
import java.nio.file.Files
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class MeshAutoSwitchTest {
    private val fpHome = "a".repeat(64)
    private val fpOffice = "b".repeat(64)
    private val fpOther = "c".repeat(64)

    @Test
    fun otherMeshPeers_excludesActiveServerAndInvalidEntries() {
        val current = PairingConfig(
            serverName = "FMYPC",
            hosts = listOf("192.168.1.7:52187", "h.198059.xyz:52187"),
            fingerprint = fpHome.uppercase(),
            token = "tok-home",
            deviceId = "GVlP1Ygx",
            serverDeviceId = "srv-home",
        )
        val servers = listOf(
            MeshServerEntry("srv-home", "FMYPC", fpHome, listOf("192.168.1.7:52187"), "h.198059.xyz:52187"),
            MeshServerEntry("srv-office", "FENGMINGYUPC", fpOffice, listOf("10.11.140.182:52443"), ""),
            MeshServerEntry("srv-bad", "Broken", "not-hex", listOf("10.0.0.2:52443"), ""),
            MeshServerEntry("srv-nohost", "NoHost", fpOther, emptyList(), ""),
        )

        val peers = MeshAutoSwitch.otherMeshPeers(current, servers)
        assertEquals(listOf("srv-office"), peers.map { it.deviceId })
    }

    @Test
    fun peerCandidatesForTier_strictlySeparatesLanAndExternalHosts() {
        val office = MeshServerEntry(
            deviceId = "srv-office",
            name = "FENGMINGYUPC",
            fingerprint = fpOffice,
            lanHosts = listOf("10.11.140.182:52443"),
            publicHost = "office.example.com:52443",
        )

        val lan = MeshAutoSwitch.peerCandidatesForTier(
            peer = office,
            tier = PeerFallbackTier.LAN,
            discoveredLanHosts = listOf("10.11.140.182:52443", "10.11.140.199:52443", "ignored.example.com:52443"),
        )
        assertEquals(listOf("10.11.140.182:52443", "10.11.140.199:52443"), lan)

        val ext = MeshAutoSwitch.peerCandidatesForTier(office, PeerFallbackTier.EXTERNAL)
        assertEquals(listOf("office.example.com:52443"), ext)
    }

    @Test
    fun photoSyncStore_scopesBaselinesPerServerAndMigratesLegacyKeyWithoutReset() {
        val tmpDir = Files.createTempDirectory("jeekphoto-sync-scope-").toFile()
        try {
            val file = File(tmpDir, "sync.json")
            val store = PhotoSyncStore(
                storageFile = file,
                scheduleOneTime = { _, _, _, _ -> },
                scheduleWatch = { _, _ -> },
                cancelWork = {},
            )

            // Seed a legacy unscoped baseline for HomePC before auto-switch existed.
            store.ensureDirectoryKey("GVlP1Ygx", SyncCategory.PHOTOS, "HOME_DIR_KEY")
            store.putBaselineEntry(
                "GVlP1Ygx",
                SyncCategory.PHOTOS,
                "HOME_DIR_KEY",
                SyncBaselineEntry("IMG_001.jpg", 1234L, 1000L, 1000L, 1000L),
            )

            val homeConfig = PairingConfig("FMYPC", emptyList(), fpHome, "tok", "GVlP1Ygx", serverDeviceId = "srv-home")
            val officeConfig = PairingConfig("FENGMINGYUPC", emptyList(), fpOffice, "tok2", "GVlP1Ygx", serverDeviceId = "srv-office")
            val homeScope = PhotoSyncStore.scopeKey(homeConfig)
            val officeScope = PhotoSyncStore.scopeKey(officeConfig)

            // First sync with scoped key migrates legacy HomePC baseline with zero reset!
            assertFalse(store.ensureDirectoryKey(homeScope, SyncCategory.PHOTOS, "HOME_DIR_KEY"))
            assertEquals(1, store.baselineCount(homeScope, SyncCategory.PHOTOS))

            // Auto-switching to OfficePC gets its own independent baseline without disturbing HomePC.
            assertFalse(store.ensureDirectoryKey(officeScope, SyncCategory.PHOTOS, "OFFICE_DIR_KEY"))
            store.putBaselineEntry(
                officeScope,
                SyncCategory.PHOTOS,
                "OFFICE_DIR_KEY",
                SyncBaselineEntry("IMG_002.jpg", 2345L, 2000L, 2000L, 2000L),
            )

            // Switching back to HomePC preserves HomePC's original baseline untouched!
            assertFalse(store.ensureDirectoryKey(homeScope, SyncCategory.PHOTOS, "HOME_DIR_KEY"))
            assertTrue(store.getBaseline(homeScope, SyncCategory.PHOTOS).entries.values.any { it.fileName == "IMG_001.jpg" })
            assertTrue(store.getBaseline(officeScope, SyncCategory.PHOTOS).entries.values.any { it.fileName == "IMG_002.jpg" })
        } finally {
            tmpDir.deleteRecursively()
        }
    }
}
