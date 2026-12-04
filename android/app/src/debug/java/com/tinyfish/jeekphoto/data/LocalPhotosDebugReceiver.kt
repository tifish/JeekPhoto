package com.tinyfish.jeekphoto.data

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import com.tinyfish.jeekphoto.JeekPhotoApp
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject

/** Debug-only aggregate probe. Explicit whitelist excludes file URIs and credentials. */
class LocalPhotosDebugReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val pending = goAsync()
        val mode = intent.getStringExtra("mode") ?: "status"
        CoroutineScope(Dispatchers.IO).launch {
            try {
                val app = context.applicationContext as JeekPhotoApp
                val settings = Settings(context)
                when (mode) {
                    "force_cellular" -> app.forceMeteredForTesting = true
                    "normal_network" -> {
                        app.forceMeteredForTesting = false
                        app.moveQueue.schedulePendingWork(canSilentDeleteAwaiting = canManageMedia())
                    }
                    "clear_move_queue" -> app.moveQueue.clearAll()
                    "reset_permission_prompt" -> settings.setSilentDeletePromptDismissed(false)
                }
                val custom = settings.localAlbums.first()
                val silentDeletePromptDismissed = settings.silentDeletePromptDismissed.first()
                val jobs = app.moveQueue.jobs.value
                val hiddenUris = hiddenUrisOf(jobs)
                pending.resultData = JSONObject().apply {
                    put("fullAccess", LocalPhotos.fullAccess(context))
                    put("hasAccess", LocalPhotos.hasAccess(context))
                    put("canManageMedia", canManageMedia())
                    put("silentDeletePromptDismissed", silentDeletePromptDismissed)
                    put("isUnmetered", app.isUnmetered())
                    put("forceMeteredForTesting", app.forceMeteredForTesting)
                    put("customAlbumCount", custom.size)
                    put("moveQueue", JSONObject().apply {
                        put("paused", app.moveQueue.paused.value)
                        put("totalJobs", jobs.size)
                        put("activeJobs", jobs.count { it.isActive })
                        put("hiddenCount", hiddenUris.size)
                        put("jobs", JSONArray().apply {
                            jobs.forEach { job ->
                                put(JSONObject().apply {
                                    put("targetPath", job.targetPath)
                                    put("status", job.status.name)
                                    put("wifiOnly", job.wifiOnly)
                                    put("uploaded", job.uploadedCount)
                                    put("fromSync", job.fromSyncCount)
                                    put("deleted", job.deletedCount)
                                    put("total", job.totalCount)
                                    if (!job.error.isNullOrBlank()) put("error", job.error)
                                })
                            }
                        })
                    })
                    put("albums", JSONArray().apply {
                        (LocalPhotos.defaults + custom).forEach { album ->
                            put(JSONObject().apply {
                                put("name", album.name)
                                try {
                                    val photos = LocalPhotos.load(context, album.id)
                                    put("count", photos.size)
                                    put("visibleCount", photos.count { it.uri.toString() !in hiddenUris })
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
