package com.tinyfish.jeekphoto.data

import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.net.ConnectionState
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.net.shouldRestartEventStream
import java.io.BufferedReader
import java.io.InputStreamReader
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import okhttp3.Call
import okhttp3.Request
import org.json.JSONObject

/** Live remote change event pushed over SSE, optionally carrying an inline delta for small changes. */
data class RemoteSyncChangeEvent(
    val category: SyncCategory,
    val revision: Long,
    val baseRevision: Long = 0L,
    val hasInlineDelta: Boolean = false,
    val upserted: List<RemoteSyncItem> = emptyList(),
    val deleted: List<String> = emptyList(),
)

/**
 * Passive HTTP/2 Server-Sent Events listener for PC FileSystemWatcher changes (/api/v1/sync/events).
 * Stays idempotently attached across Wi-Fi RSSI updates, caches PC's current category revisions in
 * memory so phone-side uploads don't even need GET /sync/config, and receives inline deltas for
 * small PC edits so the phone doesn't even need GET /sync/manifest.
 */
class SyncEventClient(
    private val scope: CoroutineScope,
    private val onInit: (categories: List<LiveRemoteCategory>, phoneSyncEnabled: Boolean, photoRootConfigured: Boolean?) -> Unit,
    private val onRemoteChange: (event: RemoteSyncChangeEvent) -> Unit,
    private val onDisconnect: () -> Unit,
) {
    private val lock = Any()
    private var job: Job? = null
    private var activeConnection: ServerConnection? = null
    private var activeHost: String? = null
    @Volatile
    private var activeCall: Call? = null

    /** Idempotent on the same connection and host; restarts when switching routes (e.g. WAN -> LAN). */
    fun start(
        connection: ServerConnection,
        host: String? = (connection.state.value as? ConnectionState.Connected)?.host,
    ) {
        synchronized(lock) {
            if (!shouldRestartEventStream(activeConnection, activeHost, connection, host, job?.isActive == true)) return
            stopLocked()
            activeConnection = connection
            activeHost = host
            val sseClient = connection.client.newBuilder()
                .readTimeout(0, TimeUnit.MILLISECONDS)
                .build()
            job = scope.launch(Dispatchers.IO) {
                var backoffMs = 5_000L
                while (isActive) {
                    val call = sseClient.newCall(
                        Request.Builder()
                            .url("${ServerConnection.BASE_URL}api/v1/sync/events")
                            .header("Accept", "text/event-stream")
                            .build(),
                    )
                    activeCall = call
                    try {
                        call.execute().use { response ->
                            if (response.isSuccessful) {
                                backoffMs = 5_000L
                                val reader = BufferedReader(InputStreamReader(response.body.byteStream(), Charsets.UTF_8))
                                var eventType = ""
                                while (isActive) {
                                    val line = reader.readLine() ?: break
                                    when {
                                        line.startsWith("event:") -> eventType = line.removePrefix("event:").trim()
                                        line.startsWith("data:") -> handleEvent(eventType, line.removePrefix("data:").trim())
                                        line.isEmpty() -> eventType = ""
                                    }
                                }
                            }
                        }
                    } catch (e: CancellationException) {
                        throw e
                    } catch (_: Exception) {
                        // Network dropped or server restarted; clear cached live state and retry with backoff.
                    } finally {
                        if (activeCall === call) activeCall = null
                        onDisconnect()
                    }
                    delay(backoffMs)
                    backoffMs = (backoffMs * 2).coerceAtMost(60_000L)
                }
            }
        }
    }

    fun stop() {
        synchronized(lock) { stopLocked() }
        onDisconnect()
    }

    private fun stopLocked() {
        activeConnection = null
        activeHost = null
        activeCall?.cancel()
        activeCall = null
        job?.cancel()
        job = null
    }

    private fun handleEvent(eventType: String, data: String) {
        if (data.isBlank()) return
        try {
            val obj = JSONObject(data)
            when (eventType) {
                "change" -> {
                    val cat = parseCategory(obj.optString("category")) ?: return
                    val rev = obj.optLong("revision", 0L)
                    if (rev <= 0L) return
                    val baseRev = obj.optLong("baseRevision", 0L)
                    val hasInline = obj.optBoolean("hasInlineDelta", false)
                    val upserted = ArrayList<RemoteSyncItem>()
                    val deleted = ArrayList<String>()
                    if (hasInline) {
                        obj.optJSONArray("upserted")?.let { arr ->
                            for (i in 0 until arr.length()) {
                                val item = arr.optJSONObject(i) ?: continue
                                val name = item.optString("fileName", "").trim()
                                if (name.isEmpty()) continue
                                upserted += RemoteSyncItem(
                                    fileName = name,
                                    size = item.optLong("size", 0L),
                                    lastModifiedMs = item.optLong("lastModifiedMs", 0L),
                                )
                            }
                        }
                        obj.optJSONArray("deleted")?.let { arr ->
                            for (i in 0 until arr.length()) {
                                val name = arr.optString(i, "").trim()
                                if (name.isNotEmpty()) deleted += name
                            }
                        }
                    }
                    onRemoteChange(
                        RemoteSyncChangeEvent(
                            category = cat,
                            revision = rev,
                            baseRevision = baseRev,
                            hasInlineDelta = hasInline,
                            upserted = upserted,
                            deleted = deleted,
                        ),
                    )
                }
                "init", "config" -> {
                    val phoneSyncEnabled = if (obj.has("phoneSyncEnabled")) {
                        obj.optBoolean("phoneSyncEnabled", true)
                    } else {
                        obj.optBoolean("syncEnabled", true)
                    }
                    val photoRootConfigured = if (obj.has("photoRootConfigured")) {
                        obj.optBoolean("photoRootConfigured", true)
                    } else {
                        null
                    }
                    val categories = obj.optJSONArray("categories") ?: return
                    val list = ArrayList<LiveRemoteCategory>(categories.length())
                    for (i in 0 until categories.length()) {
                        val item = categories.optJSONObject(i) ?: continue
                        val cat = parseCategory(item.optString("category")) ?: continue
                        list += LiveRemoteCategory(
                            category = cat,
                            configured = item.optBoolean("configured"),
                            directoryExists = item.optBoolean("directoryExists"),
                            directoryKey = item.optString("directoryKey", ""),
                            revision = item.optLong("revision", 0L),
                            markerValid = item.optBoolean("markerValid", true),
                        )
                    }
                    onInit(list, phoneSyncEnabled, photoRootConfigured)
                }
            }
        } catch (_: Throwable) {}
    }

    private fun parseCategory(name: String): SyncCategory? = when (name) {
        "Photos" -> SyncCategory.PHOTOS
        "Screenshots" -> SyncCategory.SCREENSHOTS
        else -> null
    }
}
