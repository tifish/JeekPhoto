package com.tinyfish.jeekphoto.net

import com.jeektools.sync.MeshTrust
import com.tinyfish.jeekphoto.api.apis.AppApi
import com.tinyfish.jeekphoto.api.apis.FoldersApi
import com.tinyfish.jeekphoto.api.apis.ImportsApi
import com.tinyfish.jeekphoto.api.apis.MediaApi
import com.tinyfish.jeekphoto.api.apis.MeshApi
import com.tinyfish.jeekphoto.api.apis.PeopleApi
import com.tinyfish.jeekphoto.api.apis.SearchApi
import com.tinyfish.jeekphoto.api.apis.ServerApi
import com.tinyfish.jeekphoto.api.apis.SyncApi
import com.tinyfish.jeekphoto.api.apis.TimelineApi
import com.tinyfish.jeekphoto.api.infrastructure.Serializer
import com.tinyfish.jeekphoto.data.PairingConfig
import com.tinyfish.jeekphoto.data.Settings
import com.tinyfish.jeekphoto.util.DiagnosticPairingException
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import com.tinyfish.jeekphoto.util.HostAttempt
import com.tinyfish.jeekphoto.util.HostRequestException
import com.tinyfish.jeekphoto.util.ServerUnreachableException
import java.io.IOException
import java.util.Collections
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.Interceptor
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import retrofit2.Retrofit
import retrofit2.converter.kotlinx.serialization.asConverterFactory

/** Connection state shown in the UI. */
sealed interface ConnectionState {
    data object Connecting : ConnectionState
    data class Connected(val host: String, val isLan: Boolean = isLanHost(host)) : ConnectionState
    data class Offline(val reason: String, val details: String? = null) : ConnectionState
}

/**
 * Everything that talks to the paired server. Requests are built against a placeholder host
 * and rewritten to the chosen address (LAN addresses first on Wi-Fi so same-LAN traffic never
 * touches the external host, falling back to external addresses when away from home), so
 * image cache keys stay the same whichever way the phone reaches the server.
 */
class ServerConnection(
    initialConfig: PairingConfig,
    private val settings: Settings,
    private val scope: CoroutineScope,
    val apiCache: OfflineApiCache,
    private val isLanPreferred: () -> Boolean = { true },
    private val describeNetwork: () -> String = { if (isLanPreferred()) "LAN优先" else "外网" },
    private val onMeshRevoked: (localRevoked: Boolean, activeServerRevoked: Boolean) -> Unit = { _, _ -> },
    private val onTryAutoSwitch: suspend (PeerFallbackTier) -> Boolean = { false },
    private val initialWinner: ProbeResult? = null,
) {
    @Volatile
    private var currentConfig: PairingConfig = initialConfig

    @Volatile
    private var closed: Boolean = false

    val config: PairingConfig get() = currentConfig

    private val selectMutex = Mutex()
    private val gossipMutex = Mutex()

    @Volatile
    private var lastGossipAtMs: Long = 0L

    @Volatile
    private var currentHost: String? = null

    @Volatile
    private var lastOfflineError: ServerUnreachableException? = null

    val activeHost: String? get() = currentHost

    fun currentNetworkDescription(): String = runCatching { describeNetwork() }.getOrDefault("未知网络")

    private val _state = MutableStateFlow<ConnectionState>(ConnectionState.Connecting)
    val state: StateFlow<ConnectionState> = _state

    private val _photoRootConfigured = MutableStateFlow(true)
    val photoRootConfigured: StateFlow<Boolean> = _photoRootConfigured

    fun updatePhotoRootConfigured(configured: Boolean) {
        _photoRootConfigured.value = configured
    }

    suspend fun refreshServerStatus() {
        if (_state.value !is ConnectionState.Connected) return
        val status = runCatching { server.getStatus().takeIf { it.isSuccessful }?.body() }.getOrNull() ?: return
        _photoRootConfigured.value = status.photoRootConfigured
    }

    /** Fast probe client for LAN candidates so off-home Wi-Fi falls back quickly. */
    private val lanProbeClient: OkHttpClient = pinnedClientBuilder(initialConfig.fingerprint)
        .connectTimeout(1200, TimeUnit.MILLISECONDS)
        .readTimeout(1500, TimeUnit.MILLISECONDS)
        .build()

    /** Probes external addresses without rewriting or retrying. */
    private val probeClient: OkHttpClient = pinnedClientBuilder(initialConfig.fingerprint)
        .connectTimeout(4, TimeUnit.SECONDS)
        .readTimeout(6, TimeUnit.SECONDS)
        .build()

    /** Shared by Retrofit, Coil and ExoPlayer, so they reuse one HTTP/2 connection. */
    val client: OkHttpClient = pinnedClientBuilder(initialConfig.fingerprint)
        .addInterceptor(apiCache)
        .addInterceptor(HostRewriteInterceptor())
        .build()

    /** Longer write/read timeouts for streaming original photos and videos to the server over mobile networks. */
    val uploadClient: OkHttpClient = client.newBuilder()
        .writeTimeout(600, TimeUnit.SECONDS)
        .readTimeout(600, TimeUnit.SECONDS)
        .build()

    private val retrofit: Retrofit = Retrofit.Builder()
        .baseUrl(BASE_URL)
        .client(client)
        .addConverterFactory(Serializer.kotlinxSerializationJson.asConverterFactory("application/json".toMediaType()))
        .build()

    val folders: FoldersApi = retrofit.create(FoldersApi::class.java)
    val timeline: TimelineApi = retrofit.create(TimelineApi::class.java)
    val media: MediaApi = retrofit.create(MediaApi::class.java)
    val search: SearchApi = retrofit.create(SearchApi::class.java)
    val people: PeopleApi = retrofit.create(PeopleApi::class.java)
    val server: ServerApi = retrofit.create(ServerApi::class.java)
    val app: AppApi = retrofit.create(AppApi::class.java)
    val imports: ImportsApi = retrofit.create(ImportsApi::class.java)
    val sync: SyncApi = retrofit.create(SyncApi::class.java)
    val mesh: MeshApi = retrofit.create(MeshApi::class.java)

    /** The list APIs answered from the offline copies only, never the network. */
    val cached = CachedApis(
        retrofit.newBuilder()
            .client(client.newBuilder().apply { interceptors().clear() }.addInterceptor(apiCache.cacheOnly).build())
            .build()
    )

    class CachedApis(retrofit: Retrofit) {
        val folders: FoldersApi = retrofit.create(FoldersApi::class.java)
        val timeline: TimelineApi = retrofit.create(TimelineApi::class.java)
        val people: PeopleApi = retrofit.create(PeopleApi::class.java)
    }

    val isConnected get() = _state.value is ConnectionState.Connected

    /*
     * Thumbnail and preview URLs are cached forever, so everything that changes the image is in
     * them: the file version, and [rev], how often the server rendered them again without the
     * file changing (new rendering, rebuilt cache). rev 0 adds nothing, so URLs cached before it
     * existed stay valid.
     */

    private val serverCacheTag: String
        get() = currentConfig.fingerprint.trim().lowercase().take(8)

    private fun serverTagParam(): String = serverCacheTag.takeIf { it.isNotEmpty() }?.let { "&s=$it" } ?: ""

    /** With [hdr], HDR photos get their Ultra HDR thumbnail (the "缩略图显示 HDR" setting). */
    fun thumbUrl(id: Long, version: Long, hdr: Boolean = false, rev: Int = 0) =
        "${BASE_URL}api/v1/media/$id/thumb?v=$version" + (if (hdr) "&hdr=true" else "") + revParam(rev) + serverTagParam()

    /** HDR previews got their own URL when they replaced SDR ones, before render counts existed. */
    fun previewUrl(id: Long, version: Long, hdr: Boolean, rev: Int = 0) =
        "${BASE_URL}api/v1/media/$id/preview?v=$version" + (if (hdr) "&hdr=1" else "") + revParam(rev) + serverTagParam()

    /** A face avatar; face ids are never reused, and [version] is the photo's. */
    fun faceThumbUrl(faceId: Long, version: Long) = "${BASE_URL}api/v1/faces/$faceId/thumb?v=$version" + serverTagParam()

    private fun revParam(rev: Int) = if (rev > 0) "&r=$rev" else ""
    fun originalUrl(id: Long, version: Long) = "${BASE_URL}api/v1/media/$id/original?v=$version" + serverTagParam()
    fun videoUrl(id: Long, version: Long) = "${BASE_URL}api/v1/media/$id/video?v=$version" + serverTagParam()

    private var loop: Job? = null
    private var usedInitialWinner = false

    /** Starts finding a reachable address, retries every 10s while offline, and refreshes mesh every 5m while connected. */
    fun connect() {
        loop?.cancel()
        loop = scope.launch(Dispatchers.IO) {
            val preselected = if (!usedInitialWinner) {
                usedInitialWinner = true
                initialWinner
            } else {
                null
            }
            if (preselected != null) {
                selectMutex.withLock {
                    if (!closed) applyWinner(preselected)
                }
            } else {
                try { selectHost(force = false) } catch (_: Throwable) {}
            }
            while (!closed) {
                kotlinx.coroutines.delay(10_000)
                if (closed) break
                if (_state.value is ConnectionState.Offline) {
                    try { selectHost(force = true) } catch (_: Throwable) {}
                } else if (_state.value is ConnectionState.Connected) {
                    if (System.currentTimeMillis() - lastGossipAtMs >= PERIODIC_GOSSIP_INTERVAL_MS) {
                        try { gossipMesh() } catch (_: Throwable) {}
                    }
                }
            }
        }
    }

    /** Stops retrying and releases OkHttp pools/executors; the connection is being replaced. */
    fun close() {
        closed = true
        loop?.cancel()
        shutdownClient(lanProbeClient)
        shutdownClient(probeClient)
        shutdownClient(client)
    }

    private fun shutdownClient(okHttp: OkHttpClient) {
        try {
            okHttp.dispatcher.cancelAll()
            okHttp.connectionPool.evictAll()
            okHttp.dispatcher.executorService.shutdown()
        } catch (_: Throwable) {}
    }

    /** Re-races the addresses, e.g. after the network changed. */
    fun reconnect() {
        currentHost = null
        _state.value = ConnectionState.Connecting
        connect()
    }

    /**
     * When currently connected through an external address on a LAN-capable network (e.g. Wi-Fi),
     * quietly probes LAN addresses and switches over if one answers without dropping the connection.
     */
    fun preferLanIfAvailable() {
        val current = _state.value as? ConnectionState.Connected ?: return
        if (current.isLan || !isLanPreferred()) return
        scope.launch(Dispatchers.IO) {
            selectMutex.withLock {
                val active = _state.value as? ConnectionState.Connected ?: return@withLock
                if (active.isLan || !isLanPreferred()) return@withLock
                val cfg = currentConfig
                val candidates = partitionCandidateHosts(
                    advertisedLanHosts = cfg.lanHosts,
                    advertisedPublicHost = cfg.publicHost,
                    pairedHosts = cfg.hosts,
                    manualHost = cfg.manualHost,
                    lastHost = settings.lastHost(),
                )
                var lanWinner = raceHosts(candidates.lanHosts, staggerMs = 50L, timeoutMs = 2_000L) { host ->
                    probe(host, lanProbeClient, isLan = true)
                }
                if (lanWinner == null) {
                    val discovered = LanDiscovery.discoverLanHosts(cfg.fingerprint, timeoutMs = 800)
                        .filterNot { h -> candidates.lanHosts.any { it.equals(h, ignoreCase = true) } }
                    if (discovered.isNotEmpty()) {
                        lanWinner = raceHosts(discovered, staggerMs = 50L, timeoutMs = 2_000L) { host ->
                            probe(host, lanProbeClient, isLan = true)
                        }
                    }
                }
                if (lanWinner != null) {
                    applyWinner(lanWinner)
                } else if (!closed) {
                    try {
                        @Suppress("UNUSED_VARIABLE")
                        val switched = onTryAutoSwitch(PeerFallbackTier.LAN)
                    } catch (_: Throwable) {}
                }
            }
        }
    }

    /**
     * Selects a reachable server address: on Wi-Fi / LAN-capable networks, probes current server's
     * LAN addresses first, then other Mesh servers' LAN addresses, and falls back to external
     * addresses (current server first, then Mesh peers) only if no LAN server answers.
     */
    suspend fun selectHost(force: Boolean): String = selectMutex.withLock {
        if (closed) throw IOException("Server switched")
        currentHost?.takeIf { !force }?.let { return it }
        _state.value = ConnectionState.Connecting
        val cfg = currentConfig
        val last = settings.lastHost()
        val candidates = partitionCandidateHosts(
            advertisedLanHosts = cfg.lanHosts,
            advertisedPublicHost = cfg.publicHost,
            pairedHosts = cfg.hosts,
            manualHost = cfg.manualHost,
            lastHost = last,
        )
        val preferLan = isLanPreferred()
        val networkDesc = currentNetworkDescription()
        val attempts = Collections.synchronizedList(mutableListOf<HostAttempt>())
        var lanDiscoveryNote: String? = null
        var meshFallbackNote: String? = null
        val winner: ProbeResult? = withContext(Dispatchers.IO) {
            if (preferLan) {
                val (lanWinner, triedLanKeys) = selectCurrentServerLan(
                    candidates = candidates,
                    probeLan = { host -> probe(host, lanProbeClient, isLan = true, attempts = attempts) },
                    discoverLanHosts = {
                        val found = LanDiscovery.discoverLanHosts(cfg.fingerprint, timeoutMs = 800)
                        lanDiscoveryNote = if (found.isEmpty()) "未发现同指纹节点" else "发现 ${found.joinToString()}"
                        found
                    },
                )
                if (lanWinner != null) return@withContext lanWinner
                if (onTryAutoSwitch(PeerFallbackTier.LAN)) return@withContext null
                val extWinner = selectCurrentServerExternal(
                    candidates = candidates,
                    triedLanKeys = triedLanKeys,
                    preferLan = true,
                    probeLan = { host -> probe(host, lanProbeClient, isLan = true, attempts = attempts) },
                    probeExternal = { host -> probe(host, probeClient, isLan = false, attempts = attempts) },
                )
                if (extWinner != null) return@withContext extWinner
                if (onTryAutoSwitch(PeerFallbackTier.EXTERNAL)) return@withContext null
                meshFallbackNote = "无可切换的在线 Mesh 节点"
                null
            } else {
                val extWinner = raceHosts(candidates.externalHosts, staggerMs = 150L, timeoutMs = 10_000L) { host ->
                    probe(host, probeClient, isLan = false, attempts = attempts)
                }
                if (extWinner != null) return@withContext extWinner
                if (onTryAutoSwitch(PeerFallbackTier.EXTERNAL)) return@withContext null
                meshFallbackNote = "无可切换的在线 Mesh 节点"
                raceHosts(candidates.lanHosts, staggerMs = 50L, timeoutMs = 2_000L) { host ->
                    probe(host, lanProbeClient, isLan = true, attempts = attempts)
                }
            }
        }
        if (closed) throw IOException("Server switched")
        if (winner == null) {
            val snapshotAttempts = synchronized(attempts) { attempts.toList() }
            val unreachable = ServerUnreachableException(
                serverName = cfg.serverName,
                networkDesc = networkDesc,
                attempts = snapshotAttempts,
                lanDiscoveryNote = lanDiscoveryNote,
                meshFallbackNote = meshFallbackNote,
            )
            lastOfflineError = unreachable
            val diag = ErrorDiagnostics.format(
                operation = "连接服务器",
                error = unreachable,
                targetName = cfg.serverName,
                network = networkDesc,
            )
            _state.value = ConnectionState.Offline(diag.summary, diag.details)
            throw unreachable
        }
        lastOfflineError = null
        applyWinner(winner)
        winner.host
    }

    private suspend fun applyWinner(winner: ProbeResult) {
        val previousHost = currentHost
        currentHost = winner.host
        if (previousHost != null && !previousHost.equals(winner.host, ignoreCase = true)) {
            try {
                client.connectionPool.evictAll()
            } catch (_: Exception) {
            }
        }
        _photoRootConfigured.value = winner.photoRootConfigured
        _state.value = ConnectionState.Connected(winner.host, winner.isLan)
        if (settings.lastHost() != winner.host) settings.setLastHost(winner.host)
        updateAdvertisedAddresses(winner.advertisedLanHosts, winner.advertisedPublicHost)
        scope.launch(Dispatchers.IO) { try { gossipMesh() } catch (_: Throwable) {} }
    }

    /** Triggers a mesh gossip refresh if connected and the last refresh is older than [minIntervalMs]. */
    fun refreshMeshIfStale(minIntervalMs: Long = 30_000L) {
        if (_state.value !is ConnectionState.Connected) return
        if (System.currentTimeMillis() - lastGossipAtMs < minIntervalMs) return
        scope.launch(Dispatchers.IO) { try { gossipMesh() } catch (_: Throwable) {} }
    }

    suspend fun gossipMesh(meshIdOverride: String? = null) {
        gossipMutex.withLock {
            val cfg = currentConfig
            if (cfg.token.isBlank()) return@withLock
            val localServers = settings.currentMeshServers().map { s ->
                com.tinyfish.jeekphoto.api.models.MeshPeerDto(
                    deviceId = s.deviceId,
                    name = s.name,
                    platform = "windows",
                    role = "server",
                    fingerprint = s.fingerprint,
                    lanHosts = s.lanHosts,
                    publicHost = s.publicHost.ifBlank { null },
                    updatedAtMs = s.updatedAtMs,
                    introducedBy = s.introducedBy.ifBlank { null },
                )
            }
            val localRevoked = settings.currentMeshRevoked().map { (id, ts) ->
                com.tinyfish.jeekphoto.api.models.MeshRevocationDto(deviceId = id, revokedAtMs = ts)
            }
            val resp = mesh.meshGossip(
                com.tinyfish.jeekphoto.api.models.MeshGossipRequest(
                    meshId = meshIdOverride ?: cfg.meshId,
                    directory = localServers,
                    revoked = localRevoked,
                    senderDeviceId = cfg.deviceId.ifBlank { null },
                    senderName = "${android.os.Build.MANUFACTURER} ${android.os.Build.MODEL}".trim(),
                )
            )
            if (resp.code() == 401) {
                onMeshRevoked(true, false)
                return@withLock
            }
            if (!resp.isSuccessful) return@withLock
            val body = resp.body() ?: return@withLock
            lastGossipAtMs = System.currentTimeMillis()
            val mergeResult = settings.mergeMeshDirectory(
                meshId = body.meshId,
                meshKey = body.meshKey,
                remoteDirectory = body.directory,
                remoteRevoked = body.revoked,
                introducerName = body.serverName.ifBlank { cfg.serverName },
            )
            applyMergedConfigUpdates(mergeResult, body.serverDeviceId, body.serverName)
            if (mergeResult.localDeviceRevoked || mergeResult.activeServerRevoked) {
                onMeshRevoked(mergeResult.localDeviceRevoked, mergeResult.activeServerRevoked)
            }
        }
    }

    internal fun applyMergedConfigUpdates(
        mergeResult: com.tinyfish.jeekphoto.data.MeshMergeResult,
        serverDeviceId: String = "",
        serverName: String = "",
    ) {
        val cfg = currentConfig
        val nextMeshId = mergeResult.updatedMeshId ?: cfg.meshId
        val nextMeshKey = mergeResult.updatedMeshKey ?: cfg.meshKey
        val nextServerDeviceId = cfg.serverDeviceId.ifBlank { serverDeviceId }
        val activeEntry = mergeResult.servers.firstOrNull {
            (nextServerDeviceId.isNotEmpty() && it.deviceId == nextServerDeviceId) ||
                it.fingerprint.equals(cfg.fingerprint, ignoreCase = true)
        }
        val nextName = activeEntry?.name?.ifBlank { serverName } ?: serverName.ifBlank { cfg.serverName }
        val nextLan = activeEntry?.lanHosts?.takeIf { it.isNotEmpty() } ?: cfg.lanHosts
        val nextPub = activeEntry?.publicHost?.takeIf { it.isNotBlank() } ?: cfg.publicHost
        if (nextMeshId != cfg.meshId || nextMeshKey != cfg.meshKey ||
            nextServerDeviceId != cfg.serverDeviceId || nextName != cfg.serverName ||
            nextLan != cfg.lanHosts || nextPub != cfg.publicHost
        ) {
            currentConfig = cfg.copy(
                meshId = nextMeshId,
                meshKey = nextMeshKey,
                serverDeviceId = nextServerDeviceId,
                serverName = nextName,
                lanHosts = nextLan,
                publicHost = nextPub,
            )
        }
    }

    private suspend fun updateAdvertisedAddresses(lanHosts: List<String>, publicHost: String?) {
        val nextLan = lanHosts.map { it.trim() }.filter { it.isNotEmpty() }.distinct()
        val nextPublic = publicHost?.trim().orEmpty()
        if (nextLan.isEmpty() && nextPublic.isEmpty()) return
        val cfg = currentConfig
        val effectiveLan = if (nextLan.isNotEmpty()) nextLan else cfg.lanHosts
        val effectivePublic = if (publicHost != null) nextPublic else cfg.publicHost
        if (effectiveLan != cfg.lanHosts || effectivePublic != cfg.publicHost) {
            currentConfig = cfg.copy(lanHosts = effectiveLan, publicHost = effectivePublic)
            settings.updateServerAddresses(effectiveLan, effectivePublic)
        }
    }

    private fun probe(
        host: String,
        probeOkHttp: OkHttpClient,
        isLan: Boolean,
        attempts: MutableList<HostAttempt>? = null,
    ): ProbeResult? = try {
        val request = Request.Builder()
            .url("https://$host/api/v1/status")
            .header("Authorization", "Bearer ${currentConfig.token}")
            .build()
        probeOkHttp.newCall(request).execute().use { response ->
            if (!response.isSuccessful) {
                val body = runCatching { response.body.string() }.getOrNull()
                val (detail, _) = ErrorDiagnostics.extractHttpErrorDetail(body)
                val reason = if (detail != null) "HTTP ${response.code}: $detail" else "HTTP ${response.code}"
                attempts?.add(HostAttempt(host = host, isLan = isLan, reason = reason))
                return null
            }
            val bodyText = response.body.string()
            val status = runCatching {
                Serializer.kotlinxSerializationJson.decodeFromString(
                    com.tinyfish.jeekphoto.api.models.ServerStatus.serializer(),
                    bodyText,
                )
            }.getOrNull()
            ProbeResult(
                host = host,
                isLan = isLan,
                advertisedLanHosts = status?.lanHosts?.filter { it.isNotBlank() } ?: emptyList(),
                advertisedPublicHost = status?.publicHost,
                photoRootConfigured = status?.photoRootConfigured ?: true,
            )
        }
    } catch (e: Exception) {
        attempts?.add(HostAttempt(host = host, isLan = isLan, reason = ErrorDiagnostics.describeThrowable(e)))
        null
    }

    private inner class HostRewriteInterceptor : Interceptor {
        override fun intercept(chain: Interceptor.Chain): Response {
            val original = chain.request()
            if (original.url.host != PLACEHOLDER_HOST) return chain.proceed(original)

            // While offline, fail at once (offline copies take over); the background loop and
            // network changes reconnect, instead of every request racing the addresses again.
            if (closed) throw IOException("Server switched")
            if (currentHost == null && _state.value is ConnectionState.Offline) {
                throw lastOfflineError ?: ServerUnreachableException(
                    serverName = currentConfig.serverName,
                    networkDesc = currentNetworkDescription(),
                    attempts = emptyList(),
                    message = "服务器当前处于离线状态（${currentConfig.serverName}）",
                )
            }
            val host = currentHost ?: runBlocking { selectHost(force = false) }
            if (closed || host.isBlank()) throw IOException("Server switched")
            try {
                return chain.proceed(rewrite(original, host))
            } catch (e: IOException) {
                if (chain.call().isCanceled()) throw e
                // The address stopped working (left home Wi-Fi, server restarted): race again once.
                var reconnectError: Throwable? = null
                val next = runBlocking {
                    try {
                        selectHost(force = true)
                    } catch (re: Throwable) {
                        reconnectError = re
                        null
                    }
                }
                if (next == null || next == host) {
                    throw HostRequestException(
                        method = original.method,
                        path = original.url.encodedPath,
                        host = host,
                        cause = e,
                        reconnectError = reconnectError,
                    )
                }
                try {
                    return chain.proceed(rewrite(original, next))
                } catch (retryError: IOException) {
                    throw HostRequestException(
                        method = original.method,
                        path = original.url.encodedPath,
                        host = host,
                        cause = e,
                        retryHost = next,
                        retryCause = retryError,
                    )
                }
            }
        }

        private fun rewrite(request: Request, hostPort: String): Request {
            val parsed = "https://$hostPort".toHttpUrlOrNull()
                ?: throw IOException("Invalid server host: $hostPort")
            return request.newBuilder()
                .url(request.url.newBuilder().host(parsed.host).port(parsed.port).build())
                .header("Authorization", "Bearer ${config.token}")
                .build()
        }
    }

    companion object {
        const val PLACEHOLDER_HOST = "jeekphoto.invalid"
        const val BASE_URL = "https://$PLACEHOLDER_HOST/"
        private const val PERIODIC_GOSSIP_INTERVAL_MS = 5L * 60 * 1000L
    }
}

data class PairingOutcome(
    val config: PairingConfig,
    val meshDirectory: List<com.tinyfish.jeekphoto.api.models.MeshPeerDto> = emptyList(),
    val meshRevoked: List<com.tinyfish.jeekphoto.api.models.MeshRevocationDto> = emptyList(),
)

/** Exchanges the one-time code of a pairing QR code for this phone's token, or switches peers via mesh auth. */
object PairingClient {
    suspend fun pair(
        uri: com.tinyfish.jeekphoto.data.PairingUri,
        deviceName: String,
        deviceId: String? = null,
    ): PairingOutcome = withContext(Dispatchers.IO) {
        val client = pinnedClientBuilder(uri.fingerprint)
            .connectTimeout(5, TimeUnit.SECONDS)
            .readTimeout(10, TimeUnit.SECONDS)
            .build()
        try {
            val normalizedDeviceId = deviceId?.trim()?.takeIf { MeshTrust.isValidDeviceId(it) }
            val body = Serializer.kotlinxSerializationJson.encodeToString(
                com.tinyfish.jeekphoto.api.models.PairRequest.serializer(),
                com.tinyfish.jeekphoto.api.models.PairRequest(
                    code = uri.code,
                    deviceName = deviceName,
                    deviceId = normalizedDeviceId,
                    platform = "android",
                    role = "phone",
                ),
            )
            val attempts = mutableListOf<HostAttempt>()
            // Try LAN addresses first so pairing on the same LAN connects directly without hitting the WAN.
            val orderedHosts = orderPairingHosts(uri.hosts)
            for (host in orderedHosts) {
                try {
                    val request = Request.Builder()
                        .url("https://$host/api/v1/pair")
                        .post(body.toRequestBody("application/json".toMediaType()))
                        .build()
                    client.newCall(request).execute().use { response ->
                        when {
                            response.isSuccessful -> {
                                val paired = Serializer.kotlinxSerializationJson.decodeFromString(
                                    com.tinyfish.jeekphoto.api.models.PairResponse.serializer(),
                                    response.body.string(),
                                )
                                val lanHosts = paired.lanHosts?.map { it.trim() }?.filter { it.isNotEmpty() }?.distinct()
                                    ?: orderedHosts.filter(::isLanHost)
                                val publicHost = paired.publicHost?.trim().orEmpty().ifEmpty {
                                    orderedHosts.firstOrNull { !isLanHost(it) }.orEmpty()
                                }
                                return@withContext PairingOutcome(
                                    config = PairingConfig(
                                        serverName = paired.serverName.ifBlank { uri.serverName },
                                        hosts = orderPairingHosts(lanHosts + listOf(host) + orderedHosts),
                                        fingerprint = uri.fingerprint,
                                        token = paired.token,
                                        deviceId = paired.deviceId,
                                        lanHosts = lanHosts,
                                        publicHost = publicHost,
                                        serverDeviceId = paired.serverDeviceId.orEmpty(),
                                        meshId = paired.meshId.orEmpty(),
                                        meshKey = paired.meshKey.orEmpty(),
                                    ),
                                    meshDirectory = paired.meshDirectory.orEmpty(),
                                    meshRevoked = paired.meshRevoked.orEmpty(),
                                )
                            }
                            response.code == 403 -> {
                                val (detail, _) = ErrorDiagnostics.extractHttpErrorDetail(runCatching { response.body.string() }.getOrNull())
                                val diag = ErrorDiagnostics.formatCustom(
                                    summary = "二维码已失效或已被使用，请在电脑上重新生成。",
                                    operation = "扫码配对 (POST /api/v1/pair)",
                                    targetName = uri.serverName,
                                    host = host,
                                    reason = if (detail != null) "HTTP 403: $detail" else "HTTP 403",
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
                summary = "无法连接电脑完成配对${uri.serverName.takeIf { it.isNotBlank() }?.let { "（$it）" }.orEmpty()}",
                operation = "扫码配对 (POST /api/v1/pair)",
                targetName = uri.serverName,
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

    /**
     * Automatically authenticates to another PC server in the shared mesh without scanning any QR code,
     * using POST /api/v1/mesh/challenge + POST /api/v1/mesh/auth via JeekTools.Android MeshTrust.
     */
    suspend fun meshSwitch(
        current: PairingConfig,
        target: com.tinyfish.jeekphoto.data.MeshServerEntry,
        deviceName: String,
    ): PairingOutcome = withContext(Dispatchers.IO) {
        if (!MeshTrust.isValidHex64(current.meshKey)) {
            throw PairingException("尚未获得网内共享密钥，请先重新配对一次。")
        }
        if (!MeshTrust.isValidHex64(target.fingerprint) || target.allHosts.isEmpty()) {
            throw PairingException("目标服务器缺少有效地址或证书指纹。")
        }
        val deviceId = current.deviceId.takeIf { MeshTrust.isValidDeviceId(it) } ?: MeshTrust.generateIdHex()
        val client = pinnedClientBuilder(target.fingerprint)
            .connectTimeout(5, TimeUnit.SECONDS)
            .readTimeout(10, TimeUnit.SECONDS)
            .build()

        try {
            val attempts = mutableListOf<HostAttempt>()
            val orderedHosts = target.allHosts
            for (host in orderedHosts) {
                try {
                    val challengeBody = Serializer.kotlinxSerializationJson.encodeToString(
                        com.tinyfish.jeekphoto.api.models.MeshChallengeRequest.serializer(),
                        com.tinyfish.jeekphoto.api.models.MeshChallengeRequest(deviceId = deviceId),
                    )
                    val challengeReq = Request.Builder()
                        .url("https://$host/api/v1/mesh/challenge")
                        .post(challengeBody.toRequestBody("application/json".toMediaType()))
                        .build()
                    val challenge = client.newCall(challengeReq).execute().use { resp ->
                        when {
                            resp.isSuccessful -> Serializer.kotlinxSerializationJson.decodeFromString(
                                com.tinyfish.jeekphoto.api.models.MeshChallengeResponse.serializer(),
                                resp.body.string(),
                            )
                            resp.code == 403 -> {
                                val (detail, _) = ErrorDiagnostics.extractHttpErrorDetail(runCatching { resp.body.string() }.getOrNull())
                                val diag = ErrorDiagnostics.formatCustom(
                                    summary = "目标服务器已吊销本机访问权限。",
                                    operation = "切换目标电脑 (POST /api/v1/mesh/challenge)",
                                    targetName = target.name,
                                    host = host,
                                    reason = if (detail != null) "HTTP 403: $detail" else "HTTP 403",
                                )
                                throw DiagnosticPairingException(diag.summary, diag.details)
                            }
                            else -> {
                                val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail(runCatching { resp.body.string() }.getOrNull())
                                val msg = detail ?: snippet
                                attempts += HostAttempt(
                                    host = host,
                                    isLan = isLanHost(host),
                                    reason = if (msg != null) "challenge HTTP ${resp.code}: $msg" else "challenge HTTP ${resp.code}",
                                )
                                null
                            }
                        }
                    } ?: continue

                    val proof = MeshTrust.computeAuthProof(
                        meshKeyHex = current.meshKey,
                        nonce = challenge.nonce,
                        clientDeviceId = deviceId,
                        serverPin = target.fingerprint,
                        service = "jeekphoto",
                    )
                    val authBody = Serializer.kotlinxSerializationJson.encodeToString(
                        com.tinyfish.jeekphoto.api.models.MeshAuthRequest.serializer(),
                        com.tinyfish.jeekphoto.api.models.MeshAuthRequest(
                            deviceId = deviceId,
                            deviceName = deviceName,
                            nonce = challenge.nonce,
                            proof = proof,
                            platform = "android",
                            role = "phone",
                        ),
                    )
                    val authReq = Request.Builder()
                        .url("https://$host/api/v1/mesh/auth")
                        .post(authBody.toRequestBody("application/json".toMediaType()))
                        .build()
                    client.newCall(authReq).execute().use { resp ->
                        when {
                            resp.isSuccessful -> {
                                val authed = Serializer.kotlinxSerializationJson.decodeFromString(
                                    com.tinyfish.jeekphoto.api.models.MeshAuthResponse.serializer(),
                                    resp.body.string(),
                                )
                                val lanHosts = authed.lanHosts.map { it.trim() }.filter { it.isNotEmpty() }.distinct()
                                val pub = authed.publicHost?.trim().orEmpty()
                                return@withContext PairingOutcome(
                                    config = PairingConfig(
                                        serverName = authed.serverName.ifBlank { target.name },
                                        hosts = orderPairingHosts(lanHosts + listOf(host) + orderedHosts),
                                        fingerprint = target.fingerprint.uppercase(),
                                        token = authed.token,
                                        deviceId = authed.deviceId,
                                        lanHosts = lanHosts,
                                        publicHost = pub,
                                        serverDeviceId = authed.serverDeviceId,
                                        meshId = authed.meshId.ifBlank { current.meshId },
                                        meshKey = authed.meshKey?.takeIf { MeshTrust.isValidHex64(it) }?.lowercase() ?: current.meshKey,
                                    ),
                                    meshDirectory = authed.meshDirectory,
                                    meshRevoked = authed.meshRevoked,
                                )
                            }
                            resp.code == 403 -> {
                                val (detail, _) = ErrorDiagnostics.extractHttpErrorDetail(runCatching { resp.body.string() }.getOrNull())
                                val diag = ErrorDiagnostics.formatCustom(
                                    summary = "网内自动授权被拒绝，请确认两台设备属于同一网络。",
                                    operation = "切换目标电脑 (POST /api/v1/mesh/auth)",
                                    targetName = target.name,
                                    host = host,
                                    reason = if (detail != null) "HTTP 403: $detail" else "HTTP 403",
                                )
                                throw DiagnosticPairingException(diag.summary, diag.details)
                            }
                            else -> {
                                val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail(runCatching { resp.body.string() }.getOrNull())
                                val msg = detail ?: snippet
                                attempts += HostAttempt(
                                    host = host,
                                    isLan = isLanHost(host),
                                    reason = if (msg != null) "auth HTTP ${resp.code}: $msg" else "auth HTTP ${resp.code}",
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
                summary = "无法切换到目标电脑 ${target.name}",
                operation = "切换目标电脑 (Mesh 鉴权)",
                targetName = target.name,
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
}

open class PairingException(message: String) : Exception(message)
