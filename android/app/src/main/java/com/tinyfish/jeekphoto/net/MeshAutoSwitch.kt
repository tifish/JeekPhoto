package com.tinyfish.jeekphoto.net

import com.jeektools.sync.MeshTrust
import com.tinyfish.jeekphoto.api.infrastructure.Serializer
import com.tinyfish.jeekphoto.data.MeshServerEntry
import com.tinyfish.jeekphoto.data.PairingConfig
import java.util.Locale
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.selects.select
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody

enum class PeerFallbackTier {
    LAN,
    EXTERNAL,
}

data class AutoSwitchCandidate(
    val config: PairingConfig,
    val winningHost: String,
    val isLan: Boolean,
    val photoRootConfigured: Boolean = true,
    val meshDirectory: List<com.tinyfish.jeekphoto.api.models.MeshPeerDto>? = null,
    val meshRevoked: List<com.tinyfish.jeekphoto.api.models.MeshRevocationDto>? = null,
)

/**
 * Pure filtering and concurrent probing helpers for automatically switching between trusted
 * desktop servers in the same Mesh (e.g., office LAN PC at work, home LAN PC at home, and
 * public WAN-capable PC when outside).
 */
object MeshAutoSwitch {
    fun otherMeshPeers(current: PairingConfig, allServers: List<MeshServerEntry>): List<MeshServerEntry> =
        allServers.filter { peer ->
            if (!MeshTrust.isValidHex64(peer.fingerprint)) return@filter false
            if (peer.fingerprint.equals(current.fingerprint, ignoreCase = true)) return@filter false
            if (current.serverDeviceId.isNotBlank() && peer.deviceId.equals(current.serverDeviceId, ignoreCase = true)) {
                return@filter false
            }
            peer.allHosts.isNotEmpty()
        }

    fun peerCandidatesForTier(
        peer: MeshServerEntry,
        tier: PeerFallbackTier,
        discoveredLanHosts: List<String> = emptyList(),
    ): List<String> {
        val seen = HashSet<String>()
        val result = ArrayList<String>()
        fun add(raw: String) {
            val trimmed = raw.trim()
            if (trimmed.isEmpty()) return
            val lan = isLanHost(trimmed)
            if ((tier == PeerFallbackTier.LAN) != lan) return
            if (seen.add(trimmed.lowercase(Locale.ROOT))) result += trimmed
        }
        if (tier == PeerFallbackTier.LAN) {
            peer.lanHosts.forEach(::add)
            discoveredLanHosts.forEach(::add)
        } else {
            add(peer.publicHost)
            peer.allHosts.forEach(::add)
        }
        return result
    }

    /**
     * Concurrently probes peer desktop servers in [allServers] for the requested [tier].
     * Reuses each peer's cached device token when available (1 fast /api/v1/status RTT, zero token
     * rotation) and transparently falls back to HMAC mesh auth when no cached token exists or a
     * cached token was rejected.
     */
    suspend fun findReachablePeer(
        current: PairingConfig,
        allServers: List<MeshServerEntry>,
        cachedTokens: Map<String, String>,
        tier: PeerFallbackTier,
        deviceName: String,
        discoverLanServers: suspend () -> List<DiscoveredLanServer> = { LanDiscovery.discoverLanServers(timeoutMs = 700) },
    ): AutoSwitchCandidate? = withContext(Dispatchers.IO) {
        val peers = otherMeshPeers(current, allServers)
        if (peers.isEmpty()) return@withContext null

        val hasMeshKey = MeshTrust.isValidHex64(current.meshKey)
        val discoveredByFp = if (tier == PeerFallbackTier.LAN) {
            try {
                discoverLanServers().groupBy { it.fingerprint.trim().uppercase(Locale.ROOT) }
            } catch (_: Throwable) {
                emptyMap()
            }
        } else {
            emptyMap()
        }

        val candidates = peers.mapNotNull { peer ->
            val discoveredHosts = discoveredByFp[peer.fingerprint.trim().uppercase(Locale.ROOT)]
                ?.flatMap { it.hosts }
                .orEmpty()
            val hosts = peerCandidatesForTier(peer, tier, discoveredHosts)
            val token = cachedTokenFor(peer, cachedTokens)
            if (hosts.isEmpty() || (token.isNullOrBlank() && !hasMeshKey)) return@mapNotNull null
            Triple(peer, hosts, token)
        }
        if (candidates.isEmpty()) return@withContext null

        val overallTimeoutMs = if (tier == PeerFallbackTier.LAN) 2_500L else 8_000L
        withTimeoutOrNull(overallTimeoutMs) {
            coroutineScope {
                val jobs = candidates.map { (peer, hosts, token) ->
                    async {
                        probeSinglePeer(
                            current = current,
                            peer = peer,
                            hosts = hosts,
                            isLan = tier == PeerFallbackTier.LAN,
                            cachedToken = token,
                            deviceName = deviceName,
                        )
                    }
                }
                val pending = jobs.toMutableList()
                var winner: AutoSwitchCandidate? = null
                while (pending.isNotEmpty() && winner == null) {
                    val (done, result) = select {
                        for (job in pending) {
                            job.onAwait { job to it }
                        }
                    }
                    pending.remove(done)
                    if (result != null) winner = result
                }
                for (job in pending) job.cancel()
                winner
            }
        }
    }

    private fun cachedTokenFor(peer: MeshServerEntry, cachedTokens: Map<String, String>): String? {
        val byId = peer.deviceId.trim().takeIf { it.isNotEmpty() }?.let { cachedTokens[it] }
        if (!byId.isNullOrBlank()) return byId
        return cachedTokens[peer.fingerprint.trim().lowercase(Locale.ROOT)]?.takeIf { it.isNotBlank() }
    }

    private suspend fun probeSinglePeer(
        current: PairingConfig,
        peer: MeshServerEntry,
        hosts: List<String>,
        isLan: Boolean,
        cachedToken: String?,
        deviceName: String,
    ): AutoSwitchCandidate? {
        val connectTimeoutSec = if (isLan) 1_500L else 4_000L
        val readTimeoutSec = if (isLan) 2_500L else 6_000L
        val client = pinnedClientBuilder(peer.fingerprint)
            .connectTimeout(connectTimeoutSec, TimeUnit.MILLISECONDS)
            .readTimeout(readTimeoutSec, TimeUnit.MILLISECONDS)
            .build()
        try {
            var reachableHostNeedingAuth: String? = null
            if (!cachedToken.isNullOrBlank()) {
                for (host in hosts) {
                    val req = Request.Builder()
                        .url("https://$host/api/v1/status")
                        .header("Authorization", "Bearer $cachedToken")
                        .build()
                    val statusResult = try {
                        client.newCall(req).execute().use { resp ->
                            when {
                                resp.isSuccessful -> {
                                    val body = resp.body.string()
                                    val parsed = try {
                                        Serializer.kotlinxSerializationJson.decodeFromString(
                                            com.tinyfish.jeekphoto.api.models.ServerStatus.serializer(),
                                            body,
                                        )
                                    } catch (_: Throwable) {
                                        null
                                    }
                                    val advLan = parsed?.lanHosts?.map { it.trim() }?.filter { it.isNotEmpty() }?.distinct()
                                        ?.takeIf { it.isNotEmpty() } ?: peer.lanHosts
                                    val advPub = parsed?.publicHost?.trim()?.takeIf { it.isNotEmpty() } ?: peer.publicHost
                                    val config = PairingConfig(
                                        serverName = parsed?.serverName?.takeIf { it.isNotBlank() } ?: peer.name,
                                        hosts = orderPairingHosts(advLan + listOf(host) + peer.allHosts),
                                        fingerprint = peer.fingerprint.uppercase(Locale.ROOT),
                                        token = cachedToken,
                                        deviceId = current.deviceId,
                                        lanHosts = advLan,
                                        publicHost = advPub,
                                        serverDeviceId = peer.deviceId,
                                        meshId = current.meshId,
                                        meshKey = current.meshKey,
                                    )
                                    AutoSwitchCandidate(
                                        config = config,
                                        winningHost = host,
                                        isLan = isLan,
                                        photoRootConfigured = parsed?.photoRootConfigured ?: true,
                                    )
                                }
                                resp.code == 401 -> {
                                    reachableHostNeedingAuth = host
                                    null
                                }
                                else -> null
                            }
                        }
                    } catch (_: Throwable) {
                        null
                    }
                    if (statusResult != null) return statusResult
                    if (reachableHostNeedingAuth != null) break
                }
            }

            if (!MeshTrust.isValidHex64(current.meshKey)) return null
            val authHosts = if (reachableHostNeedingAuth != null) {
                listOf(reachableHostNeedingAuth) + hosts.filterNot { it.equals(reachableHostNeedingAuth, ignoreCase = true) }
            } else {
                hosts
            }
            val deviceId = current.deviceId.takeIf { MeshTrust.isValidDeviceId(it) } ?: MeshTrust.generateIdHex()
            val jsonMedia = "application/json".toMediaType()
            for (host in authHosts) {
                val challengeBody = Serializer.kotlinxSerializationJson.encodeToString(
                    com.tinyfish.jeekphoto.api.models.MeshChallengeRequest.serializer(),
                    com.tinyfish.jeekphoto.api.models.MeshChallengeRequest(deviceId = deviceId),
                )
                val challengeReq = Request.Builder()
                    .url("https://$host/api/v1/mesh/challenge")
                    .post(challengeBody.toRequestBody(jsonMedia))
                    .build()
                val nonce = try {
                    client.newCall(challengeReq).execute().use { resp ->
                        if (resp.code == 403) return null
                        if (!resp.isSuccessful) null
                        else Serializer.kotlinxSerializationJson.decodeFromString(
                            com.tinyfish.jeekphoto.api.models.MeshChallengeResponse.serializer(),
                            resp.body.string(),
                        ).nonce
                    }
                } catch (_: Throwable) {
                    null
                } ?: continue

                val proof = MeshTrust.computeAuthProof(
                    meshKeyHex = current.meshKey,
                    nonce = nonce,
                    clientDeviceId = deviceId,
                    serverPin = peer.fingerprint,
                    service = "jeekphoto",
                )
                val authBody = Serializer.kotlinxSerializationJson.encodeToString(
                    com.tinyfish.jeekphoto.api.models.MeshAuthRequest.serializer(),
                    com.tinyfish.jeekphoto.api.models.MeshAuthRequest(
                        deviceId = deviceId,
                        deviceName = deviceName,
                        nonce = nonce,
                        proof = proof,
                        platform = "android",
                        role = "phone",
                    ),
                )
                val authReq = Request.Builder()
                    .url("https://$host/api/v1/mesh/auth")
                    .post(authBody.toRequestBody(jsonMedia))
                    .build()
                val candidate = try {
                    client.newCall(authReq).execute().use { resp ->
                        if (resp.code == 403) return null
                        if (!resp.isSuccessful) null
                        else {
                            val authed = Serializer.kotlinxSerializationJson.decodeFromString(
                                com.tinyfish.jeekphoto.api.models.MeshAuthResponse.serializer(),
                                resp.body.string(),
                            )
                            val lanHosts = authed.lanHosts.map { it.trim() }.filter { it.isNotEmpty() }.distinct()
                            val pub = authed.publicHost?.trim().orEmpty()
                            AutoSwitchCandidate(
                                config = PairingConfig(
                                    serverName = authed.serverName.ifBlank { peer.name },
                                    hosts = orderPairingHosts(lanHosts + listOf(host) + peer.allHosts),
                                    fingerprint = peer.fingerprint.uppercase(Locale.ROOT),
                                    token = authed.token,
                                    deviceId = authed.deviceId,
                                    lanHosts = lanHosts,
                                    publicHost = pub,
                                    serverDeviceId = authed.serverDeviceId.ifBlank { peer.deviceId },
                                    meshId = authed.meshId,
                                    meshKey = authed.meshKey?.takeIf { MeshTrust.isValidHex64(it) } ?: current.meshKey,
                                ),
                                winningHost = host,
                                isLan = isLan,
                                meshDirectory = authed.meshDirectory,
                                meshRevoked = authed.meshRevoked,
                            )
                        }
                    }
                } catch (_: Throwable) {
                    null
                }
                if (candidate != null) return candidate
            }
            return null
        } finally {
            try {
                client.connectionPool.evictAll()
                client.dispatcher.executorService.shutdown()
            } catch (_: Throwable) {}
        }
    }
}
