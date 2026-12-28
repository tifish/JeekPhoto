package com.tinyfish.jeekphoto.data

import com.tinyfish.jeekphoto.api.models.MeshPeerDto
import com.tinyfish.jeekphoto.api.models.MeshRevocationDto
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
import org.json.JSONArray
import org.json.JSONObject

/** Snapshot pushed by the server over GET /api/v1/mesh/events SSE whenever the mesh changes. */
data class MeshSseSnapshot(
    val meshId: String,
    val serverDeviceId: String,
    val serverName: String,
    val directory: List<MeshPeerDto>,
    val revoked: List<MeshRevocationDto>,
)

/**
 * Passive HTTP/2 Server-Sent Events listener for real-time mesh desktop directory and revocation
 * updates (/api/v1/mesh/events). Runs whenever the phone is connected to a paired desktop server,
 * independent of whether photo sync is enabled.
 */
class MeshEventClient(
    private val scope: CoroutineScope,
    private val onMeshSnapshot: (MeshSseSnapshot) -> Unit,
    private val onDeviceRevoked: (revoked: List<MeshRevocationDto>) -> Unit,
) {
    private val lock = Any()
    private var job: Job? = null
    private var activeConnection: ServerConnection? = null
    private var activeHost: String? = null

    @Volatile
    private var activeCall: Call? = null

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
                            .url("${ServerConnection.BASE_URL}api/v1/mesh/events")
                            .header("Accept", "text/event-stream")
                            .build(),
                    )
                    activeCall = call
                    try {
                        call.execute().use { response ->
                            when {
                                response.isSuccessful -> {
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
                                response.code == 401 -> {
                                    onDeviceRevoked(emptyList())
                                    return@launch
                                }
                            }
                        }
                    } catch (e: CancellationException) {
                        throw e
                    } catch (_: Exception) {
                        // Network drop or server restart; retry with exponential backoff.
                    } finally {
                        if (activeCall === call) activeCall = null
                    }
                    delay(backoffMs)
                    backoffMs = (backoffMs * 2).coerceAtMost(60_000L)
                }
            }
        }
    }

    fun stop() {
        synchronized(lock) { stopLocked() }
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
                "mesh" -> {
                    val meshId = obj.optString("meshId", "")
                    val serverDeviceId = obj.optString("serverDeviceId", "")
                    val serverName = obj.optString("serverName", "")
                    val directory = parseDirectory(obj.optJSONArray("directory"))
                    val revoked = parseRevoked(obj.optJSONArray("revoked"))
                    onMeshSnapshot(
                        MeshSseSnapshot(
                            meshId = meshId,
                            serverDeviceId = serverDeviceId,
                            serverName = serverName,
                            directory = directory,
                            revoked = revoked,
                        ),
                    )
                }
                "revoked" -> {
                    onDeviceRevoked(parseRevoked(obj.optJSONArray("revoked")))
                }
            }
        } catch (_: Throwable) {}
    }

    private fun parseDirectory(array: JSONArray?): List<MeshPeerDto> {
        if (array == null) return emptyList()
        val list = ArrayList<MeshPeerDto>(array.length())
        for (i in 0 until array.length()) {
            val item = array.optJSONObject(i) ?: continue
            val lanArr = item.optJSONArray("lanHosts")
            val lanHosts = if (lanArr != null) {
                List(lanArr.length()) { idx -> lanArr.optString(idx) }.filter { it.isNotBlank() }
            } else {
                emptyList()
            }
            val pub = item.optString("publicHost", "").takeIf { it.isNotBlank() && it != "null" }
            val introducer = item.optString("introducedBy", "").takeIf { it.isNotBlank() && it != "null" }
            list += MeshPeerDto(
                deviceId = item.optString("deviceId", ""),
                name = item.optString("name", ""),
                platform = item.optString("platform", "windows"),
                role = item.optString("role", "server"),
                fingerprint = item.optString("fingerprint", ""),
                lanHosts = lanHosts,
                publicHost = pub,
                updatedAtMs = item.optLong("updatedAtMs", 0L),
                introducedBy = introducer,
            )
        }
        return list
    }

    private fun parseRevoked(array: JSONArray?): List<MeshRevocationDto> {
        if (array == null) return emptyList()
        val list = ArrayList<MeshRevocationDto>(array.length())
        for (i in 0 until array.length()) {
            val item = array.optJSONObject(i) ?: continue
            val id = item.optString("deviceId", "")
            val ts = item.optLong("revokedAtMs", 0L)
            if (id.isNotBlank() && ts > 0L) {
                list += MeshRevocationDto(deviceId = id, revokedAtMs = ts)
            }
        }
        return list
    }
}
