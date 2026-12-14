package com.tinyfish.jeekphoto.net

import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.SocketTimeoutException
import java.util.Locale
import java.util.UUID
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put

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
 * On-demand UDP LAN auto-discovery matching `JeekTools.Sync.LanDiscoveryBeacon`.
 * Only runs when cached LAN hosts fail on Wi-Fi (e.g. after PC's DHCP IP changes) so there is zero
 * idle broadcast traffic. The probe carries the paired server's certificate fingerprint prefix, and
 * returned candidates are still verified via TLS certificate pinning before connecting.
 */
object LanDiscovery {
    const val DEFAULT_PORT = 47821
    const val MULTICAST_ADDRESS = "239.255.74.75"
    const val SERVICE_NAME = "jeekphoto"

    suspend fun discoverLanHosts(
        fingerprint: String,
        timeoutMs: Int = 800,
        discoveryPort: Int = DEFAULT_PORT,
        targetAddress: InetAddress? = null,
    ): List<String> = withContext(Dispatchers.IO) {
        val fpPrefix = fingerprint.trim().lowercase(Locale.ROOT).take(16)
        if (fpPrefix.length < 8) return@withContext emptyList()

        val nonce = UUID.randomUUID().toString().replace("-", "").take(12)
        val payload = buildJsonObject {
            put("type", "probe")
            put("service", SERVICE_NAME)
            put("fpPrefix", fpPrefix)
            put("nonce", nonce)
        }.toString().toByteArray(Charsets.UTF_8)

        runCatching {
            DatagramSocket(null).use { socket ->
                socket.reuseAddress = true
                socket.broadcast = true
                socket.bind(InetSocketAddress(0))

                if (targetAddress != null) {
                    socket.send(DatagramPacket(payload, payload.size, targetAddress, discoveryPort))
                } else {
                    runCatching {
                        socket.send(DatagramPacket(payload, payload.size, InetAddress.getByName("255.255.255.255"), discoveryPort))
                    }
                    runCatching {
                        socket.send(DatagramPacket(payload, payload.size, InetAddress.getByName(MULTICAST_ADDRESS), discoveryPort))
                    }
                }

                val deadline = System.currentTimeMillis() + timeoutMs
                val buffer = ByteArray(2048)
                val found = LinkedHashSet<String>()

                while (true) {
                    val remaining = (deadline - System.currentTimeMillis()).toInt()
                    if (remaining <= 0) break
                    socket.soTimeout = remaining
                    val packet = DatagramPacket(buffer, buffer.size)
                    try {
                        socket.receive(packet)
                    } catch (_: SocketTimeoutException) {
                        break
                    }

                    val text = String(packet.data, packet.offset, packet.length, Charsets.UTF_8)
                    val obj = runCatching { Json.parseToJsonElement(text).jsonObject }.getOrNull() ?: continue
                    if (!obj.str("type").equals("reply", ignoreCase = true)) continue
                    if (!obj.str("service").equals(SERVICE_NAME, ignoreCase = true)) continue
                    if (obj.str("nonce") != nonce) continue
                    val replyFp = obj.str("fp").trim().lowercase(Locale.ROOT)
                    if (replyFp.isNotEmpty() && !replyFp.startsWith(fpPrefix)) continue

                    val port = obj.intVal("port", 0)
                    val senderIp = packet.address?.hostAddress
                    if (port in 1..65535 && !senderIp.isNullOrBlank()) {
                        found += "$senderIp:$port"
                    }
                    val hostsArray = obj["hosts"] as? JsonArray
                    if (hostsArray != null) {
                        for (elem in hostsArray) {
                            val h = (elem as? JsonPrimitive)?.contentOrNull?.trim().orEmpty()
                            if (h.isNotEmpty() && isLanHost(h)) found += h
                        }
                    }
                    if (found.isNotEmpty()) break
                }

                found.toList()
            }
        }.getOrDefault(emptyList())
    }

    /**
     * Discovers unpaired JeekPhoto desktop servers listening on the local network via UDP
     * broadcast/multicast (or a specific [targetAddress] for testing).
     */
    suspend fun discoverLanServers(
        timeoutMs: Int = 1000,
        discoveryPort: Int = DEFAULT_PORT,
        targetAddress: InetAddress? = null,
    ): List<DiscoveredLanServer> = withContext(Dispatchers.IO) {
        val nonce = UUID.randomUUID().toString().replace("-", "").take(12)
        val payload = buildJsonObject {
            put("type", "discover")
            put("service", SERVICE_NAME)
            put("nonce", nonce)
        }.toString().toByteArray(Charsets.UTF_8)

        runCatching {
            DatagramSocket(null).use { socket ->
                socket.reuseAddress = true
                socket.broadcast = true
                socket.bind(InetSocketAddress(0))

                if (targetAddress != null) {
                    socket.send(DatagramPacket(payload, payload.size, targetAddress, discoveryPort))
                } else {
                    val targets = LinkedHashSet<InetAddress>()
                    runCatching {
                        val interfaces = NetworkInterface.getNetworkInterfaces()
                        while (interfaces != null && interfaces.hasMoreElements()) {
                            val nif = interfaces.nextElement()
                            if (!nif.isUp || nif.isLoopback) continue
                            for (ia in nif.interfaceAddresses) {
                                val addr = ia.address
                                val broadcast = ia.broadcast
                                if (addr is Inet4Address && broadcast != null) {
                                    targets += broadcast
                                }
                            }
                        }
                    }
                    runCatching { targets += InetAddress.getByName("255.255.255.255") }
                    runCatching { targets += InetAddress.getByName(MULTICAST_ADDRESS) }
                    for (dest in targets) {
                        runCatching {
                            socket.send(DatagramPacket(payload, payload.size, dest, discoveryPort))
                        }
                    }
                }

                val deadline = System.currentTimeMillis() + timeoutMs
                val buffer = ByteArray(2048)
                val servers = LinkedHashMap<String, DiscoveredLanServer>()

                while (true) {
                    val remaining = (deadline - System.currentTimeMillis()).toInt()
                    if (remaining <= 0) break
                    socket.soTimeout = remaining
                    val packet = DatagramPacket(buffer, buffer.size)
                    try {
                        socket.receive(packet)
                    } catch (_: SocketTimeoutException) {
                        break
                    }

                    val text = String(packet.data, packet.offset, packet.length, Charsets.UTF_8)
                    val obj = runCatching { Json.parseToJsonElement(text).jsonObject }.getOrNull() ?: continue
                    if (!obj.str("type").equals("discover_reply", ignoreCase = true)) continue
                    if (!obj.str("service").equals(SERVICE_NAME, ignoreCase = true)) continue
                    if (obj.str("nonce") != nonce) continue

                    val fp = obj.str("fp").trim().uppercase(Locale.ROOT)
                    val port = obj.intVal("port", 0)
                    if (fp.length != 64 || !fp.all { it in '0'..'9' || it in 'A'..'F' } || port !in 1..65535) {
                        continue
                    }

                    val serverId = obj.str("serverId").trim()
                    val name = obj.str("name").trim().ifEmpty { "JeekPhoto 电脑" }
                    val candidateHosts = LinkedHashSet<String>()
                    val senderIp = packet.address?.hostAddress
                    if (!senderIp.isNullOrBlank()) {
                        candidateHosts += "$senderIp:$port"
                    }
                    val hostsArray = obj["hosts"] as? JsonArray
                    if (hostsArray != null) {
                        for (elem in hostsArray) {
                            val h = (elem as? JsonPrimitive)?.contentOrNull?.trim().orEmpty()
                            if (h.isNotEmpty() && isLanHost(h)) candidateHosts += h
                        }
                    }
                    if (candidateHosts.isEmpty()) continue

                    val server = DiscoveredLanServer(
                        serverId = serverId,
                        name = name,
                        fingerprint = fp,
                        port = port,
                        hosts = orderPairingHosts(candidateHosts.toList()),
                    )
                    servers[server.stableKey] = server
                    if (targetAddress != null) break
                }

                servers.values.sortedBy { it.name.lowercase(Locale.ROOT) }
            }
        }.getOrDefault(emptyList())
    }

    private fun JsonObject.str(key: String): String =
        (this[key] as? JsonPrimitive)?.contentOrNull.orEmpty()

    private fun JsonObject.intVal(key: String, default: Int): Int =
        (this[key] as? JsonPrimitive)?.intOrNull ?: default
}
