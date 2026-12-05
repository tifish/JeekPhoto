package com.tinyfish.jeekphoto.data

import java.io.File
import java.nio.file.Files
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class WifiSyncPolicyTest {
    @Test
    fun normalizeWifiSsidStripsQuotesAndRejectsPlaceholders() {
        assertEquals("Home_5G", normalizeWifiSsid("\"Home_5G\""))
        assertEquals("Office WiFi", normalizeWifiSsid("  \"Office WiFi\"  "))
        assertNull(normalizeWifiSsid(""))
        assertNull(normalizeWifiSsid("   "))
        assertNull(normalizeWifiSsid("\"<unknown ssid>\""))
        assertNull(normalizeWifiSsid("<unknown ssid>"))
        assertNull(normalizeWifiSsid("0x"))
    }

    @Test
    fun excludedWifiListDeduplicatesCaseInsensitively() {
        val list = normalizeWifiSsidList(listOf("Office_5G", "\"office_5g\"", "  CafeWiFi ", "<unknown ssid>", "CAFEWIFI"))
        assertEquals(listOf("Office_5G", "CafeWiFi"), list)
        assertTrue(isWifiSsidExcluded("office_5g", list))
        assertTrue(isWifiSsidExcluded("\"Office_5G\"", list))
        assertFalse(isWifiSsidExcluded("Home_5G", list))
        assertFalse(isWifiSsidExcluded("<unknown ssid>", list))
    }

    @Test
    fun evaluateSyncNetworkPolicyBlocksExcludedWifiEvenWhenWifiOnlyIsFalse() {
        val excluded = listOf("OfficeWiFi", "PhoneHotspot")

        // Excluded Wi-Fi blocked even when wifiOnly is false
        assertEquals(
            SyncNetworkBlock.ExcludedWifi("OfficeWiFi"),
            evaluateSyncNetworkPolicy(
                wifiOnly = false,
                allowMeteredOnce = false,
                isUnmetered = true,
                isOnWifi = true,
                currentWifiSsid = "\"OfficeWiFi\"",
                excludedWifiSsids = excluded,
            ),
        )

        // Excluded Wi-Fi blocked when wifiOnly is true
        assertEquals(
            SyncNetworkBlock.ExcludedWifi("officewifi"),
            evaluateSyncNetworkPolicy(
                wifiOnly = true,
                allowMeteredOnce = false,
                isUnmetered = true,
                isOnWifi = true,
                currentWifiSsid = "officewifi",
                excludedWifiSsids = excluded,
            ),
        )

        // Allowed Wi-Fi proceeds normally
        assertEquals(
            SyncNetworkBlock.None,
            evaluateSyncNetworkPolicy(
                wifiOnly = true,
                allowMeteredOnce = false,
                isUnmetered = true,
                isOnWifi = true,
                currentWifiSsid = "Home_5G",
                excludedWifiSsids = excluded,
            ),
        )

        // One-time manual override bypasses excluded Wi-Fi
        assertEquals(
            SyncNetworkBlock.None,
            evaluateSyncNetworkPolicy(
                wifiOnly = true,
                allowMeteredOnce = true,
                isUnmetered = true,
                isOnWifi = true,
                currentWifiSsid = "OfficeWiFi",
                excludedWifiSsids = excluded,
            ),
        )

        // Metered cellular waits when wifiOnly is true, allowed when wifiOnly is false
        assertEquals(
            SyncNetworkBlock.WaitingWifi,
            evaluateSyncNetworkPolicy(
                wifiOnly = true,
                allowMeteredOnce = false,
                isUnmetered = false,
                isOnWifi = false,
                currentWifiSsid = null,
                excludedWifiSsids = excluded,
            ),
        )
        assertEquals(
            SyncNetworkBlock.None,
            evaluateSyncNetworkPolicy(
                wifiOnly = false,
                allowMeteredOnce = false,
                isUnmetered = false,
                isOnWifi = false,
                currentWifiSsid = null,
                excludedWifiSsids = excluded,
            ),
        )
    }

    @Test
    fun mergeWifiCandidatesOrdersByPriorityAndSignalAndDeduplicates() {
        val merged = mergeWifiCandidates(
            listOf(
                WifiCandidate("OldCafe", WifiCandidateSource.KNOWN),
                WifiCandidate("Office_5G", WifiCandidateSource.NEARBY, signalLevel = -70),
                WifiCandidate("office_5g", WifiCandidateSource.NEARBY, signalLevel = -45),
                WifiCandidate("Home_5G", WifiCandidateSource.KNOWN),
                WifiCandidate("\"Home_5G\"", WifiCandidateSource.CURRENT, signalLevel = Int.MAX_VALUE),
                WifiCandidate("SavedHotspot", WifiCandidateSource.SAVED),
                WifiCandidate("StrongNearby", WifiCandidateSource.NEARBY, signalLevel = -38),
                WifiCandidate("<unknown ssid>", WifiCandidateSource.NEARBY, signalLevel = -10),
            ),
        )

        assertEquals(
            listOf("Home_5G", "StrongNearby", "office_5g", "SavedHotspot", "OldCafe"),
            merged.map { it.ssid },
        )
        assertEquals(WifiCandidateSource.CURRENT, merged[0].source)
        assertEquals(WifiCandidateSource.NEARBY, merged[1].source)
        assertEquals(-45, merged[2].signalLevel)
        assertEquals(WifiCandidateSource.SAVED, merged[3].source)
        assertEquals(WifiCandidateSource.KNOWN, merged[4].source)
    }

    @Test
    fun storeTracksAndClearsBlockedWifiSsid() {
        val dir = Files.createTempDirectory("photo-sync-wifi-").toFile()
        try {
            val store = PhotoSyncStore(
                storageFile = File(dir, "state.json"),
                scheduleOneTime = { _, _, _, _ -> },
                scheduleWatch = { _, _ -> },
                cancelWork = {},
            )

            store.markWaitingWifi(blockedWifiSsid = "\"OfficeWiFi\"")
            assertEquals(SyncRunState.WAITING_WIFI, store.status.value.state)
            assertEquals("OfficeWiFi", store.status.value.blockedWifiSsid)
            assertTrue(store.status.value.hasBanner)

            store.beginRun(null, "同步中")
            assertNull(store.status.value.blockedWifiSsid)
        } finally {
            dir.deleteRecursively()
        }
    }
}
