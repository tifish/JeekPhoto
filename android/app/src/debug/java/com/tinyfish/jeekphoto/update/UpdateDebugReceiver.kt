package com.tinyfish.jeekphoto.update

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import org.json.JSONObject

/** Invoked through the tray's Debug MCP; never returns preferences, credentials or callback tokens. */
class UpdateDebugReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        when (intent.getStringExtra("mode") ?: "status") {
            "require_confirmation" -> AppUpdater.forceConfirmationForTesting = true
            "normal" -> AppUpdater.forceConfirmationForTesting = false
            "status" -> Unit
            else -> { resultCode = 1; resultData = "Unknown mode"; return }
        }
        val state = AppUpdater.state.value
        resultData = JSONObject().apply {
            put("versionCode", AppUpdater.currentVersion)
            put("state", state.javaClass.simpleName)
            put("lastInstallStatus", AppUpdater.lastInstallStatus ?: JSONObject.NULL)
            put("forceConfirmation", AppUpdater.forceConfirmationForTesting)
            put("canInstall", context.packageManager.canRequestPackageInstalls())
            put("pendingRecord", context.getSharedPreferences("app_update_install", Context.MODE_PRIVATE).contains("session"))
            put("activeSessions", context.packageManager.packageInstaller.mySessions.size)
            put("cachedApks", context.cacheDir.resolve("updates").listFiles()?.size ?: 0)
        }.toString()
        resultCode = 0
    }
}
