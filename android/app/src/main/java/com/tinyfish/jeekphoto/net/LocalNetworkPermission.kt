package com.tinyfish.jeekphoto.net

import android.Manifest
import android.annotation.SuppressLint
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.content.ContextCompat

/**
 * Android 17 (API 37 / CINNAMON_BUN) revokes the split auto-grant for ACCESS_LOCAL_NETWORK as soon
 * as an app declares the permission in AndroidManifest.xml, even when targetSdk is still 36.
 * Always check the runtime grant on API 37+ instead of short-circuiting on targetSdkVersion.
 */
@SuppressLint("InlinedApi")
const val LOCAL_NETWORK_PERMISSION: String = Manifest.permission.ACCESS_LOCAL_NETWORK

fun isLocalNetworkPermissionRequired(sdkInt: Int = Build.VERSION.SDK_INT): Boolean =
    sdkInt >= Build.VERSION_CODES.CINNAMON_BUN

fun hasLocalNetworkPermission(sdkInt: Int, granted: Boolean): Boolean =
    !isLocalNetworkPermissionRequired(sdkInt) || granted

fun hasLocalNetworkPermission(context: Context): Boolean {
    if (!isLocalNetworkPermissionRequired()) return true
    return ContextCompat.checkSelfPermission(context, LOCAL_NETWORK_PERMISSION) ==
        PackageManager.PERMISSION_GRANTED
}

/**
 * Returns true when an SSE listener must (re)start: either the ServerConnection changed, the active
 * host switched (e.g. silent WAN -> LAN switchback), or the previous coroutine is no longer active.
 */
internal fun shouldRestartEventStream(
    activeConnection: Any?,
    activeHost: String?,
    targetConnection: Any,
    targetHost: String?,
    isJobActive: Boolean,
): Boolean {
    if (!isJobActive) return true
    if (activeConnection !== targetConnection) return true
    val current = activeHost?.trim().orEmpty()
    val next = targetHost?.trim().orEmpty()
    return !current.equals(next, ignoreCase = true)
}
