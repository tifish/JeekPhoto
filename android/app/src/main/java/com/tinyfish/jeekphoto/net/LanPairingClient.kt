package com.tinyfish.jeekphoto.net

import com.tinyfish.jeekphoto.api.infrastructure.Serializer
import com.tinyfish.jeekphoto.api.models.LanPairCancelRequest
import com.tinyfish.jeekphoto.api.models.LanPairStartRequest
import com.tinyfish.jeekphoto.api.models.LanPairStartResponse
import com.tinyfish.jeekphoto.api.models.LanPairStatusRequest
import com.tinyfish.jeekphoto.api.models.LanPairStatusResponse
import com.tinyfish.jeekphoto.data.PairingConfig
import com.tinyfish.jeekphoto.util.DiagnosticPairingException
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import com.tinyfish.jeekphoto.util.HostAttempt
import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody

data class ActiveLanPairingSession(
    val host: String,
    val server: DiscoveredLanServer,
    val sessionId: String,
    val pollSecret: String,
    val code: String,
    val serverName: String,
    val expiresAtMs: Long,
)

sealed interface LanPairPollOutcome {
    data class Pending(val expiresAtMs: Long?) : LanPairPollOutcome
    data class Approved(val outcome: PairingOutcome) : LanPairPollOutcome
    data class Rejected(val reason: String?) : LanPairPollOutcome
    data object Expired : LanPairPollOutcome
    data object Cancelled : LanPairPollOutcome
}

/**
 * TLS-pinned client for LAN 2-digit confirmation pairing (`/api/v1/pair/lan/...`).
 * Pins the server's certificate fingerprint received during LAN discovery.
 */
object LanPairingClient {
    private val jsonMediaType = "application/json".toMediaType()

    suspend fun startPairing(
        server: DiscoveredLanServer,
        deviceName: String,
        deviceId: String? = null,
    ): ActiveLanPairingSession = withContext(Dispatchers.IO) {
        val client = pinnedClientBuilder(server.fingerprint)
            .connectTimeout(5, TimeUnit.SECONDS)
            .readTimeout(10, TimeUnit.SECONDS)
            .build()
        try {
            val body = Serializer.kotlinxSerializationJson.encodeToString(
                LanPairStartRequest.serializer(),
                LanPairStartRequest(
                    deviceName = deviceName,
                    deviceId = deviceId?.takeIf { it.isNotBlank() },
                    platform = "android",
                    role = "phone",
                ),
            )
            val attempts = mutableListOf<HostAttempt>()
            for (host in orderPairingHosts(server.hosts)) {
                try {
                    val request = Request.Builder()
                        .url("https://$host/api/v1/pair/lan/request")
                        .post(body.toRequestBody(jsonMediaType))
                        .build()
                    client.newCall(request).execute().use { response ->
                        when {
                            response.isSuccessful -> {
                                val started = Serializer.kotlinxSerializationJson.decodeFromString(
                                    LanPairStartResponse.serializer(),
                                    response.body.string(),
                                )
                                val expiresAtMs = started.expiresAt.toInstant().toEpochMilli()
                                return@withContext ActiveLanPairingSession(
                                    host = host,
                                    server = server,
                                    sessionId = started.sessionId,
                                    pollSecret = started.pollSecret,
                                    code = started.code,
                                    serverName = started.serverName.ifBlank { server.name },
                                    expiresAtMs = expiresAtMs,
                                )
                            }
                            response.code == 409 -> {
                                val diag = ErrorDiagnostics.formatCustom(
                                    summary = "电脑正在处理另一台设备的配对请求，请稍后再试。",
                                    operation = "局域网配对 (POST /api/v1/pair/lan/request)",
                                    targetName = server.name,
                                    host = host,
                                    reason = "HTTP 409",
                                )
                                throw DiagnosticPairingException(diag.summary, diag.details)
                            }
                            response.code == 429 -> {
                                val diag = ErrorDiagnostics.formatCustom(
                                    summary = "配对请求过于频繁，请稍后再试。",
                                    operation = "局域网配对 (POST /api/v1/pair/lan/request)",
                                    targetName = server.name,
                                    host = host,
                                    reason = "HTTP 429",
                                )
                                throw DiagnosticPairingException(diag.summary, diag.details)
                            }
                            response.code == 404 -> {
                                val diag = ErrorDiagnostics.formatCustom(
                                    summary = "该电脑未开放局域网配对，请确认手机与电脑在同一局域网。",
                                    operation = "局域网配对 (POST /api/v1/pair/lan/request)",
                                    targetName = server.name,
                                    host = host,
                                    reason = "HTTP 404",
                                )
                                throw DiagnosticPairingException(diag.summary, diag.details)
                            }
                            else -> {
                                val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail(runCatching { response.body.string() }.getOrNull())
                                val msg = detail ?: snippet
                                attempts += HostAttempt(
                                    host = host,
                                    isLan = isLanHost(host),
                                    reason = if (msg != null) "HTTP ${response.code}: $msg" else "HTTP ${response.code}",
                                )
                            }
                        }
                    }
                } catch (e: PairingException) {
                    throw e
                } catch (e: Exception) {
                    attempts += HostAttempt(host = host, isLan = isLanHost(host), reason = ErrorDiagnostics.describeThrowable(e))
                }
            }
            val diag = ErrorDiagnostics.formatCustom(
                summary = "无法连接到 ${server.name}",
                operation = "局域网配对 (POST /api/v1/pair/lan/request)",
                targetName = server.name,
                attempts = attempts,
            )
            throw DiagnosticPairingException(diag.summary, diag.details)
        } finally {
            try {
                client.connectionPool.evictAll()
                client.dispatcher.executorService.shutdown()
            } catch (_: Throwable) {}
        }
    }

    suspend fun pollStatus(session: ActiveLanPairingSession): LanPairPollOutcome = withContext(Dispatchers.IO) {
        val client = pinnedClientBuilder(session.server.fingerprint)
            .connectTimeout(5, TimeUnit.SECONDS)
            .readTimeout(10, TimeUnit.SECONDS)
            .build()
        try {
            val body = Serializer.kotlinxSerializationJson.encodeToString(
                LanPairStatusRequest.serializer(),
                LanPairStatusRequest(
                    sessionId = session.sessionId,
                    pollSecret = session.pollSecret,
                ),
            )
            val request = Request.Builder()
                .url("https://${session.host}/api/v1/pair/lan/status")
                .post(body.toRequestBody(jsonMediaType))
                .build()
            client.newCall(request).execute().use { response ->
                if (response.code == 404) return@withContext LanPairPollOutcome.Expired
                if (!response.isSuccessful) {
                    throw IOException("HTTP ${response.code}")
                }
                val statusResp = Serializer.kotlinxSerializationJson.decodeFromString(
                    LanPairStatusResponse.serializer(),
                    response.body.string(),
                )
                when (statusResp.status.lowercase()) {
                    "pending" -> LanPairPollOutcome.Pending(statusResp.expiresAt?.toInstant()?.toEpochMilli())
                    "approved" -> {
                        val paired = statusResp.pairing
                            ?: return@withContext LanPairPollOutcome.Expired
                        val lanHosts = paired.lanHosts?.map { it.trim() }?.filter { it.isNotEmpty() }?.distinct()
                            ?: session.server.hosts.filter(::isLanHost)
                        val publicHost = paired.publicHost?.trim().orEmpty()
                        LanPairPollOutcome.Approved(
                            PairingOutcome(
                                config = PairingConfig(
                                    serverName = paired.serverName.ifBlank { session.serverName },
                                    hosts = orderPairingHosts(lanHosts + listOf(session.host) + session.server.hosts),
                                    fingerprint = session.server.fingerprint,
                                    token = paired.token,
                                    deviceId = paired.deviceId,
                                    lanHosts = lanHosts,
                                    publicHost = publicHost,
                                    serverDeviceId = paired.serverDeviceId.orEmpty().ifBlank { session.server.serverId },
                                    meshId = paired.meshId.orEmpty(),
                                    meshKey = paired.meshKey.orEmpty(),
                                ),
                                meshDirectory = paired.meshDirectory.orEmpty(),
                                meshRevoked = paired.meshRevoked.orEmpty(),
                            )
                        )
                    }
                    "rejected" -> LanPairPollOutcome.Rejected(statusResp.reason)
                    "cancelled" -> LanPairPollOutcome.Cancelled
                    else -> LanPairPollOutcome.Expired
                }
            }
        } finally {
            try {
                client.connectionPool.evictAll()
                client.dispatcher.executorService.shutdown()
            } catch (_: Throwable) {}
        }
    }

    suspend fun cancelPairing(session: ActiveLanPairingSession) = withContext(Dispatchers.IO) {
        val client = pinnedClientBuilder(session.server.fingerprint)
            .connectTimeout(3, TimeUnit.SECONDS)
            .readTimeout(3, TimeUnit.SECONDS)
            .build()
        try {
            val body = Serializer.kotlinxSerializationJson.encodeToString(
                LanPairCancelRequest.serializer(),
                LanPairCancelRequest(
                    sessionId = session.sessionId,
                    pollSecret = session.pollSecret,
                ),
            )
            val request = Request.Builder()
                .url("https://${session.host}/api/v1/pair/lan/cancel")
                .post(body.toRequestBody(jsonMediaType))
                .build()
            runCatching { client.newCall(request).execute().close() }
        } finally {
            try {
                client.connectionPool.evictAll()
                client.dispatcher.executorService.shutdown()
            } catch (_: Throwable) {}
        }
    }
}
