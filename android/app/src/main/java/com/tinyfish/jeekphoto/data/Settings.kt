package com.tinyfish.jeekphoto.data

import android.content.Context
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.booleanPreferencesKey
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.intPreferencesKey
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import com.jeektools.sync.MeshNodeEntry
import com.jeektools.sync.MeshTrust
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import org.json.JSONArray
import org.json.JSONObject

private val Context.dataStore by preferencesDataStore(name = "settings")

/** A connectable JeekPhoto PC server discovered via direct pairing or decentralized mesh gossip. */
data class MeshServerEntry(
    val deviceId: String,
    val name: String,
    val fingerprint: String,
    val lanHosts: List<String>,
    val publicHost: String = "",
    val source: String = "mesh",
    val introducedBy: String = "",
    val syncEnabled: Boolean = false,
    val updatedAtMs: Long = 0L,
) {
    val allHosts: List<String>
        get() = com.tinyfish.jeekphoto.net.orderPairingHosts(
            (lanHosts + listOf(publicHost)).map { it.trim() }.filter { it.isNotEmpty() }
        )
}

/** A desktop server discovered on LAN that the user chose not to connect to. */
data class IgnoredLanServer(
    val serverId: String,
    val fingerprint: String,
    val name: String,
    val ignoredAtMs: Long = 0L,
) {
    fun matches(serverId: String, fingerprint: String): Boolean {
        if (this.serverId.isNotBlank() && serverId.isNotBlank() &&
            this.serverId.equals(serverId, ignoreCase = true)
        ) {
            return true
        }
        return this.fingerprint.isNotBlank() && fingerprint.isNotBlank() &&
            this.fingerprint.equals(fingerprint, ignoreCase = true)
    }
}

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
    /** Stable mesh device ID of the active server. */
    val serverDeviceId: String = "",
    /** Shared decentralized mesh identifier. */
    val meshId: String = "",
    /** Shared 256-bit mesh key for zero-re-pair transitive auto-authorization. */
    val meshKey: String = "",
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

class Settings(private val context: Context) : LanPairingStore {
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
        val serverDeviceId = stringPreferencesKey("server_device_id")
        val meshId = stringPreferencesKey("mesh_id")
        val meshKey = stringPreferencesKey("mesh_key")
        val meshServers = stringPreferencesKey("mesh_servers")
        val meshRevoked = stringPreferencesKey("mesh_revoked")
        val ignoredLanServers = stringPreferencesKey("ignored_lan_servers")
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

    override suspend fun currentPairing(): PairingConfig? = data.first().toPairing()

    val meshServers: Flow<List<MeshServerEntry>> = data.map { prefs ->
        decodeMeshServers(prefs[Keys.meshServers])
    }

    override suspend fun currentMeshServers(): List<MeshServerEntry> = meshServers.first()

    suspend fun currentMeshRevoked(): Map<String, Long> = decodeMeshRevoked(data.first()[Keys.meshRevoked])

    suspend fun savePairing(config: PairingConfig) {
        context.dataStore.edit {
            it[Keys.serverName] = config.serverName
            it[Keys.hosts] = config.hosts.joinToString(",")
            it[Keys.fingerprint] = config.fingerprint
            it[Keys.token] = config.token
            it[Keys.deviceId] = config.deviceId
            if (config.lanHosts.isEmpty()) it.remove(Keys.lanHosts) else it[Keys.lanHosts] = config.lanHosts.joinToString(",")
            if (config.publicHost.isBlank()) it.remove(Keys.publicHost) else it[Keys.publicHost] = config.publicHost
            if (config.serverDeviceId.isBlank()) it.remove(Keys.serverDeviceId) else it[Keys.serverDeviceId] = config.serverDeviceId
            if (config.meshId.isBlank()) it.remove(Keys.meshId) else it[Keys.meshId] = config.meshId
            if (config.meshKey.isBlank()) it.remove(Keys.meshKey) else it[Keys.meshKey] = config.meshKey
            it.remove(Keys.lastHost)
        }
    }

    suspend fun mergeMeshDirectory(
        meshId: String?,
        meshKey: String?,
        remoteDirectory: List<com.tinyfish.jeekphoto.api.models.MeshPeerDto>?,
        remoteRevoked: List<com.tinyfish.jeekphoto.api.models.MeshRevocationDto>?,
        introducerName: String,
        directServerDeviceId: String? = null,
    ) {
        context.dataStore.edit { prefs ->
            val localDeviceId = prefs[Keys.deviceId].orEmpty()
            if (MeshTrust.isValidHex32(meshId)) prefs[Keys.meshId] = meshId!!.lowercase()
            if (MeshTrust.isValidHex64(meshKey)) prefs[Keys.meshKey] = meshKey!!.lowercase()

            val existing = decodeMeshServers(prefs[Keys.meshServers])
            val existingById = existing.associateBy { it.deviceId }
            val localDir = existing.associate { s ->
                s.deviceId to MeshNodeEntry(
                    deviceId = s.deviceId,
                    name = s.name,
                    platform = "windows",
                    role = "server",
                    pin = s.fingerprint,
                    lanHosts = s.lanHosts,
                    publicHost = s.publicHost,
                    updatedAt = s.updatedAtMs,
                    introducedBy = s.introducedBy,
                )
            }
            val localRevoked = decodeMeshRevoked(prefs[Keys.meshRevoked])
            val incomingDir = remoteDirectory?.map { d ->
                MeshNodeEntry(
                    deviceId = d.deviceId,
                    name = d.name,
                    platform = d.platform,
                    role = d.role,
                    pin = d.fingerprint,
                    lanHosts = d.lanHosts,
                    publicHost = d.publicHost.orEmpty(),
                    updatedAt = d.updatedAtMs,
                    introducedBy = d.introducedBy.orEmpty(),
                )
            }
            val incomingRevoked = remoteRevoked?.associate { it.deviceId to it.revokedAtMs }

            val merged = MeshTrust.mergeTypedDirectory(
                localDirectory = localDir,
                localRevoked = localRevoked,
                remoteDirectory = incomingDir,
                remoteRevoked = incomingRevoked,
                localDeviceId = localDeviceId,
                introducerName = introducerName,
            )

            val nextServers = merged.directory.values
                .filter { it.role == "server" && MeshTrust.isConnectable(it) }
                .map { node ->
                    val prev = existingById[node.deviceId]
                    val isDirect = directServerDeviceId != null && node.deviceId == directServerDeviceId
                    MeshServerEntry(
                        deviceId = node.deviceId,
                        name = node.name,
                        fingerprint = node.pin.uppercase(),
                        lanHosts = node.lanHosts,
                        publicHost = node.publicHost,
                        source = if (isDirect || prev?.source == "direct") "direct" else "mesh",
                        introducedBy = node.introducedBy.ifEmpty { prev?.introducedBy.orEmpty() },
                        syncEnabled = if (isDirect) true else (prev?.syncEnabled ?: false),
                        updatedAtMs = maxOf(prev?.updatedAtMs ?: 0L, node.updatedAt),
                    )
                }
                .sortedBy { it.name.lowercase() }

            prefs[Keys.meshServers] = encodeMeshServers(nextServers)
            prefs[Keys.meshRevoked] = encodeMeshRevoked(merged.revoked)
        }
    }

    suspend fun setMeshServerSyncEnabled(deviceId: String, enabled: Boolean) {
        context.dataStore.edit { prefs ->
            val updated = decodeMeshServers(prefs[Keys.meshServers]).map { entry ->
                if (entry.deviceId == deviceId) entry.copy(syncEnabled = enabled) else entry
            }
            prefs[Keys.meshServers] = encodeMeshServers(updated)
        }
    }

    suspend fun isActiveServerSyncEnabled(): Boolean {
        val prefs = data.first()
        val servers = decodeMeshServers(prefs[Keys.meshServers])
        if (servers.isEmpty()) return true
        val activeServerId = prefs[Keys.serverDeviceId].orEmpty()
        val activeFp = prefs[Keys.fingerprint].orEmpty()
        val match = servers.firstOrNull {
            (activeServerId.isNotEmpty() && it.deviceId == activeServerId) ||
                (activeFp.isNotEmpty() && it.fingerprint.equals(activeFp, ignoreCase = true))
        }
        return match?.syncEnabled ?: true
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
            it.remove(Keys.serverDeviceId)
            it.remove(Keys.meshId)
            it.remove(Keys.meshKey)
            it.remove(Keys.meshServers)
            it.remove(Keys.meshRevoked)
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

    /** LAN desktop servers the user explicitly declined to connect to. */
    val ignoredLanServers: Flow<List<IgnoredLanServer>> = data.map { prefs ->
        decodeIgnoredLanServers(prefs[Keys.ignoredLanServers])
    }

    override suspend fun currentIgnoredLanServers(): List<IgnoredLanServer> = ignoredLanServers.first()

    override suspend fun ignoreLanServer(server: com.tinyfish.jeekphoto.net.DiscoveredLanServer) {
        context.dataStore.edit { prefs ->
            val current = decodeIgnoredLanServers(prefs[Keys.ignoredLanServers])
                .filterNot { it.matches(server.serverId, server.fingerprint) }
            val updated = current + IgnoredLanServer(
                serverId = server.serverId,
                fingerprint = server.fingerprint.uppercase(),
                name = server.name,
                ignoredAtMs = System.currentTimeMillis(),
            )
            prefs[Keys.ignoredLanServers] = encodeIgnoredLanServers(updated)
        }
    }

    override suspend fun clearIgnoredLanServers() {
        context.dataStore.edit { it.remove(Keys.ignoredLanServers) }
    }

    private fun decodeIgnoredLanServers(raw: String?): List<IgnoredLanServer> {
        if (raw.isNullOrBlank()) return emptyList()
        return runCatching {
            val array = JSONArray(raw)
            List(array.length()) { index ->
                val obj = array.getJSONObject(index)
                IgnoredLanServer(
                    serverId = obj.optString("serverId"),
                    fingerprint = obj.optString("fingerprint"),
                    name = obj.optString("name"),
                    ignoredAtMs = obj.optLong("ignoredAtMs", 0L),
                )
            }.filter { it.serverId.isNotBlank() || it.fingerprint.isNotBlank() }
        }.getOrDefault(emptyList())
    }

    private fun encodeIgnoredLanServers(list: List<IgnoredLanServer>): String = JSONArray().apply {
        for (item in list) {
            put(
                JSONObject()
                    .put("serverId", item.serverId)
                    .put("fingerprint", item.fingerprint)
                    .put("name", item.name)
                    .put("ignoredAtMs", item.ignoredAtMs)
            )
        }
    }.toString()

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
            serverDeviceId = this[Keys.serverDeviceId] ?: "",
            meshId = this[Keys.meshId] ?: "",
            meshKey = this[Keys.meshKey] ?: "",
        )
    }

    private fun decodeMeshServers(raw: String?): List<MeshServerEntry> {
        if (raw.isNullOrBlank()) return emptyList()
        return runCatching {
            val array = JSONArray(raw)
            List(array.length()) { index ->
                val obj = array.getJSONObject(index)
                val lanArr = obj.optJSONArray("lanHosts")
                val lan = if (lanArr != null) {
                    List(lanArr.length()) { i -> lanArr.optString(i) }.filter { it.isNotBlank() }
                } else {
                    emptyList()
                }
                MeshServerEntry(
                    deviceId = obj.optString("deviceId"),
                    name = obj.optString("name"),
                    fingerprint = obj.optString("fingerprint"),
                    lanHosts = lan,
                    publicHost = obj.optString("publicHost"),
                    source = obj.optString("source", "mesh"),
                    introducedBy = obj.optString("introducedBy"),
                    syncEnabled = obj.optBoolean("syncEnabled", false),
                    updatedAtMs = obj.optLong("updatedAtMs", 0L),
                )
            }.filter { it.deviceId.isNotBlank() && it.fingerprint.isNotBlank() }
        }.getOrDefault(emptyList())
    }

    private fun encodeMeshServers(items: List<MeshServerEntry>): String =
        JSONArray().apply {
            items.forEach { s ->
                put(
                    JSONObject()
                        .put("deviceId", s.deviceId)
                        .put("name", s.name)
                        .put("fingerprint", s.fingerprint)
                        .put("lanHosts", JSONArray().apply { s.lanHosts.forEach { put(it) } })
                        .put("publicHost", s.publicHost)
                        .put("source", s.source)
                        .put("introducedBy", s.introducedBy)
                        .put("syncEnabled", s.syncEnabled)
                        .put("updatedAtMs", s.updatedAtMs)
                )
            }
        }.toString()

    private fun decodeMeshRevoked(raw: String?): Map<String, Long> {
        if (raw.isNullOrBlank()) return emptyMap()
        return runCatching {
            val obj = JSONObject(raw)
            val map = linkedMapOf<String, Long>()
            for (k in obj.keys()) {
                val ts = obj.optLong(k, 0L)
                if (ts > 0L) map[k] = ts
            }
            map
        }.getOrDefault(emptyMap())
    }

    private fun encodeMeshRevoked(map: Map<String, Long>): String =
        JSONObject().apply { map.forEach { (k, v) -> put(k, v) } }.toString()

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
