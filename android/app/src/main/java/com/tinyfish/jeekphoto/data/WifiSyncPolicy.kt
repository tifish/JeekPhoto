package com.tinyfish.jeekphoto.data

import android.Manifest
import android.annotation.SuppressLint
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.location.LocationManager
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.Uri
import android.net.wifi.WifiInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.provider.Settings as AndroidSettings
import androidx.core.content.ContextCompat
import java.util.Locale

sealed class SyncNetworkBlock {
    data object None : SyncNetworkBlock()
    data object WaitingWifi : SyncNetworkBlock()
    data class ExcludedWifi(val ssid: String) : SyncNetworkBlock()
}

enum class WifiCandidateSource(val label: String, val priority: Int) {
    CURRENT("当前连接", 0),
    NEARBY("附近 Wi-Fi", 1),
    SAVED("已保存", 2),
    KNOWN("曾连接", 3),
}

data class WifiCandidate(
    val ssid: String,
    val source: WifiCandidateSource,
    val signalLevel: Int = Int.MIN_VALUE,
)

/**
 * Normalizes a raw Wi-Fi SSID from Android APIs or user input:
 * trims whitespace, removes surrounding quotes, and rejects Android's unknown-SSID placeholders.
 */
fun normalizeWifiSsid(raw: String?): String? {
    if (raw == null) return null
    var s = raw.trim()
    if (s.length >= 2 && s.startsWith('"') && s.endsWith('"')) {
        s = s.substring(1, s.length - 1).trim()
    }
    if (s.isEmpty()) return null
    val lower = s.lowercase(Locale.ROOT)
    if (lower == "<unknown ssid>" || lower == "0x" || lower == "<none>") return null
    return s
}

/** Deduplicates SSIDs case-insensitively while preserving the first non-blank display spelling. */
fun normalizeWifiSsidList(ssids: Iterable<String>): List<String> {
    val seen = HashSet<String>()
    val out = ArrayList<String>()
    for (raw in ssids) {
        val cleaned = normalizeWifiSsid(raw) ?: continue
        if (seen.add(cleaned.lowercase(Locale.ROOT))) {
            out += cleaned
        }
    }
    return out
}

fun isWifiSsidExcluded(currentSsid: String?, excludedSsids: Collection<String>): Boolean {
    val normalizedCurrent = normalizeWifiSsid(currentSsid) ?: return false
    return excludedSsids.any { entry ->
        val normalizedEntry = normalizeWifiSsid(entry)
        normalizedEntry != null && normalizedEntry.equals(normalizedCurrent, ignoreCase = true)
    }
}

/**
 * Evaluates whether automatic or unconfirmed manual photo sync should be blocked on the current network.
 * - An explicit one-time override (`allowMeteredOnce`) bypasses network blocks.
 * - Any Wi-Fi matching [excludedWifiSsids] is blocked even when [wifiOnly] is false.
 * - Otherwise, if [wifiOnly] is true and the network is metered/offline, sync waits for Wi-Fi.
 */
fun evaluateSyncNetworkPolicy(
    wifiOnly: Boolean,
    allowMeteredOnce: Boolean,
    isUnmetered: Boolean,
    isOnWifi: Boolean,
    currentWifiSsid: String?,
    excludedWifiSsids: Collection<String>,
): SyncNetworkBlock {
    if (allowMeteredOnce) return SyncNetworkBlock.None
    val normalizedSsid = normalizeWifiSsid(currentWifiSsid)
    if (isOnWifi && normalizedSsid != null && isWifiSsidExcluded(normalizedSsid, excludedWifiSsids)) {
        return SyncNetworkBlock.ExcludedWifi(normalizedSsid)
    }
    if (wifiOnly && !isUnmetered) {
        return SyncNetworkBlock.WaitingWifi
    }
    return SyncNetworkBlock.None
}

/**
 * Merges Wi-Fi candidates from multiple sources (current connection, nearby scan, system saved,
 * and previously observed SSIDs), deduplicating case-insensitively and keeping the highest-priority
 * source label (and strongest signal for nearby networks).
 */
fun mergeWifiCandidates(candidates: Iterable<WifiCandidate>): List<WifiCandidate> {
    val bestByKey = LinkedHashMap<String, WifiCandidate>()
    for (candidate in candidates) {
        val ssid = normalizeWifiSsid(candidate.ssid) ?: continue
        val key = ssid.lowercase(Locale.ROOT)
        val existing = bestByKey[key]
        if (existing == null ||
            candidate.source.priority < existing.source.priority ||
            (candidate.source.priority == existing.source.priority && candidate.signalLevel > existing.signalLevel)
        ) {
            bestByKey[key] = candidate.copy(ssid = ssid)
        }
    }
    return bestByKey.values.sortedWith(
        compareBy<WifiCandidate> { it.source.priority }
            .thenByDescending { it.signalLevel }
            .thenBy { it.ssid.lowercase(Locale.ROOT) },
    )
}

object WifiSyncHelper {
    fun hasWifiSsidPermission(context: Context): Boolean =
        ContextCompat.checkSelfPermission(context, Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED

    fun hasBackgroundWifiPermission(context: Context): Boolean =
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) true
        else ContextCompat.checkSelfPermission(context, Manifest.permission.ACCESS_BACKGROUND_LOCATION) == PackageManager.PERMISSION_GRANTED

    fun isLocationServiceEnabled(context: Context): Boolean {
        val lm = context.getSystemService(Context.LOCATION_SERVICE) as? LocationManager ?: return true
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            lm.isLocationEnabled
        } else {
            runCatching {
                lm.isProviderEnabled(LocationManager.GPS_PROVIDER) || lm.isProviderEnabled(LocationManager.NETWORK_PROVIDER)
            }.getOrDefault(true)
        }
    }

    fun extractSsidFromCapabilities(capabilities: NetworkCapabilities?): String? {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return null
        val info = capabilities?.transportInfo as? WifiInfo ?: return null
        return normalizeWifiSsid(info.ssid)
    }

    @Suppress("DEPRECATION")
    fun readCurrentWifiSsid(context: Context, cachedCallbackSsid: String? = null): String? {
        normalizeWifiSsid(cachedCallbackSsid)?.let { return it }
        val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
        val caps = cm?.getNetworkCapabilities(cm.activeNetwork)
        if (caps != null && !caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) return null
        extractSsidFromCapabilities(caps)?.let { return it }
        if (!hasWifiSsidPermission(context)) return null
        val wm = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager ?: return null
        return runCatching { normalizeWifiSsid(wm.connectionInfo?.ssid) }.getOrNull()
    }

    @SuppressLint("MissingPermission")
    @Suppress("DEPRECATION")
    fun collectAvailableWifiCandidates(
        context: Context,
        currentSsid: String?,
        knownSsids: List<String>,
        triggerScan: Boolean = true,
    ): List<WifiCandidate> {
        val raw = ArrayList<WifiCandidate>()
        normalizeWifiSsid(currentSsid)?.let {
            raw += WifiCandidate(it, WifiCandidateSource.CURRENT, Int.MAX_VALUE)
        }

        val wm = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        if (wm != null && hasWifiSsidPermission(context)) {
            if (triggerScan) {
                try { wm.startScan() } catch (_: Throwable) {}
            }
            try {
                for (result in wm.scanResults.orEmpty()) {
                    val ssid = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                        result.wifiSsid?.toString()
                    } else {
                        result.SSID
                    }
                    normalizeWifiSsid(ssid)?.let {
                        raw += WifiCandidate(it, WifiCandidateSource.NEARBY, result.level)
                    }
                }
            } catch (_: Throwable) {}
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
                try {
                    for (cfg in wm.configuredNetworks.orEmpty()) {
                        normalizeWifiSsid(cfg.SSID)?.let {
                            raw += WifiCandidate(it, WifiCandidateSource.SAVED)
                        }
                    }
                } catch (_: Throwable) {}
            }
        }

        for (known in knownSsids) {
            normalizeWifiSsid(known)?.let {
                raw += WifiCandidate(it, WifiCandidateSource.KNOWN)
            }
        }
        return mergeWifiCandidates(raw)
    }

    fun openAppPermissionSettings(context: Context) {
        val intent = Intent(
            AndroidSettings.ACTION_APPLICATION_DETAILS_SETTINGS,
            Uri.fromParts("package", context.packageName, null),
        ).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        try { context.startActivity(intent) } catch (_: Throwable) {}
    }

    fun openLocationSettings(context: Context) {
        val intent = Intent(AndroidSettings.ACTION_LOCATION_SOURCE_SETTINGS)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        try { context.startActivity(intent) } catch (_: Throwable) {}
    }
}
