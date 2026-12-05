package com.tinyfish.jeekphoto.data

import android.content.Context
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.booleanPreferencesKey
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.intPreferencesKey
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import org.json.JSONArray
import org.json.JSONObject

private val Context.dataStore by preferencesDataStore(name = "settings")

/** The server this phone is paired with. The token is only ever stored here. */
data class PairingConfig(
    val serverName: String,
    val hosts: List<String>,
    val fingerprint: String,
    val token: String,
    val deviceId: String,
    /** An address entered by hand ("host:port"), e.g. the DDNS name and the router's public port. */
    val manualHost: String = "",
    /** LAN addresses explicitly advertised by the server (tried before external addresses). */
    val lanHosts: List<String> = emptyList(),
    /** Public WAN address explicitly advertised by the server. */
    val publicHost: String = "",
) {
    /** All known addresses with LAN hosts first and external/manual hosts after. */
    val allHosts: List<String>
        get() {
            val combined = (lanHosts + hosts + listOf(publicHost, manualHost).filter { it.isNotBlank() })
                .map { it.trim() }
                .filter { it.isNotEmpty() }
            return com.tinyfish.jeekphoto.net.orderPairingHosts(combined)
        }
}

enum class HomeTab { FOLDERS, TIMELINE, PEOPLE, SEARCH, LOCAL_PHOTOS }

class Settings(private val context: Context) {
    private object Keys {
        val serverName = stringPreferencesKey("server_name")
        val hosts = stringPreferencesKey("hosts")
        val fingerprint = stringPreferencesKey("fingerprint")
        val token = stringPreferencesKey("token")
        val deviceId = stringPreferencesKey("device_id")
        val lanHosts = stringPreferencesKey("lan_hosts")
        val publicHost = stringPreferencesKey("public_host")
        val manualHost = stringPreferencesKey("manual_host")
        val lastHost = stringPreferencesKey("last_host")
        val lastTab = stringPreferencesKey("last_tab")
        // Named before every grid shared it; kept so the chosen size carries over.
        val gridColumns = intPreferencesKey("timeline_columns")
        val cacheSizeMb = intPreferencesKey("cache_size_mb")
        val recentSearches = stringPreferencesKey("recent_searches")
        val hdrThumbnails = booleanPreferencesKey("hdr_thumbnails")
        val localAlbums = stringPreferencesKey("local_albums")
        val silentDeletePromptDismissed = booleanPreferencesKey("silent_delete_prompt_dismissed")
        val syncPhotos = booleanPreferencesKey("sync_photos")
        val syncScreenshots = booleanPreferencesKey("sync_screenshots")
        val syncPhotosDirection = stringPreferencesKey("sync_photos_direction")
        val syncScreenshotsDirection = stringPreferencesKey("sync_screenshots_direction")
        val syncWifiOnly = booleanPreferencesKey("sync_wifi_only")
        val syncExcludedWifis = stringPreferencesKey("sync_excluded_wifis")
        val knownWifiSsids = stringPreferencesKey("known_wifi_ssids")
    }

    private val data: Flow<Preferences> get() = context.dataStore.data

    val localAlbums: Flow<List<LocalAlbum>> = data.map { prefs ->
        val array = JSONArray(prefs[Keys.localAlbums] ?: "[]")
        List(array.length()) { index -> array.getJSONObject(index).let { LocalAlbum(it.getString("id"), it.getString("name")) } }
    }

    suspend fun saveLocalAlbums(albums: List<LocalAlbum>) {
        context.dataStore.edit { prefs ->
            prefs[Keys.localAlbums] = JSONArray().apply {
                albums.distinctBy { it.id }.forEach { put(JSONObject().put("id", it.id).put("name", it.name)) }
            }.toString()
        }
    }

    val pairing: Flow<PairingConfig?> = data.map { it.toPairing() }

    suspend fun currentPairing(): PairingConfig? = data.first().toPairing()

    suspend fun savePairing(config: PairingConfig) {
        context.dataStore.edit {
            it[Keys.serverName] = config.serverName
            it[Keys.hosts] = config.hosts.joinToString(",")
            it[Keys.fingerprint] = config.fingerprint
            it[Keys.token] = config.token
            it[Keys.deviceId] = config.deviceId
            if (config.lanHosts.isEmpty()) it.remove(Keys.lanHosts) else it[Keys.lanHosts] = config.lanHosts.joinToString(",")
            if (config.publicHost.isBlank()) it.remove(Keys.publicHost) else it[Keys.publicHost] = config.publicHost
            it.remove(Keys.lastHost)
        }
    }

    /** Updates the server's currently advertised LAN and public addresses learned from /api/v1/status. */
    suspend fun updateServerAddresses(lanHosts: List<String>, publicHost: String?) {
        val cleanedLan = lanHosts.map { it.trim() }.filter { it.isNotEmpty() }.distinct()
        val cleanedPublic = publicHost?.trim().orEmpty()
        context.dataStore.edit {
            if (cleanedLan.isEmpty()) it.remove(Keys.lanHosts) else it[Keys.lanHosts] = cleanedLan.joinToString(",")
            if (cleanedPublic.isEmpty()) it.remove(Keys.publicHost) else it[Keys.publicHost] = cleanedPublic
        }
    }

    suspend fun clearPairing() {
        context.dataStore.edit {
            it.remove(Keys.serverName)
            it.remove(Keys.hosts)
            it.remove(Keys.fingerprint)
            it.remove(Keys.token)
            it.remove(Keys.deviceId)
            it.remove(Keys.lanHosts)
            it.remove(Keys.publicHost)
            it.remove(Keys.manualHost)
            it.remove(Keys.lastHost)
        }
    }

    /** Saves the hand-entered address ("" removes it); the next connection races it with the paired ones. */
    suspend fun setManualHost(host: String) {
        context.dataStore.edit {
            if (host.isBlank()) it.remove(Keys.manualHost) else it[Keys.manualHost] = host
            it.remove(Keys.lastHost)
        }
    }

    suspend fun lastHost(): String? = data.first()[Keys.lastHost]

    suspend fun setLastHost(host: String) {
        context.dataStore.edit { it[Keys.lastHost] = host }
    }

    val lastTab: Flow<HomeTab> = data.map { prefs ->
        prefs[Keys.lastTab]?.let { name -> HomeTab.entries.firstOrNull { it.name == name } } ?: HomeTab.FOLDERS
    }

    suspend fun setLastTab(tab: HomeTab) {
        context.dataStore.edit { it[Keys.lastTab] = tab.name }
    }

    /** Columns of every photo grid, chosen by pinching any of them. */
    suspend fun gridColumnsNow(): Int = data.first()[Keys.gridColumns] ?: 4

    suspend fun setGridColumns(columns: Int) {
        context.dataStore.edit { it[Keys.gridColumns] = columns }
    }

    val cacheSizeMb: Flow<Int> = data.map { it[Keys.cacheSizeMb] ?: DEFAULT_CACHE_MB }

    suspend fun cacheSizeMbNow(): Int = cacheSizeMb.first()

    suspend fun setCacheSizeMb(sizeMb: Int) {
        context.dataStore.edit { it[Keys.cacheSizeMb] = sizeMb }
    }

    /** Off by default: the window then stays in HDR mode, which dims the interface on some phones. */
    val hdrThumbnails: Flow<Boolean> = data.map { it[Keys.hdrThumbnails] ?: false }

    suspend fun setHdrThumbnails(enabled: Boolean) {
        context.dataStore.edit { it[Keys.hdrThumbnails] = enabled }
    }

    /** Whether the user dismissed the automatic prompt to grant all-files access for silent photo deletion. */
    val silentDeletePromptDismissed: Flow<Boolean> = data.map { it[Keys.silentDeletePromptDismissed] ?: false }

    suspend fun setSilentDeletePromptDismissed(dismissed: Boolean) {
        context.dataStore.edit { it[Keys.silentDeletePromptDismissed] = dismissed }
    }

    /** Bidirectional sync for phone Camera photos (DCIM/Camera). */
    val syncPhotos: Flow<Boolean> = data.map { it[Keys.syncPhotos] ?: false }

    suspend fun syncPhotosNow(): Boolean = syncPhotos.first()

    suspend fun setSyncPhotos(enabled: Boolean) {
        context.dataStore.edit { it[Keys.syncPhotos] = enabled }
    }

    /** Bidirectional sync for phone Screenshots / ScreenRecordings. */
    val syncScreenshots: Flow<Boolean> = data.map { it[Keys.syncScreenshots] ?: false }

    suspend fun syncScreenshotsNow(): Boolean = syncScreenshots.first()

    suspend fun setSyncScreenshots(enabled: Boolean) {
        context.dataStore.edit { it[Keys.syncScreenshots] = enabled }
    }

    /** Sync direction for Photos (default bidirectional SendReceive). */
    val syncPhotosDirection: Flow<SyncDirection> = data.map { prefs ->
        parseSyncDirection(prefs[Keys.syncPhotosDirection])
    }

    suspend fun syncPhotosDirectionNow(): SyncDirection = syncPhotosDirection.first()

    suspend fun setSyncPhotosDirection(direction: SyncDirection) {
        context.dataStore.edit { it[Keys.syncPhotosDirection] = direction.name }
    }

    /** Sync direction for Screenshots (default bidirectional SendReceive). */
    val syncScreenshotsDirection: Flow<SyncDirection> = data.map { prefs ->
        parseSyncDirection(prefs[Keys.syncScreenshotsDirection])
    }

    suspend fun syncScreenshotsDirectionNow(): SyncDirection = syncScreenshotsDirection.first()

    suspend fun setSyncScreenshotsDirection(direction: SyncDirection) {
        context.dataStore.edit { it[Keys.syncScreenshotsDirection] = direction.name }
    }

    suspend fun syncDirectionFor(category: com.tinyfish.jeekphoto.api.models.SyncCategory): SyncDirection = when (category) {
        com.tinyfish.jeekphoto.api.models.SyncCategory.PHOTOS -> syncPhotosDirectionNow()
        com.tinyfish.jeekphoto.api.models.SyncCategory.SCREENSHOTS -> syncScreenshotsDirectionNow()
    }

    /** Default: only sync on Wi-Fi / unmetered networks. */
    val syncWifiOnly: Flow<Boolean> = data.map { it[Keys.syncWifiOnly] ?: true }

    suspend fun syncWifiOnlyNow(): Boolean = syncWifiOnly.first()

    suspend fun setSyncWifiOnly(wifiOnly: Boolean) {
        context.dataStore.edit { it[Keys.syncWifiOnly] = wifiOnly }
    }

    /** Wi-Fi SSIDs explicitly excluded from automatic photo sync (case-insensitive matching). */
    val syncExcludedWifis: Flow<List<String>> = data.map { prefs ->
        decodeStringList(prefs[Keys.syncExcludedWifis])
    }

    suspend fun syncExcludedWifisNow(): List<String> = syncExcludedWifis.first()

    suspend fun setSyncExcludedWifis(ssids: List<String>) {
        val cleaned = normalizeWifiSsidList(ssids)
        context.dataStore.edit { prefs ->
            if (cleaned.isEmpty()) prefs.remove(Keys.syncExcludedWifis)
            else prefs[Keys.syncExcludedWifis] = encodeStringList(cleaned)
        }
    }

    suspend fun addExcludedWifi(ssid: String): Boolean {
        val cleaned = normalizeWifiSsid(ssid) ?: return false
        var added = false
        context.dataStore.edit { prefs ->
            val current = decodeStringList(prefs[Keys.syncExcludedWifis])
            if (current.none { it.equals(cleaned, ignoreCase = true) }) {
                prefs[Keys.syncExcludedWifis] = encodeStringList(current + cleaned)
                added = true
            }
        }
        return added
    }

    suspend fun removeExcludedWifi(ssid: String) {
        val cleaned = normalizeWifiSsid(ssid) ?: return
        context.dataStore.edit { prefs ->
            val next = decodeStringList(prefs[Keys.syncExcludedWifis])
                .filterNot { it.equals(cleaned, ignoreCase = true) }
            if (next.isEmpty()) prefs.remove(Keys.syncExcludedWifis)
            else prefs[Keys.syncExcludedWifis] = encodeStringList(next)
        }
    }

    suspend fun toggleExcludedWifi(ssid: String) {
        val cleaned = normalizeWifiSsid(ssid) ?: return
        context.dataStore.edit { prefs ->
            val current = decodeStringList(prefs[Keys.syncExcludedWifis])
            val next = if (current.any { it.equals(cleaned, ignoreCase = true) }) {
                current.filterNot { it.equals(cleaned, ignoreCase = true) }
            } else {
                current + cleaned
            }
            if (next.isEmpty()) prefs.remove(Keys.syncExcludedWifis)
            else prefs[Keys.syncExcludedWifis] = encodeStringList(next)
        }
    }

    /** Recently connected Wi-Fi SSIDs observed by this app so users can pick them even when away. */
    val knownWifiSsids: Flow<List<String>> = data.map { prefs ->
        decodeStringList(prefs[Keys.knownWifiSsids])
    }

    suspend fun knownWifiSsidsNow(): List<String> = knownWifiSsids.first()

    suspend fun recordKnownWifiSsid(ssid: String) {
        val cleaned = normalizeWifiSsid(ssid) ?: return
        context.dataStore.edit { prefs ->
            val existing = decodeStringList(prefs[Keys.knownWifiSsids])
            if (existing.firstOrNull()?.equals(cleaned, ignoreCase = true) == true) return@edit
            val updated = (listOf(cleaned) + existing.filterNot { it.equals(cleaned, ignoreCase = true) }).take(MAX_KNOWN_WIFIS)
            prefs[Keys.knownWifiSsids] = encodeStringList(updated)
        }
    }

    val recentSearches: Flow<List<String>> = data.map { prefs ->
        prefs[Keys.recentSearches]?.split('\n')?.filter { it.isNotBlank() } ?: emptyList()
    }

    suspend fun addRecentSearch(query: String) {
        val trimmed = query.trim()
        if (trimmed.isEmpty()) return
        context.dataStore.edit { prefs ->
            val existing = prefs[Keys.recentSearches]?.split('\n')?.filter { it.isNotBlank() } ?: emptyList()
            prefs[Keys.recentSearches] = (listOf(trimmed) + existing.filter { it != trimmed }).take(12).joinToString("\n")
        }
    }

    suspend fun clearRecentSearches() {
        context.dataStore.edit { it.remove(Keys.recentSearches) }
    }

    private fun Preferences.toPairing(): PairingConfig? {
        val token = this[Keys.token] ?: return null
        return PairingConfig(
            serverName = this[Keys.serverName] ?: "",
            hosts = this[Keys.hosts]?.split(',')?.filter { it.isNotBlank() } ?: emptyList(),
            fingerprint = this[Keys.fingerprint] ?: "",
            token = token,
            deviceId = this[Keys.deviceId] ?: "",
            manualHost = this[Keys.manualHost] ?: "",
            lanHosts = this[Keys.lanHosts]?.split(',')?.filter { it.isNotBlank() } ?: emptyList(),
            publicHost = this[Keys.publicHost] ?: "",
        )
    }

    private fun parseSyncDirection(name: String?): SyncDirection =
        SyncDirection.entries.firstOrNull { it.name == name } ?: SyncDirection.SEND_RECEIVE

    private fun decodeStringList(raw: String?): List<String> {
        if (raw.isNullOrBlank()) return emptyList()
        return runCatching {
            val array = JSONArray(raw)
            normalizeWifiSsidList(List(array.length()) { index -> array.optString(index) })
        }.getOrDefault(emptyList())
    }

    private fun encodeStringList(items: List<String>): String =
        JSONArray().apply { items.forEach { put(it) } }.toString()

    companion object {
        const val DEFAULT_CACHE_MB = 2048
        const val MAX_KNOWN_WIFIS = 50
    }
}
