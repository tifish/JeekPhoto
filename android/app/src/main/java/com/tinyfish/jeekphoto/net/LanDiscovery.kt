package com.tinyfish.jeekphoto.net

import com.jeektools.sync.LanDiscovery as SharedLanDiscovery
import java.net.InetAddress
import java.util.Locale
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

/** A JeekPhoto desktop server discovered on the local network before pairing. */
data class DiscoveredLanServer(
    val serverId: String,
    val name: String,
    val fingerprint: String,
    val port: Int,
    val hosts: List<String>,
) {
    val stableKey: String
        get() = serverId.trim().ifEmpty { fingerprint.trim().uppercase(Locale.ROOT) }
}

/**
 * JeekPhoto wrapper around the shared `com.jeektools.sync.LanDiscovery` UDP probe/discover helper.
 */
object LanDiscovery {
    const val DEFAULT_PORT = SharedLanDiscovery.DEFAULT_PORT
    const val MULTICAST_ADDRESS = SharedLanDiscovery.MULTICAST_ADDRESS
    const val SERVICE_NAME = "jeekphoto"

    suspend fun discoverLanHosts(
        fingerprint: String,
        timeoutMs: Int = 800,
        discoveryPort: Int = DEFAULT_PORT,
        targetAddress: InetAddress? = null,
    ): List<String> = withContext(Dispatchers.IO) {
        SharedLanDiscovery.probeLanEndpoints(
            service = SERVICE_NAME,
            fingerprint = fingerprint,
            timeoutMs = timeoutMs,
            discoveryPort = discoveryPort,
            targetAddress = targetAddress,
        ).map { it.toHostPort() }.filter { isLanHost(it) }
    }

    suspend fun discoverLanServers(
        timeoutMs: Int = 1000,
        discoveryPort: Int = DEFAULT_PORT,
        targetAddress: InetAddress? = null,
    ): List<DiscoveredLanServer> = withContext(Dispatchers.IO) {
        SharedLanDiscovery.discoverLanServers(
            service = SERVICE_NAME,
            timeoutMs = timeoutMs,
            discoveryPort = discoveryPort,
            targetAddress = targetAddress,
            defaultName = "JeekPhoto 电脑",
        ).mapNotNull { server ->
            val hosts = orderPairingHosts(server.hosts.filter { isLanHost(it) })
            if (hosts.isEmpty()) null
            else DiscoveredLanServer(
                serverId = server.serverId,
                name = server.name,
                fingerprint = server.fingerprint,
                port = server.port,
                hosts = hosts,
            )
        }
    }
}
