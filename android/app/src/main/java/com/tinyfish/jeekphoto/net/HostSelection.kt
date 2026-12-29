package com.tinyfish.jeekphoto.net

import java.util.Locale
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.selects.select
import kotlinx.coroutines.withTimeoutOrNull

data class HostCandidates(
    val lanHosts: List<String>,
    val externalHosts: List<String>,
)

data class ProbeResult(
    val host: String,
    val isLan: Boolean,
    val advertisedLanHosts: List<String> = emptyList(),
    val advertisedPublicHost: String? = null,
    val photoRootConfigured: Boolean = true,
)

/**
 * Pure (non-DNS-blocking) check for whether a "host:port" string refers to a local/LAN/loopback
 * address rather than a public WAN domain or IP.
 */
fun isLanHost(hostPort: String): Boolean {
    val host = extractHostPart(hostPort.trim()).lowercase(Locale.ROOT)
    if (host.isEmpty()) return false
    if (host == "localhost" || host.endsWith(".local")) return true

    // IPv4 literal check without triggering DNS lookup.
    parseIpv4(host)?.let { (a, b, _, _) ->
        return a == 10 ||
            a == 127 ||
            (a == 172 && b in 16..31) ||
            (a == 192 && b == 168) ||
            (a == 169 && b == 254) ||
            (a == 100 && b in 64..127)
    }

    // IPv6 literal check (loopback ::1, link-local fe80::/10, unique local fc00::/7).
    if (':' in host) {
        val normalized = host.substringBefore('%')
        if (normalized == "::1" || normalized == "0:0:0:0:0:0:0:1") return true
        val firstHextet = normalized.substringBefore(':').toIntOrNull(16) ?: return false
        return (firstHextet and 0xFFC0) == 0xFE80 || (firstHextet and 0xFE00) == 0xFC00
    }

    return false
}

private fun extractHostPart(hostPort: String): String {
    if (hostPort.isEmpty()) return ""
    if (hostPort.startsWith('[')) {
        val end = hostPort.indexOf(']')
        return if (end > 1) hostPort.substring(1, end) else ""
    }
    val firstColon = hostPort.indexOf(':')
    val lastColon = hostPort.lastIndexOf(':')
    return if (firstColon > 0 && firstColon == lastColon) hostPort.substring(0, firstColon) else hostPort
}

private fun parseIpv4(host: String): IntArray? {
    val parts = host.split('.')
    if (parts.size != 4) return null
    val octets = IntArray(4)
    for (i in 0 until 4) {
        val part = parts[i]
        if (part.isEmpty() || part.length > 3 || !part.all(Char::isDigit)) return null
        val value = part.toIntOrNull() ?: return null
        if (value !in 0..255) return null
        octets[i] = value
    }
    return octets
}

/** Places LAN hosts before external hosts (case-insensitive distinct) for initial pairing. */
fun orderPairingHosts(hosts: List<String>): List<String> {
    val lan = ArrayList<String>()
    val external = ArrayList<String>()
    val seen = HashSet<String>()
    for (raw in hosts) {
        val trimmed = raw.trim()
        if (trimmed.isEmpty()) continue
        if (!seen.add(trimmed.lowercase(Locale.ROOT))) continue
        if (isLanHost(trimmed)) lan += trimmed else external += trimmed
    }
    return lan + external
}

/**
 * Splits all known addresses into distinct LAN and external candidate lists.
 * [lastHost] only moves to the front of its own group (LAN or external) so an external lastHost
 * from cellular never preempts LAN addresses when back on Wi-Fi.
 */
fun partitionCandidateHosts(
    advertisedLanHosts: List<String>,
    advertisedPublicHost: String,
    pairedHosts: List<String>,
    manualHost: String,
    lastHost: String?,
): HostCandidates {
    val explicitLanKeys = advertisedLanHosts
        .map { it.trim().lowercase(Locale.ROOT) }
        .filter { it.isNotEmpty() }
        .toHashSet()

    val lan = ArrayList<String>()
    val lanSeen = HashSet<String>()
    val external = ArrayList<String>()
    val externalSeen = HashSet<String>()

    fun classify(raw: String?): Boolean {
        val trimmed = raw?.trim().orEmpty()
        if (trimmed.isEmpty()) return false
        return trimmed.lowercase(Locale.ROOT) in explicitLanKeys || isLanHost(trimmed)
    }

    fun add(raw: String?) {
        val trimmed = raw?.trim().orEmpty()
        if (trimmed.isEmpty()) return
        val key = trimmed.lowercase(Locale.ROOT)
        if (classify(trimmed)) {
            if (lanSeen.add(key)) lan += trimmed
        } else {
            if (externalSeen.add(key)) external += trimmed
        }
    }

    val lastTrimmed = lastHost?.trim().takeIf { !it.isNullOrEmpty() }
    if (lastTrimmed != null && classify(lastTrimmed)) add(lastTrimmed)
    advertisedLanHosts.forEach(::add)
    pairedHosts.filter(::classify).forEach(::add)
    if (classify(manualHost)) add(manualHost)

    if (lastTrimmed != null && !classify(lastTrimmed)) add(lastTrimmed)
    add(advertisedPublicHost)
    pairedHosts.filterNot(::classify).forEach(::add)
    if (!classify(manualHost)) add(manualHost)

    return HostCandidates(lan, external)
}

/**
 * Two-stage host selection:
 * - When [preferLan] is true (Wi-Fi / Ethernet / VPN), Stage 1 probes ONLY LAN addresses so a phone
 *   on the same LAN connects directly without ever sending a request to the external address.
 *   Only if no LAN address answers does Stage 2 fall back to external addresses. If Stage 2 learns
 *   a new LAN address from the server's status response (e.g. after a DHCP IP change), it probes
 *   that newly discovered LAN address right away and switches if reachable.
 * - When [preferLan] is false (pure cellular), external addresses are probed first.
 */
internal suspend fun selectCurrentServerLan(
    candidates: HostCandidates,
    lanTimeoutMs: Long = 2_000L,
    probeLan: suspend (String) -> ProbeResult?,
    discoverLanHosts: (suspend () -> List<String>)? = null,
): Pair<ProbeResult?, Set<String>> {
    val triedLanKeys = candidates.lanHosts.mapTo(HashSet()) { it.lowercase(Locale.ROOT) }
    val lanWinner = raceHosts(candidates.lanHosts, staggerMs = 50L, timeoutMs = lanTimeoutMs, probe = probeLan)
    if (lanWinner != null) return lanWinner to triedLanKeys

    if (discoverLanHosts != null) {
        val udpLan = runCatching { discoverLanHosts() }.getOrDefault(emptyList())
            .map { it.trim() }
            .filter { it.isNotEmpty() && it.lowercase(Locale.ROOT) !in triedLanKeys }
            .distinctBy { it.lowercase(Locale.ROOT) }
        if (udpLan.isNotEmpty()) {
            triedLanKeys.addAll(udpLan.map { it.lowercase(Locale.ROOT) })
            val discoveredWinner = raceHosts(udpLan, staggerMs = 50L, timeoutMs = lanTimeoutMs, probe = probeLan)
            if (discoveredWinner != null) return discoveredWinner to triedLanKeys
        }
    }
    return null to triedLanKeys
}

internal suspend fun selectCurrentServerExternal(
    candidates: HostCandidates,
    triedLanKeys: Set<String>,
    preferLan: Boolean,
    lanTimeoutMs: Long = 2_000L,
    externalTimeoutMs: Long = 10_000L,
    probeLan: suspend (String) -> ProbeResult?,
    probeExternal: suspend (String) -> ProbeResult?,
): ProbeResult? {
    val externalWinner = raceHosts(candidates.externalHosts, staggerMs = 150L, timeoutMs = externalTimeoutMs, probe = probeExternal)
        ?: return null
    if (!preferLan) return externalWinner

    val discoveredLan = externalWinner.advertisedLanHosts
        .map { it.trim() }
        .filter { it.isNotEmpty() && it.lowercase(Locale.ROOT) !in triedLanKeys }
        .distinctBy { it.lowercase(Locale.ROOT) }
    if (discoveredLan.isNotEmpty()) {
        val switchedLan = raceHosts(discoveredLan, staggerMs = 50L, timeoutMs = lanTimeoutMs, probe = probeLan)
        if (switchedLan != null) return switchedLan
    }
    return externalWinner
}

suspend fun selectHostTwoStage(
    candidates: HostCandidates,
    preferLan: Boolean,
    lanTimeoutMs: Long = 2_000L,
    externalTimeoutMs: Long = 10_000L,
    probeLan: suspend (String) -> ProbeResult?,
    probeExternal: suspend (String) -> ProbeResult?,
    discoverLanHosts: (suspend () -> List<String>)? = null,
): ProbeResult? {
    if (preferLan) {
        val (lanWinner, triedLanKeys) = selectCurrentServerLan(candidates, lanTimeoutMs, probeLan, discoverLanHosts)
        if (lanWinner != null) return lanWinner
        return selectCurrentServerExternal(candidates, triedLanKeys, preferLan = true, lanTimeoutMs, externalTimeoutMs, probeLan, probeExternal)
    } else {
        val externalWinner = raceHosts(candidates.externalHosts, staggerMs = 150L, timeoutMs = externalTimeoutMs, probe = probeExternal)
        if (externalWinner != null) return externalWinner
        return raceHosts(candidates.lanHosts, staggerMs = 50L, timeoutMs = lanTimeoutMs, probe = probeLan)
    }
}

internal suspend fun raceHosts(
    hosts: List<String>,
    staggerMs: Long,
    timeoutMs: Long,
    probe: suspend (String) -> ProbeResult?,
): ProbeResult? = coroutineScope {
    if (hosts.isEmpty()) return@coroutineScope null
    val attempts = hosts.mapIndexed { index, host ->
        async {
            if (index > 0 && staggerMs > 0L) delay(index * staggerMs)
            probe(host)
        }
    }
    val result = withTimeoutOrNull(timeoutMs) {
        var found: ProbeResult? = null
        val pending = attempts.toMutableList()
        while (found == null && pending.isNotEmpty()) {
            val (done, value) = select {
                pending.forEach { deferred -> deferred.onAwait { deferred to it } }
            }
            pending.remove(done)
            found = value
        }
        found
    }
    attempts.forEach { it.cancel() }
    result
}
