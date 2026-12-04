package com.tinyfish.jeekphoto.net

import com.tinyfish.jeekphoto.api.apis.AppApi
import com.tinyfish.jeekphoto.api.apis.FoldersApi
import com.tinyfish.jeekphoto.api.apis.ImportsApi
import com.tinyfish.jeekphoto.api.apis.MediaApi
import com.tinyfish.jeekphoto.api.apis.PeopleApi
import com.tinyfish.jeekphoto.api.apis.SearchApi
import com.tinyfish.jeekphoto.api.apis.ServerApi
import com.tinyfish.jeekphoto.api.apis.SyncApi
import com.tinyfish.jeekphoto.api.apis.TimelineApi
import com.tinyfish.jeekphoto.api.infrastructure.Serializer
import com.tinyfish.jeekphoto.data.PairingConfig
import com.tinyfish.jeekphoto.data.Settings
import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.selects.select
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import okhttp3.Interceptor
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import retrofit2.Retrofit
import retrofit2.converter.kotlinx.serialization.asConverterFactory
import retrofit2.converter.scalars.ScalarsConverterFactory

/** Connection state shown in the UI. */
sealed interface ConnectionState {
    data object Connecting : ConnectionState
    data class Connected(val host: String) : ConnectionState
    data class Offline(val reason: String) : ConnectionState
}

/**
 * Everything that talks to the paired server. Requests are built against a placeholder host
 * and rewritten to whichever advertised address answers first (LAN at home, DDNS outside), so
 * image cache keys stay the same whichever way the phone reaches the server.
 */
class ServerConnection(
    val config: PairingConfig,
    private val settings: Settings,
    private val scope: CoroutineScope,
    val apiCache: OfflineApiCache,
) {
    private val selectMutex = Mutex()

    @Volatile
    private var currentHost: String? = null

    private val _state = MutableStateFlow<ConnectionState>(ConnectionState.Connecting)
    val state: StateFlow<ConnectionState> = _state

    /** Probes addresses without rewriting or retrying. */
    private val probeClient: OkHttpClient = pinnedClientBuilder(config.fingerprint)
        .connectTimeout(4, TimeUnit.SECONDS)
        .readTimeout(6, TimeUnit.SECONDS)
        .build()

    /** Shared by Retrofit, Coil and ExoPlayer, so they reuse one HTTP/2 connection. */
    val client: OkHttpClient = pinnedClientBuilder(config.fingerprint)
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
        .addConverterFactory(ScalarsConverterFactory.create())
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

    /** With [hdr], HDR photos get their Ultra HDR thumbnail (the "缩略图显示 HDR" setting). */
    fun thumbUrl(id: Long, version: Long, hdr: Boolean = false, rev: Int = 0) =
        "${BASE_URL}api/v1/media/$id/thumb?v=$version" + (if (hdr) "&hdr=true" else "") + revParam(rev)

    /** HDR previews got their own URL when they replaced SDR ones, before render counts existed. */
    fun previewUrl(id: Long, version: Long, hdr: Boolean, rev: Int = 0) =
        "${BASE_URL}api/v1/media/$id/preview?v=$version" + (if (hdr) "&hdr=1" else "") + revParam(rev)

    /** A face avatar; face ids are never reused, and [version] is the photo's. */
    fun faceThumbUrl(faceId: Long, version: Long) = "${BASE_URL}api/v1/faces/$faceId/thumb?v=$version"

    private fun revParam(rev: Int) = if (rev > 0) "&r=$rev" else ""
    fun originalUrl(id: Long, version: Long) = "${BASE_URL}api/v1/media/$id/original?v=$version"
    fun videoUrl(id: Long, version: Long) = "${BASE_URL}api/v1/media/$id/video?v=$version"

    private var loop: Job? = null

    /** Starts finding a reachable address, and keeps retrying every 10 seconds while offline. */
    fun connect() {
        loop?.cancel()
        loop = scope.launch(Dispatchers.IO) {
            runCatching { selectHost(force = false) }
            while (true) {
                kotlinx.coroutines.delay(10_000)
                if (_state.value is ConnectionState.Offline) runCatching { selectHost(force = true) }
            }
        }
    }

    /** Stops retrying; the connection is being replaced. */
    fun close() {
        loop?.cancel()
    }

    /** Re-races the addresses, e.g. after the network changed. */
    fun reconnect() {
        currentHost = null
        _state.value = ConnectionState.Connecting
        connect()
    }

    /**
     * Races every advertised address (the last good one gets a head start) and keeps the first
     * that answers /status with this phone's token.
     */
    suspend fun selectHost(force: Boolean): String = selectMutex.withLock {
        currentHost?.takeIf { !force }?.let { return it }
        _state.value = ConnectionState.Connecting
        val last = settings.lastHost()
        val ordered = (listOfNotNull(last) + config.allHosts).distinct()
        val winner = withContext(Dispatchers.IO) { race(ordered) }
        if (winner == null) {
            _state.value = ConnectionState.Offline("无法连接服务器 ${config.serverName}")
            throw IOException("No server address is reachable: ${ordered.joinToString()}")
        }
        currentHost = winner
        _state.value = ConnectionState.Connected(winner)
        if (winner != last) settings.setLastHost(winner)
        winner
    }

    private suspend fun race(hosts: List<String>): String? = coroutineScope {
        if (hosts.isEmpty()) return@coroutineScope null
        val attempts = hosts.mapIndexed { index, host ->
            async {
                // Give earlier addresses a small head start so a working LAN address wins ties.
                kotlinx.coroutines.delay(index * 150L)
                if (probe(host)) host else null
            }
        }
        val result = withTimeoutOrNull(10_000) {
            var found: String? = null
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

    private fun probe(host: String): Boolean = try {
        val request = Request.Builder()
            .url("https://$host/api/v1/status")
            .header("Authorization", "Bearer ${config.token}")
            .build()
        probeClient.newCall(request).execute().use { it.isSuccessful }
    } catch (_: Exception) {
        false
    }

    private inner class HostRewriteInterceptor : Interceptor {
        override fun intercept(chain: Interceptor.Chain): Response {
            val original = chain.request()
            if (original.url.host != PLACEHOLDER_HOST) return chain.proceed(original)

            // While offline, fail at once (offline copies take over); the background loop and
            // network changes reconnect, instead of every request racing the addresses again.
            if (currentHost == null && _state.value is ConnectionState.Offline) throw IOException("Offline")
            val host = currentHost ?: runBlocking { selectHost(force = false) }
            try {
                return chain.proceed(rewrite(original, host))
            } catch (e: IOException) {
                if (chain.call().isCanceled()) throw e
                // The address stopped working (left home Wi-Fi, server restarted): race again once.
                val next = runBlocking { runCatching { selectHost(force = true) }.getOrNull() } ?: throw e
                if (next == host) throw e
                return chain.proceed(rewrite(original, next))
            }
        }

        private fun rewrite(request: Request, hostPort: String): Request {
            val host = hostPort.substringBeforeLast(':')
            val port = hostPort.substringAfterLast(':').toIntOrNull() ?: 443
            return request.newBuilder()
                .url(request.url.newBuilder().host(host).port(port).build())
                .header("Authorization", "Bearer ${config.token}")
                .build()
        }
    }

    companion object {
        const val PLACEHOLDER_HOST = "jeekphoto.invalid"
        const val BASE_URL = "https://$PLACEHOLDER_HOST/"
    }
}

/** Exchanges the one-time code of a pairing QR code for this phone's token. */
object PairingClient {
    suspend fun pair(uri: com.tinyfish.jeekphoto.data.PairingUri, deviceName: String): PairingConfig = withContext(Dispatchers.IO) {
        val client = pinnedClientBuilder(uri.fingerprint)
            .connectTimeout(5, TimeUnit.SECONDS)
            .readTimeout(10, TimeUnit.SECONDS)
            .build()
        val body = Serializer.kotlinxSerializationJson.encodeToString(
            com.tinyfish.jeekphoto.api.models.PairRequest.serializer(),
            com.tinyfish.jeekphoto.api.models.PairRequest(code = uri.code, deviceName = deviceName),
        )
        var lastError: Exception? = null
        // The code works once, so try addresses one after another rather than racing them.
        for (host in uri.hosts) {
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
                            return@withContext PairingConfig(
                                serverName = paired.serverName.ifBlank { uri.serverName },
                                hosts = listOf(host) + uri.hosts.filter { it != host },
                                fingerprint = uri.fingerprint,
                                token = paired.token,
                                deviceId = paired.deviceId,
                            )
                        }
                        response.code == 403 -> throw PairingException("二维码已失效或已被使用，请在电脑上重新生成。")
                        else -> lastError = IOException("HTTP ${response.code} from $host")
                    }
                }
            } catch (e: PairingException) {
                throw e
            } catch (e: Exception) {
                lastError = e
            }
        }
        throw PairingException("连接不上服务器（${uri.hosts.joinToString()}）：${lastError?.message ?: "未知错误"}")
    }
}

class PairingException(message: String) : Exception(message)

/** Runs [block] for every item concurrently; used for prefetching. */
suspend fun <T> parallel(items: List<T>, block: suspend (T) -> Unit) = coroutineScope {
    items.map { async { block(it) } }.awaitAll()
}
