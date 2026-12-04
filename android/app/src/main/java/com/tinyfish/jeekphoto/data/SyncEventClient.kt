package com.tinyfish.jeekphoto.data

import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.net.ServerConnection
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

/**
 * Passive HTTP/2 Server-Sent Events listener for PC FileSystemWatcher changes (/api/v1/sync/events).
 * Stays idempotently attached across Wi-Fi RSSI updates, caches PC's current category revisions in
 * memory so phone-side uploads don't even need GET /sync/config, and triggers sync only when PC
 * actually reports a newer revision.
 */
class SyncEventClient(
    private val scope: CoroutineScope,
    private val onInit: (categories: List<LiveRemoteCategory>) -> Unit,
    private val onRemoteChange: (category: SyncCategory, revision: Long) -> Unit,
    private val onDisconnect: () -> Unit,
) {
    private var job: Job? = null
    private var activeConnection: ServerConnection? = null
    @Volatile
    private var activeCall: Call? = null

    /** Idempotent: does not restart if already listening on the same connection. */
    fun start(connection: ServerConnection) {
        if (activeConnection === connection && job?.isActive == true) return
        stop()
        activeConnection = connection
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

    fun stop() {
        activeConnection = null
        activeCall?.cancel()
        activeCall = null
        job?.cancel()
        job = null
        onDisconnect()
    }

    private fun handleEvent(eventType: String, data: String) {
        if (data.isBlank()) return
        runCatching {
            val obj = JSONObject(data)
            when (eventType) {
                "change" -> {
                    val cat = parseCategory(obj.optString("category")) ?: return
                    val rev = obj.optLong("revision", 0L)
                    if (rev > 0L) onRemoteChange(cat, rev)
                }
                "init" -> {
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
                        )
                    }
                    onInit(list)
                }
            }
        }
    }

    private fun parseCategory(name: String): SyncCategory? = when (name) {
        "Photos" -> SyncCategory.PHOTOS
        "Screenshots" -> SyncCategory.SCREENSHOTS
        else -> null
    }
}
