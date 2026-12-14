package com.tinyfish.jeekphoto.data

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.net.LanDiscovery
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject

/** Debug-only LAN discovery and 2-digit pairing test controller. Absent from Release builds. */
class LanPairingDebugReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val pending = goAsync()
        val mode = intent.getStringExtra("mode") ?: "status"
        val value = intent.getStringExtra("value")
        CoroutineScope(Dispatchers.IO).launch {
            try {
                val app = context.applicationContext as JeekPhotoApp
                val coordinator = app.lanPairing
                var actionTriggered: Boolean? = null

                when (mode) {
                    "set_target" -> {
                        val trimmed = value?.trim().orEmpty()
                        if (trimmed.isEmpty()) {
                            coordinator.setDebugTarget(null, LanDiscovery.DEFAULT_PORT)
                        } else {
                            val parts = trimmed.split(":")
                            val host = parts[0].trim()
                            val port = parts.getOrNull(1)?.trim()?.toIntOrNull() ?: LanDiscovery.DEFAULT_PORT
                            coordinator.setDebugTarget(host, port)
                        }
                    }
                    "foreground_check" -> {
                        actionTriggered = coordinator.onAppForegrounded()
                    }
                    "scan" -> {
                        coordinator.scanManually()
                        actionTriggered = true
                    }
                    "accept" -> {
                        val state = coordinator.uiState.value
                        if (state is LanPairingUiState.PromptConnect) {
                            coordinator.acceptPrompt(state.server)
                            actionTriggered = true
                        } else {
                            actionTriggered = false
                        }
                    }
                    "reject" -> {
                        val state = coordinator.uiState.value
                        if (state is LanPairingUiState.PromptConnect) {
                            coordinator.rejectPrompt(state.server)
                            actionTriggered = true
                        } else {
                            actionTriggered = false
                        }
                    }
                    "cancel" -> {
                        coordinator.cancelPairing()
                        actionTriggered = true
                    }
                    "reset_ignored" -> {
                        coordinator.resetIgnoredAndRescan()
                        actionTriggered = true
                    }
                    "set_cooldown" -> {
                        val parsed = value?.trim()?.takeIf { it.isNotEmpty() }?.toLongOrNull()
                        coordinator.setCooldownMsForTesting(parsed)
                    }
                    "reset_cooldown" -> {
                        coordinator.resetCooldown()
                    }
                    "unpair" -> {
                        app.unpair()
                        coordinator.resetCooldown()
                    }
                    "status" -> Unit
                }

                val uiState = coordinator.uiState.value
                val ignored = app.settings.currentIgnoredLanServers()
                val pairing = app.settings.currentPairing()
                val ignoredJson = JSONArray().apply {
                    for (item in ignored) {
                        put(
                            JSONObject()
                                .put("serverId", item.serverId)
                                .put("name", item.name)
                        )
                    }
                }

                val out = JSONObject()
                    .put("mode", mode)
                    .put("uiState", uiState::class.simpleName ?: "Unknown")
                    .put("isScanning", coordinator.isScanning.value)
                    .put("lastScanMessage", coordinator.lastScanMessage.value ?: JSONObject.NULL)
                    .put("isPaired", pairing != null)
                    .put("pairedServerName", pairing?.serverName ?: JSONObject.NULL)
                    .put("pairedServerDeviceId", pairing?.serverDeviceId ?: JSONObject.NULL)
                    .put("ignoredCount", ignored.size)
                    .put("ignoredServers", ignoredJson)
                    .put("cooldownMs", coordinator.cooldownMs)
                    .put("cooldownRemainingMs", coordinator.cooldownRemainingMs())
                    .put("autoCheckCount", coordinator.autoCheckCount)
                    .put("cooldownSkipCount", coordinator.cooldownSkipCount)
                    .put("lastSkipReason", coordinator.lastSkipReason ?: JSONObject.NULL)
                    .put("debugTargetHost", coordinator.debugTargetHost ?: JSONObject.NULL)
                    .put("debugTargetPort", coordinator.debugTargetPort)

                if (actionTriggered != null) out.put("triggered", actionTriggered)

                when (uiState) {
                    is LanPairingUiState.PromptConnect -> {
                        out.put("promptServerName", uiState.server.name)
                        out.put("promptServerId", uiState.server.serverId)
                        out.put("alreadyPairedOther", uiState.alreadyPairedOther)
                    }
                    is LanPairingUiState.Requesting -> {
                        out.put("promptServerName", uiState.server.name)
                    }
                    is LanPairingUiState.WaitingDesktopConfirm -> {
                        out.put("promptServerName", uiState.server.name)
                        out.put("code", uiState.code)
                        out.put("remainingSeconds", uiState.remainingSeconds)
                    }
                    is LanPairingUiState.ResultError -> {
                        out.put("promptServerName", uiState.server.name)
                        out.put("errorMessage", uiState.message)
                    }
                    LanPairingUiState.Idle -> Unit
                }

                pending.resultCode = 0
                pending.resultData = out.toString()
            } catch (e: Exception) {
                pending.resultCode = 1
                pending.resultData = JSONObject().put("error", e.message ?: e.toString()).toString()
            } finally {
                pending.finish()
            }
        }
    }
}
