package com.tinyfish.jeekphoto.net

import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketTimeoutException
import java.util.Locale
import java.util.UUID
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject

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
        val payload = JSONObject()
            .put("type", "probe")
            .put("service", SERVICE_NAME)
            .put("fpPrefix", fpPrefix)
            .put("nonce", nonce)
            .toString()
            .toByteArray(Charsets.UTF_8)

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
                    val obj = runCatching { JSONObject(text) }.getOrNull() ?: continue
                    if (!obj.optString("type").equals("reply", ignoreCase = true)) continue
                    if (!obj.optString("service").equals(SERVICE_NAME, ignoreCase = true)) continue
                    if (obj.optString("nonce") != nonce) continue
                    val replyFp = obj.optString("fp").trim().lowercase(Locale.ROOT)
                    if (replyFp.isNotEmpty() && !replyFp.startsWith(fpPrefix)) continue

                    val port = obj.optInt("port", 0)
                    val senderIp = packet.address?.hostAddress
                    if (port in 1..65535 && !senderIp.isNullOrBlank()) {
                        found += "$senderIp:$port"
                    }
                    val hostsArray = obj.optJSONArray("hosts")
                    if (hostsArray != null) {
                        for (i in 0 until hostsArray.length()) {
                            val h = hostsArray.optString(i).trim()
                            if (h.isNotEmpty() && isLanHost(h)) found += h
                        }
                    }
                    if (found.isNotEmpty()) break
                }

                found.toList()
            }
        }.getOrDefault(emptyList())
    }
}
