package com.tinyfish.jeekphoto.data

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.SyncCategory
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject

/** Debug-only sync probe and test controller. Absent from Release builds. */
class SyncDebugReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val pending = goAsync()
        val mode = intent.getStringExtra("mode") ?: "status"
        CoroutineScope(Dispatchers.IO).launch {
            try {
                val app = context.applicationContext as JeekPhotoApp
                val settings = app.settings
                when (mode) {
                    "enable_all" -> {
                        settings.setSyncPhotos(true)
                        settings.setSyncScreenshots(true)
                        app.refreshSyncSchedule(triggerImmediate = false)
                    }
                    "enable_photos" -> {
                        settings.setSyncPhotos(true)
                        settings.setSyncScreenshots(false)
                        app.refreshSyncSchedule(triggerImmediate = false)
                    }
                    "enable_screenshots" -> {
                        settings.setSyncPhotos(false)
                        settings.setSyncScreenshots(true)
                        app.refreshSyncSchedule(triggerImmediate = false)
                    }
                    "disable_all" -> {
                        settings.setSyncPhotos(false)
                        settings.setSyncScreenshots(false)
                        app.refreshSyncSchedule(triggerImmediate = false)
                    }
                    "wifi_only_on" -> {
                        settings.setSyncWifiOnly(true)
                        app.refreshSyncSchedule(triggerImmediate = false)
                    }
                    "wifi_only_off" -> {
                        settings.setSyncWifiOnly(false)
                        app.refreshSyncSchedule(triggerImmediate = false)
                    }
                    "sync_now" -> {
                        app.scheduleSyncIfEnabled(manual = true, allowMeteredOnce = false)
                    }
                    "sync_now_metered" -> {
                        app.scheduleSyncIfEnabled(manual = true, allowMeteredOnce = true)
                    }
                    "clear_sync_state" -> {
                        app.photoSync.clearAll()
                    }
                    "set_excluded_wifis" -> {
                        val raw = intent.getStringExtra("value").orEmpty()
                        val list = raw.split(',', '\n').map { it.trim() }.filter { it.isNotEmpty() }
                        settings.setSyncExcludedWifis(list)
                        app.refreshSyncSchedule(triggerImmediate = false)
                    }
                    "set_mock_wifi" -> {
                        val raw = intent.getStringExtra("value")?.trim().orEmpty()
                        app.mockWifiSsidForTesting = raw.ifEmpty { null }
                        if (raw.isNotEmpty()) settings.recordKnownWifiSsid(raw)
                        app.refreshSyncSchedule(triggerImmediate = false)
                    }
                }

                val deviceId = app.connection.value?.config?.deviceId?.ifBlank { "default" } ?: "default"
                val st = app.photoSync.status.value
                val currentSsid = app.currentWifiSsid()
                val excludedWifis = settings.syncExcludedWifisNow()
                val knownWifis = settings.knownWifiSsidsNow()
                pending.resultData = JSONObject().apply {
                    put("syncPhotos", settings.syncPhotosNow())
                    put("syncScreenshots", settings.syncScreenshotsNow())
                    put("syncWifiOnly", settings.syncWifiOnlyNow())
                    put("isUnmetered", app.isUnmetered())
                    put("isOnWifi", app.isOnWifi())
                    if (currentSsid != null) put("currentWifiSsid", currentSsid)
                    put("excludedWifiSsids", JSONArray(excludedWifis))
                    put("knownWifiSsids", JSONArray(knownWifis))
                    put("state", st.state.name)
                    put("hasBanner", st.hasBanner)
                    put("showCompletionBanner", st.showCompletionBanner)
                    if (!st.blockedWifiSsid.isNullOrBlank()) put("blockedWifiSsid", st.blockedWifiSsid)
                    put("phase", st.phase)
                    put("done", st.done)
                    put("total", st.total)
                    put("uploaded", st.uploaded)
                    put("downloaded", st.downloaded)
                    put("deletedRemote", st.deletedRemote)
                    put("deletedLocal", st.deletedLocal)
                    put("pendingLocalDeletes", st.pendingLocalDeletes.size)
                    put("photosBaselineCount", app.photoSync.baselineCount(deviceId, SyncCategory.PHOTOS))
                    put("screenshotsBaselineCount", app.photoSync.baselineCount(deviceId, SyncCategory.SCREENSHOTS))
                    if (!st.lastSummary.isNullOrBlank()) put("lastSummary", st.lastSummary)
                    if (!st.error.isNullOrBlank()) put("error", st.error)
                }.toString()
                pending.resultCode = 0
            } catch (e: Exception) {
                pending.resultCode = 1
                pending.resultData = "Sync probe failed: ${e.message}"
            } finally {
                pending.finish()
            }
        }
    }
}
