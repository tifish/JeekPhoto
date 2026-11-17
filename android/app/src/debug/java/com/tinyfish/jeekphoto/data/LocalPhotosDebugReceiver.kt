package com.tinyfish.jeekphoto.data

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject

/** Debug-only, read-only aggregate probe. Explicit whitelist excludes file URIs and credentials. */
class LocalPhotosDebugReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val pending = goAsync()
        CoroutineScope(Dispatchers.IO).launch {
            try {
                val custom = Settings(context).localAlbums.first()
                pending.resultData = JSONObject().apply {
                    put("fullAccess", LocalPhotos.fullAccess(context))
                    put("hasAccess", LocalPhotos.hasAccess(context))
                    put("customAlbumCount", custom.size)
                    put("albums", JSONArray().apply {
                        (LocalPhotos.defaults + custom).forEach { album ->
                            put(JSONObject().apply {
                                put("name", album.name)
                                try {
                                    val photos = LocalPhotos.load(context, album.id)
                                    put("count", photos.size)
                                    put("days", JSONArray().apply {
                                        photos.groupingBy { it.day }.eachCount().entries.take(30).forEach { (day, count) ->
                                            put(JSONObject().put("day", day).put("count", count))
                                        }
                                    })
                                    put("sortedDescending", photos.zipWithNext().all { (a, b) -> a.takenAt >= b.takenAt })
                                } catch (_: Exception) { put("error", "unreadable") }
                            })
                        }
                    })
                }.toString()
                pending.resultCode = 0
            } catch (_: Exception) {
                pending.resultCode = 1
                pending.resultData = "Local photo probe failed"
            } finally { pending.finish() }
        }
    }
}
