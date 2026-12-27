package com.tinyfish.jeekphoto.net

import java.util.concurrent.atomic.AtomicInteger
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test

class HostSelectionTest {
    @Test
    fun classifiesLanAndExternalHostsWithoutDnsLookup() {
        assertTrue(isLanHost("192.168.10.2:52187"))
        assertTrue(isLanHost("10.0.2.2:52187"))
        assertTrue(isLanHost("172.16.5.9:52187"))
        assertTrue(isLanHost("172.31.255.1:52187"))
        assertTrue(isLanHost("127.0.0.1:52187"))
        assertTrue(isLanHost("100.64.0.1:52187"))
        assertTrue(isLanHost("localhost:52187"))
        assertTrue(isLanHost("homepc.local:52187"))
        assertTrue(isLanHost("[::1]:52187"))
        assertTrue(isLanHost("[fe80::1]:52187"))
        assertTrue(isLanHost("[fd00::1234]:52187"))

        assertFalse(isLanHost("h.198059.xyz:52187"))
        assertFalse(isLanHost("172.32.0.1:52187"))
        assertFalse(isLanHost("203.0.113.10:52187"))
        assertFalse(isLanHost("100.128.0.1:52187"))
        assertFalse(isLanHost(""))
    }

    @Test
    fun ordersPairingHostsWithLanFirst() {
        val ordered = orderPairingHosts(listOf("h.198059.xyz:52187", "192.168.10.2:52187", "10.0.0.5:52187", "192.168.10.2:52187"))
        assertEquals(listOf("192.168.10.2:52187", "10.0.0.5:52187", "h.198059.xyz:52187"), ordered)
    }

    @Test
    fun prefersLanWithoutEverContactingExternalHostEvenWhenLastHostWasExternal() = runBlocking {
        val candidates = partitionCandidateHosts(
            advertisedLanHosts = listOf("192.168.10.2:52187"),
            advertisedPublicHost = "h.198059.xyz:52187",
            pairedHosts = listOf("h.198059.xyz:52187", "192.168.10.2:52187"),
            manualHost = "manual.example.com:52187",
            lastHost = "h.198059.xyz:52187", // Used external while away on cellular!
        )
        assertEquals(listOf("192.168.10.2:52187"), candidates.lanHosts)
        assertEquals(listOf("h.198059.xyz:52187", "manual.example.com:52187"), candidates.externalHosts)

        val externalProbes = AtomicInteger(0)
        val winner = selectHostTwoStage(
            candidates = candidates,
            preferLan = true,
            probeLan = { host -> ProbeResult(host, isLan = true) },
            probeExternal = { host ->
                externalProbes.incrementAndGet()
                ProbeResult(host, isLan = false)
            },
        )
        assertNotNull(winner)
        assertEquals("192.168.10.2:52187", winner!!.host)
        assertTrue(winner.isLan)
        assertEquals("External host must never be probed when LAN answers", 0, externalProbes.get())
    }

    @Test
    fun fallsBackToExternalWhenLanUnreachableAndSwitchesIfServerAdvertisesNewLanIp() = runBlocking {
        val candidates = partitionCandidateHosts(
            advertisedLanHosts = listOf("192.168.10.2:52187"), // Stale DHCP IP
            advertisedPublicHost = "h.198059.xyz:52187",
            pairedHosts = emptyList(),
            manualHost = "",
            lastHost = null,
        )

        val winner = selectHostTwoStage(
            candidates = candidates,
            preferLan = true,
            probeLan = { host ->
                if (host == "192.168.10.99:52187") ProbeResult(host, isLan = true) else null
            },
            probeExternal = { host ->
                ProbeResult(
                    host = host,
                    isLan = false,
                    advertisedLanHosts = listOf("192.168.10.99:52187"),
                    advertisedPublicHost = "h.198059.xyz:52187",
                )
            },
        )
        assertNotNull(winner)
        assertEquals("192.168.10.99:52187", winner!!.host)
        assertTrue(winner.isLan)
    }

    @Test
    fun usesExternalFirstOnPureCellularWithoutWaitingForLan() = runBlocking {
        val candidates = partitionCandidateHosts(
            advertisedLanHosts = listOf("192.168.10.2:52187"),
            advertisedPublicHost = "h.198059.xyz:52187",
            pairedHosts = emptyList(),
            manualHost = "",
            lastHost = "192.168.10.2:52187",
        )
        val lanProbes = AtomicInteger(0)
        val winner = selectHostTwoStage(
            candidates = candidates,
            preferLan = false,
            probeLan = { host ->
                lanProbes.incrementAndGet()
                ProbeResult(host, isLan = true)
            },
            probeExternal = { host -> ProbeResult(host, isLan = false) },
        )
        assertNotNull(winner)
        assertEquals("h.198059.xyz:52187", winner!!.host)
        assertFalse(winner.isLan)
        assertEquals(0, lanProbes.get())
    }

    @Test
    fun recoversNewLanIpViaUdpDiscoveryBeforeFallingBackToExternal() = runBlocking {
        val candidates = partitionCandidateHosts(
            advertisedLanHosts = listOf("192.168.10.2:52187"), // Old DHCP IP
            advertisedPublicHost = "h.198059.xyz:52187",
            pairedHosts = emptyList(),
            manualHost = "",
            lastHost = null,
        )
        val externalProbes = AtomicInteger(0)
        val winner = selectHostTwoStage(
            candidates = candidates,
            preferLan = true,
            probeLan = { host ->
                if (host == "192.168.10.77:52187") ProbeResult(host, isLan = true) else null
            },
            probeExternal = { host ->
                externalProbes.incrementAndGet()
                ProbeResult(host, isLan = false)
            },
            discoverLanHosts = { listOf("192.168.10.77:52187") },
        )
        assertNotNull(winner)
        assertEquals("192.168.10.77:52187", winner!!.host)
        assertTrue(winner.isLan)
        assertEquals("External host must not be contacted when UDP discovery finds PC on LAN", 0, externalProbes.get())
    }

    @Test
    fun checksLocalNetworkPermissionOnApi37RegardlessOfTargetSdk() {
        assertFalse(isLocalNetworkPermissionRequired(sdkInt = 36))
        assertTrue(hasLocalNetworkPermission(sdkInt = 36, granted = false))

        assertTrue(isLocalNetworkPermissionRequired(sdkInt = 37))
        assertFalse(hasLocalNetworkPermission(sdkInt = 37, granted = false))
        assertTrue(hasLocalNetworkPermission(sdkInt = 37, granted = true))
    }

    @Test
    fun restartsEventStreamWhenActiveHostSwitchesFromExternalToLan() {
        val conn = Any()
        assertFalse(
            shouldRestartEventStream(
                activeConnection = conn,
                activeHost = "192.168.1.7:52187",
                targetConnection = conn,
                targetHost = "192.168.1.7:52187",
                isJobActive = true,
            ),
        )
        assertTrue(
            shouldRestartEventStream(
                activeConnection = conn,
                activeHost = "h.198059.xyz:52187",
                targetConnection = conn,
                targetHost = "192.168.1.7:52187",
                isJobActive = true,
            ),
        )
        assertTrue(
            shouldRestartEventStream(
                activeConnection = conn,
                activeHost = "192.168.1.7:52187",
                targetConnection = Any(),
                targetHost = "192.168.1.7:52187",
                isJobActive = true,
            ),
        )
        assertTrue(
            shouldRestartEventStream(
                activeConnection = conn,
                activeHost = "192.168.1.7:52187",
                targetConnection = conn,
                targetHost = "192.168.1.7:52187",
                isJobActive = false,
            ),
        )
    }
}
