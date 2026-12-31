package com.tinyfish.jeekphoto

import android.app.Application
import android.content.Context
import android.database.ContentObserver
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import coil3.ImageLoader
import coil3.disk.DiskCache
import coil3.memory.MemoryCache
import coil3.network.okhttp.OkHttpNetworkFetcherFactory
import coil3.request.crossfade
import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.data.MeshEventClient
import com.tinyfish.jeekphoto.data.MeshSseSnapshot
import com.tinyfish.jeekphoto.data.MoveQueueStore
import com.tinyfish.jeekphoto.data.PairingConfig
import com.tinyfish.jeekphoto.data.PhotoSyncStore
import com.tinyfish.jeekphoto.data.Settings
import com.tinyfish.jeekphoto.data.SyncEventClient
import com.tinyfish.jeekphoto.data.SyncNetworkBlock
import com.tinyfish.jeekphoto.data.WifiSyncHelper
import com.tinyfish.jeekphoto.data.canManageMedia
import com.tinyfish.jeekphoto.data.evaluateSyncNetworkPolicy
import com.tinyfish.jeekphoto.data.normalizeWifiSsid
import com.tinyfish.jeekphoto.net.OfflineApiCache
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.net.hasLocalNetworkPermission
import com.tinyfish.jeekphoto.offline.OfflineInterceptor
import com.tinyfish.jeekphoto.offline.OfflineStore
import com.tinyfish.jeekphoto.ui.Favorites
import com.tinyfish.jeekphoto.ui.GridColumns
import com.tinyfish.jeekphoto.ui.MediaUpdates
import java.io.File
import java.util.concurrent.atomic.AtomicReference
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import okhttp3.Call
import okhttp3.OkHttpClient
import okio.Path.Companion.toOkioPath

/** App-wide services: settings, the connection to the paired server and the image loader. */
class JeekPhotoApp : Application() {
    val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    lateinit var settings: Settings
        private set

    private val _connection = MutableStateFlow<ServerConnection?>(null)
    val connection: StateFlow<ServerConnection?> = _connection

    private val _imageLoader = MutableStateFlow<ImageLoaders?>(null)
    val imageLoader: StateFlow<ImageLoaders?> = _imageLoader

    private val fallbackClient by lazy { OkHttpClient() }

    /** Previews and originals. */
    val imageCacheDirectory: File get() = File(cacheDir, "images")

    val thumbCacheDirectory: File get() = File(cacheDir, "thumbs")

    /** Items the user chose to keep on the phone. */
    val offline: OfflineStore by lazy { OfflineStore(this) }

    /** Persisted FIFO queue for moving local photos to the PC in the background. */
    val moveQueue: MoveQueueStore by lazy { MoveQueueStore(this) }

    /** Bidirectional phone-to-PC photo and screenshot sync state and scheduler. */
    val photoSync: PhotoSyncStore by lazy { PhotoSyncStore(this) }

    /** Foreground-triggered LAN auto-discovery (unpaired only, with cooldown) and 2-digit confirmation pairing. */
    val lanPairing: com.tinyfish.jeekphoto.data.LanPairingCoordinator by lazy {
        com.tinyfish.jeekphoto.data.LanPairingCoordinator(
            scope = scope,
            store = settings,
            isLanNetworkAvailable = ::isLanPreferredNetwork,
            isPaired = { connection.value != null },
            onPaired = ::pairWith,
        )
    }

    /** Passive SSE listener for real-time PC FileSystemWatcher sync notifications. */
    private val syncEvents by lazy {
        SyncEventClient(
            scope = scope,
            onInit = { categories, phoneSyncEnabled, photoRootConfigured ->
                onRemoteSyncInit(categories, phoneSyncEnabled, photoRootConfigured)
            },
            onRemoteChange = { event -> onRemoteSyncEvent(event) },
            onDisconnect = { photoSync.clearLiveRemoteCategories() },
        )
    }

    /** Passive SSE listener for real-time mesh desktop directory and revocation updates. */
    private val meshEvents by lazy {
        MeshEventClient(
            scope = scope,
            onMeshSnapshot = { snapshot -> onRemoteMeshSnapshot(snapshot) },
            onDeviceRevoked = { handleMeshRevocation(localRevoked = true, activeServerRevoked = false) },
        )
    }

    private val revocationMutex = kotlinx.coroutines.sync.Mutex()

    // Controlled only by the debug receiver in src/debug; Release always uses real network state.
    @Volatile
    internal var forceMeteredForTesting: Boolean = false

    @Volatile
    internal var mockWifiSsidForTesting: String? = null

    @Volatile
    private var latestCallbackWifiSsid: String? = null

    /** Temporarily pins a manually chosen server until the next network/Wi-Fi change. */
    @Volatile
    private var manualPinnedForCurrentNetwork: Boolean = false

    @Volatile
    private var mediaViewerOpen: Boolean = false

    @Volatile
    private var pendingLanAutoSwitch: Boolean = false

    private val autoSwitchMutex = kotlinx.coroutines.sync.Mutex()

    fun setMediaViewerOpen(open: Boolean) {
        mediaViewerOpen = open
        if (!open && pendingLanAutoSwitch) {
            pendingLanAutoSwitch = false
            _connection.value?.preferLanIfAvailable()
        }
    }

    /** Last answers of list requests, for browsing what was seen before without a network. */
    val apiCache: OfflineApiCache by lazy { OfflineApiCache(java.io.File(filesDir, "api-cache")) }

    override fun onCreate() {
        super.onCreate()
        instance = this
        settings = Settings(this)
        runBlocking { settings.currentPairing() }?.let { connect(it) }
        rebuildImageLoader(runBlocking { settings.cacheSizeMbNow() })
        GridColumns.count = runBlocking { settings.gridColumnsNow() }
        watchNetwork()
        watchLocalMediaForSync()
        scope.launch {
            var wasRunning = false
            photoSync.status.collect { status ->
                if (wasRunning && !status.isRunning && pendingLanAutoSwitch) {
                    pendingLanAutoSwitch = false
                    _connection.value?.preferLanIfAvailable()
                }
                wasRunning = status.isRunning
            }
        }
        if (_connection.value != null) {
            if (offline.sets.value.any { !it.isComplete }) OfflineStore.scheduleDownload(this)
            moveQueue.schedulePendingWork(canSilentDeleteAwaiting = canManageMedia())
            // Check local MediaStore changes on startup (0 network calls if unchanged); SSE init checks PC side.
            scope.launch { refreshSyncSchedule(triggerImmediate = true, trigger = PhotoSyncStore.TRIGGER_LOCAL) }
        }
    }

    suspend fun pairWith(outcome: com.tinyfish.jeekphoto.net.PairingOutcome) {
        manualPinnedForCurrentNetwork = false
        pendingLanAutoSwitch = false
        val config = outcome.config
        settings.savePairing(config)
        settings.mergeMeshDirectory(
            meshId = config.meshId,
            meshKey = config.meshKey,
            remoteDirectory = outcome.meshDirectory,
            remoteRevoked = outcome.meshRevoked,
            introducerName = config.serverName,
            directServerDeviceId = config.serverDeviceId.ifBlank { null },
        )
        connect(settings.currentPairing() ?: config)
        refreshSyncSchedule(triggerImmediate = true)
    }

    suspend fun switchToMeshServer(target: com.tinyfish.jeekphoto.data.MeshServerEntry, isManual: Boolean = true) {
        var current = settings.currentPairing() ?: error("尚未配对任何服务器")
        if (!com.jeektools.sync.MeshTrust.isValidHex64(current.meshKey)) {
            try { _connection.value?.gossipMesh() } catch (_: Throwable) {}
            current = settings.currentPairing() ?: current
        }
        val deviceName = "${Build.MANUFACTURER} ${Build.MODEL}".trim()
        val outcome = com.tinyfish.jeekphoto.net.PairingClient.meshSwitch(current, target, deviceName)
        if (isManual) {
            manualPinnedForCurrentNetwork = true
            pendingLanAutoSwitch = false
        }
        syncEvents.stop()
        meshEvents.stop()
        withContext(Dispatchers.IO) { apiCache.clear() }
        withContext(Dispatchers.Main) {
            MediaUpdates.clear()
            Favorites.clear()
        }
        settings.savePairing(outcome.config)
        settings.mergeMeshDirectory(
            meshId = outcome.config.meshId,
            meshKey = outcome.config.meshKey,
            remoteDirectory = outcome.meshDirectory,
            remoteRevoked = outcome.meshRevoked,
            introducerName = outcome.config.serverName,
        )
        connect(settings.currentPairing() ?: outcome.config)
        refreshSyncSchedule(triggerImmediate = false)
    }

    private suspend fun tryAutoSwitchFrom(
        fromConnection: ServerConnection,
        tier: com.tinyfish.jeekphoto.net.PeerFallbackTier,
    ): Boolean {
        if (manualPinnedForCurrentNetwork) return false
        if (_connection.value !== fromConnection) return false
        // When already connected over WAN, defer LAN peer auto-switch while the user is actively viewing
        // full-screen media or a photo sync run is in progress so nothing is interrupted mid-flight.
        val isUpgradeWhileConnected = fromConnection.state.value is com.tinyfish.jeekphoto.net.ConnectionState.Connected
        if (isUpgradeWhileConnected && (mediaViewerOpen || photoSync.status.value.isRunning)) {
            pendingLanAutoSwitch = true
            return false
        }
        if (!autoSwitchMutex.tryLock()) return false
        try {
            if (manualPinnedForCurrentNetwork || _connection.value !== fromConnection) return false
            val current = settings.currentPairing() ?: fromConnection.config
            val servers = settings.currentMeshServers()
            if (servers.size <= 1) return false
            val tokens = settings.cachedServerTokens()
            val deviceName = "${Build.MANUFACTURER} ${Build.MODEL}".trim()
            val candidate = com.tinyfish.jeekphoto.net.MeshAutoSwitch.findReachablePeer(
                current = current,
                allServers = servers,
                cachedTokens = tokens,
                tier = tier,
                deviceName = deviceName,
            ) ?: return false
            if (manualPinnedForCurrentNetwork || _connection.value !== fromConnection) return false
            applyAutoSwitchedServer(fromConnection, candidate)
            return true
        } finally {
            autoSwitchMutex.unlock()
        }
    }

    private suspend fun applyAutoSwitchedServer(
        fromConnection: ServerConnection,
        candidate: com.tinyfish.jeekphoto.net.AutoSwitchCandidate,
    ) {
        if (_connection.value !== fromConnection) return
        pendingLanAutoSwitch = false
        syncEvents.stop()
        meshEvents.stop()
        withContext(Dispatchers.IO) { apiCache.clear() }
        withContext(Dispatchers.Main) {
            MediaUpdates.clear()
            Favorites.clear()
        }
        settings.savePairing(candidate.config, initialLastHost = candidate.winningHost)
        if (candidate.meshDirectory != null || candidate.meshRevoked != null) {
            settings.mergeMeshDirectory(
                meshId = candidate.config.meshId,
                meshKey = candidate.config.meshKey,
                remoteDirectory = candidate.meshDirectory,
                remoteRevoked = candidate.meshRevoked,
                introducerName = candidate.config.serverName,
                directServerDeviceId = candidate.config.serverDeviceId.ifBlank { null },
            )
        }
        val persisted = settings.currentPairing() ?: candidate.config
        connect(
            config = persisted,
            initialWinner = com.tinyfish.jeekphoto.net.ProbeResult(
                host = candidate.winningHost,
                isLan = candidate.isLan,
                advertisedLanHosts = persisted.lanHosts,
                advertisedPublicHost = persisted.publicHost.ifBlank { null },
                photoRootConfigured = candidate.photoRootConfigured,
            ),
        )
        refreshSyncSchedule(triggerImmediate = true, trigger = PhotoSyncStore.TRIGGER_CONNECT)
    }

    /** Saves a hand-entered address ("host:port", "" removes it) and reconnects with it. */
    suspend fun setManualHost(host: String) {
        settings.setManualHost(host)
        settings.currentPairing()?.let { connect(it) }
    }

    suspend fun unpair() {
        syncEvents.stop()
        meshEvents.stop()
        MoveQueueStore.cancelWork(this)
        PhotoSyncStore.cancelAllWork(this)
        settings.clearPairing()
        withContext(Dispatchers.IO) {
            moveQueue.clearAll()
            photoSync.clearAll()
            offline.clearAll()
            apiCache.clear()
            _imageLoader.value?.let { loaders ->
                loaders.thumbs.diskCache?.clear()
                loaders.full.diskCache?.clear()
            }
        }
        withContext(Dispatchers.Main) {
            MediaUpdates.clear()
            Favorites.clear()
            _imageLoader.value?.full?.memoryCache?.clear()
        }
        _connection.value?.close()
        _connection.value = null
    }

    private var offlineRefresh: kotlinx.coroutines.Job? = null
    private var lastOfflineRefresh = 0L

    private fun connect(
        config: PairingConfig,
        initialWinner: com.tinyfish.jeekphoto.net.ProbeResult? = null,
    ) {
        meshEvents.stop()
        _connection.value?.close()
        lateinit var connection: ServerConnection
        connection = ServerConnection(
            initialConfig = config,
            settings = settings,
            scope = scope,
            apiCache = apiCache,
            isLanPreferred = ::isLanPreferredNetwork,
            describeNetwork = ::describeActiveNetwork,
            onMeshRevoked = { localRevoked, activeServerRevoked ->
                handleMeshRevocation(localRevoked, activeServerRevoked)
            },
            onTryAutoSwitch = { tier -> tryAutoSwitchFrom(connection, tier) },
            initialWinner = initialWinner,
        )
        _connection.value = connection
        connection.connect()
        // Whenever the server is reachable (at most hourly), bring downloaded items up to date.
        offlineRefresh?.cancel()
        offlineRefresh = scope.launch {
            connection.state.collect { state ->
                val connected = state as? com.tinyfish.jeekphoto.net.ConnectionState.Connected
                val now = System.currentTimeMillis()
                if (connected != null) {
                    meshEvents.start(connection, connected.host)
                    if (now - lastOfflineRefresh > 60 * 60 * 1000L) {
                        lastOfflineRefresh = now
                        offline.refresh(connection)
                    }
                } else {
                    meshEvents.stop()
                }
                updateSyncEventStream(connected?.host)
            }
        }
    }

    private fun onRemoteMeshSnapshot(snapshot: MeshSseSnapshot) {
        scope.launch {
            val conn = _connection.value ?: return@launch
            val prevMeshId = conn.config.meshId
            val hadMeshKey = com.jeektools.sync.MeshTrust.isValidHex64(conn.config.meshKey)
            val result = settings.mergeMeshDirectory(
                meshId = snapshot.meshId,
                meshKey = null,
                remoteDirectory = snapshot.directory,
                remoteRevoked = snapshot.revoked,
                introducerName = snapshot.serverName.ifBlank { conn.config.serverName },
            )
            conn.applyMergedConfigUpdates(result, snapshot.serverDeviceId, snapshot.serverName)
            if (result.localDeviceRevoked || result.activeServerRevoked) {
                handleMeshRevocation(result.localDeviceRevoked, result.activeServerRevoked)
                return@launch
            }
            // Fetch meshKey over authenticated gossip if the mesh changed or this client does not have a valid key yet.
            val meshChanged = result.updatedMeshId != null && !result.updatedMeshId.equals(prevMeshId, ignoreCase = true)
            if (meshChanged || !hadMeshKey) {
                try {
                    conn.gossipMesh(meshIdOverride = prevMeshId.takeIf { meshChanged && it.isNotBlank() })
                } catch (_: Throwable) {}
            }
        }
    }

    private fun handleMeshRevocation(localRevoked: Boolean, activeServerRevoked: Boolean) {
        scope.launch {
            if (!revocationMutex.tryLock()) return@launch
            try {
                if (localRevoked) {
                    unpair()
                    return@launch
                }
                if (activeServerRevoked) {
                    val activeFp = _connection.value?.config?.fingerprint.orEmpty()
                    val fallback = settings.currentMeshServers().firstOrNull {
                        !it.fingerprint.equals(activeFp, ignoreCase = true)
                    }
                    if (fallback != null) {
                        val switched = runCatching { switchToMeshServer(fallback, isManual = false) }.isSuccess
                        if (switched) return@launch
                    }
                    unpair()
                }
            } finally {
                revocationMutex.unlock()
            }
        }
    }

    /**
     * Recreates the loaders with a new cache limit; the cached files stay. Thumbnails come first:
     * they have their own disk cache that may use the whole limit except [MIN_FULL_CACHE_MB], and
     * previews and originals get what thumbnails leave (at least [MIN_FULL_CACHE_MB]). So viewing
     * large images never evicts the grid's thumbnails.
     */
    fun rebuildImageLoader(cacheSizeMb: Int) {
        _imageLoader.value?.let {
            it.thumbs.shutdown()
            it.full.shutdown()
        }
        val totalBytes = cacheSizeMb.toLong() * MB
        val thumbDisk = DiskCache.Builder()
            .directory(thumbCacheDirectory.toOkioPath())
            .maxSizeBytes((totalBytes - MIN_FULL_CACHE_MB * MB).coerceAtLeast(MIN_THUMB_CACHE_MB * MB))
            .build()
        val fullDisk = DiskCache.Builder()
            .directory(imageCacheDirectory.toOkioPath())
            .maxSizeBytes((totalBytes - thumbDisk.size).coerceAtLeast(MIN_FULL_CACHE_MB * MB))
            .build()
        // One memory cache, so the viewer can show a grid thumbnail while its preview loads.
        val memory = MemoryCache.Builder().maxSizePercent(this, 0.25).build()
        _imageLoader.value = ImageLoaders(thumbs = buildLoader(thumbDisk, memory), full = buildLoader(fullDisk, memory))
    }

    private fun buildLoader(disk: DiskCache, memory: MemoryCache): ImageLoader {
        // Requests go through whatever connection is current, so pairing again needs no new loader.
        val callFactory = Call.Factory { request -> (_connection.value?.client ?: fallbackClient).newCall(request) }
        return ImageLoader.Builder(this)
            .components {
                add(OfflineInterceptor(offline))
                add(OkHttpNetworkFetcherFactory(callFactory = { callFactory }))
            }
            .diskCache { disk }
            .memoryCache { memory }
            .crossfade(true)
            .build()
    }

    /** Re-race the server addresses whenever the phone switches networks. */
    private fun watchNetwork() {
        val manager = getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        val callback = createNetworkCallback()
        manager.registerDefaultNetworkCallback(callback)
    }

    private fun createNetworkCallback(): ConnectivityManager.NetworkCallback {
        val onNetworkEvent = object {
            @Volatile
            private var last: Network? = null
            @Volatile
            private var wasUnmetered: Boolean = isUnmetered()
            @Volatile
            private var lastWifiSsid: String? = currentWifiSsid()
            @Volatile
            private var wasSyncAllowed: Boolean = runBlocking { syncNetworkBlock() == SyncNetworkBlock.None }

            fun handleAvailable(network: Network) {
                val switched = last != null && last != network
                if (switched) {
                    manualPinnedForCurrentNetwork = false
                    pendingLanAutoSwitch = false
                    _connection.value?.reconnect()
                }
                last = network
                if (!isOnWifi()) latestCallbackWifiSsid = null
                val nowUnmetered = isUnmetered()
                val nowSsid = currentWifiSsid()
                if (_connection.value != null && nowUnmetered && (!wasUnmetered || switched)) {
                    moveQueue.schedulePendingWork(canSilentDeleteAwaiting = canManageMedia())
                }
                wasUnmetered = nowUnmetered
                lastWifiSsid = nowSsid
                scope.launch {
                    val nowAllowed = syncNetworkBlock() == SyncNetworkBlock.None
                    if (_connection.value != null && nowAllowed && (!wasSyncAllowed || switched)) {
                        scheduleSyncIfEnabled(manual = false, trigger = PhotoSyncStore.TRIGGER_LOCAL)
                    }
                    wasSyncAllowed = nowAllowed
                    updateSyncEventStream()
                }
            }

            fun handleCapabilitiesChanged(networkCapabilities: NetworkCapabilities) {
                if (networkCapabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) {
                    WifiSyncHelper.extractSsidFromCapabilities(networkCapabilities)?.let { ssid ->
                        latestCallbackWifiSsid = ssid
                        scope.launch { settings.recordKnownWifiSsid(ssid) }
                    }
                } else {
                    latestCallbackWifiSsid = null
                }
                val nowUnmetered = isUnmetered()
                val nowSsid = currentWifiSsid()
                val ssidChanged = !nowSsid.equals(lastWifiSsid, ignoreCase = true)
                if (ssidChanged) {
                    manualPinnedForCurrentNetwork = false
                    pendingLanAutoSwitch = false
                    if (_connection.value != null) {
                        _connection.value?.reconnect()
                    }
                } else if (_connection.value != null && isLanPreferredNetwork()) {
                    _connection.value?.preferLanIfAvailable()
                }
                // Edge-trigger only when transitioning onto Wi-Fi or switching Wi-Fi SSIDs; ignore routine RSSI changes!
                if (_connection.value != null && nowUnmetered && !wasUnmetered) {
                    moveQueue.schedulePendingWork(canSilentDeleteAwaiting = canManageMedia())
                }
                if (nowUnmetered != wasUnmetered || ssidChanged) {
                    wasUnmetered = nowUnmetered
                    lastWifiSsid = nowSsid
                    scope.launch {
                        val nowAllowed = syncNetworkBlock() == SyncNetworkBlock.None
                        if (_connection.value != null && nowAllowed && !wasSyncAllowed) {
                            scheduleSyncIfEnabled(manual = false, trigger = PhotoSyncStore.TRIGGER_LOCAL)
                        }
                        wasSyncAllowed = nowAllowed
                        updateSyncEventStream()
                    }
                }
            }

            fun handleLost() {
                manualPinnedForCurrentNetwork = false
                pendingLanAutoSwitch = false
                latestCallbackWifiSsid = null
                lastWifiSsid = null
                wasUnmetered = false
                wasSyncAllowed = false
                scope.launch { updateSyncEventStream() }
            }
        }

        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            object : ConnectivityManager.NetworkCallback(FLAG_INCLUDE_LOCATION_INFO) {
                override fun onAvailable(network: Network) = onNetworkEvent.handleAvailable(network)
                override fun onCapabilitiesChanged(network: Network, networkCapabilities: NetworkCapabilities) =
                    onNetworkEvent.handleCapabilitiesChanged(networkCapabilities)
                override fun onLost(network: Network) = onNetworkEvent.handleLost()
            }
        } else {
            object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) = onNetworkEvent.handleAvailable(network)
                override fun onCapabilitiesChanged(network: Network, networkCapabilities: NetworkCapabilities) =
                    onNetworkEvent.handleCapabilitiesChanged(networkCapabilities)
                override fun onLost(network: Network) = onNetworkEvent.handleLost()
            }
        }
    }

    /** True on Wi-Fi, Ethernet, or VPN (or when active network capabilities cannot be read). */
    fun isLanNetworkTransport(): Boolean {
        val manager = getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        val capabilities = manager.getNetworkCapabilities(manager.activeNetwork) ?: return true
        if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
            capabilities.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) ||
            capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
        ) {
            return true
        }
        return !capabilities.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)
    }

    /** True when on a LAN-capable network AND allowed to reach local addresses (Android 17+ LNP). */
    fun isLanPreferredNetwork(): Boolean =
        isLanNetworkTransport() && hasLocalNetworkPermission(this)

    /** Concise network summary for diagnostic error reports (transport + LAN/LNP status). */
    fun describeActiveNetwork(): String = runCatching {
        val manager = getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
            ?: return@runCatching "未知网络"
        val capabilities = manager.getNetworkCapabilities(manager.activeNetwork)
            ?: return@runCatching "无网络连接"
        val transports = buildList {
            if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) add("Wi-Fi")
            if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) add("以太网")
            if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)) add("蜂窝")
            if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) add("VPN")
        }.ifEmpty { listOf("其他网络") }
        val base = transports.joinToString("+")
        val lanTransport = isLanNetworkTransport()
        val hasLnp = hasLocalNetworkPermission(this)
        when {
            lanTransport && !hasLnp -> "$base (缺少本地网络权限)"
            lanTransport -> "$base (LAN优先)"
            else -> "$base (外网)"
        }
    }.getOrDefault("未知网络")

    private val mediaSyncDebounceJob = AtomicReference<Job?>(null)

    private fun watchLocalMediaForSync() {
        val observer = object : ContentObserver(Handler(Looper.getMainLooper())) {
            override fun onChange(selfChange: Boolean) {
                if (_connection.value == null || photoSync.status.value.isRunning) return
                val job = scope.launch {
                    kotlinx.coroutines.delay(5_000)
                    if (!photoSync.status.value.isRunning) {
                        scheduleSyncIfEnabled(manual = false, trigger = PhotoSyncStore.TRIGGER_LOCAL)
                    }
                }
                mediaSyncDebounceJob.getAndSet(job)?.cancel()
            }
        }
        try {
            contentResolver.registerContentObserver(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true, observer)
            contentResolver.registerContentObserver(MediaStore.Video.Media.EXTERNAL_CONTENT_URI, true, observer)
        } catch (_: Throwable) {}
    }

    private val remoteSyncDebounceJob = AtomicReference<Job?>(null)

    private fun onRemoteSyncInit(
        categories: List<com.tinyfish.jeekphoto.data.LiveRemoteCategory>,
        phoneSyncEnabled: Boolean,
        photoRootConfigured: Boolean?,
    ) {
        if (photoRootConfigured != null) {
            _connection.value?.updatePhotoRootConfigured(photoRootConfigured)
        }
        photoSync.setLiveRemoteCategories(categories, phoneSyncEnabled)
        if (!phoneSyncEnabled) return
        scope.launch {
            val conn = _connection.value ?: return@launch
            val deviceId = PhotoSyncStore.scopeKey(conn.config)
            val syncPhotos = settings.syncPhotosNow()
            val syncScreenshots = settings.syncScreenshotsNow()
            val needsSync = categories.any { cat ->
                val enabled = when (cat.category) {
                    SyncCategory.PHOTOS -> syncPhotos
                    SyncCategory.SCREENSHOTS -> syncScreenshots
                }
                enabled && cat.configured && cat.directoryExists && cat.markerValid &&
                    cat.revision > 0L &&
                    cat.revision != photoSync.lastRemoteRevision(deviceId, cat.category)
            }
            if (!needsSync) return@launch
            if (syncNetworkBlock() != SyncNetworkBlock.None) return@launch
            if (!photoSync.status.value.isRunning) {
                scheduleSyncIfEnabled(manual = false, trigger = PhotoSyncStore.TRIGGER_REMOTE)
            }
        }
    }

    private fun onRemoteSyncEvent(event: com.tinyfish.jeekphoto.data.RemoteSyncChangeEvent) {
        val conn = _connection.value ?: return
        if (photoSync.isLiveRemotePhoneSyncEnabled() == false) return
        val deviceId = PhotoSyncStore.scopeKey(conn.config)
        if (!photoSync.stageInlineRemoteDelta(deviceId, event)) {
            photoSync.bumpLiveRemoteRevision(event.category, event.revision)
        }
        scope.launch {
            val categoryEnabled = when (event.category) {
                SyncCategory.PHOTOS -> settings.syncPhotosNow()
                SyncCategory.SCREENSHOTS -> settings.syncScreenshotsNow()
            }
            if (!categoryEnabled) return@launch
            if (event.revision <= photoSync.lastRemoteRevision(deviceId, event.category)) return@launch
            if (syncNetworkBlock() != SyncNetworkBlock.None) return@launch

            val job = scope.launch {
                kotlinx.coroutines.delay(500)
                if (!photoSync.status.value.isRunning) {
                    scheduleSyncIfEnabled(manual = false, trigger = PhotoSyncStore.TRIGGER_REMOTE)
                }
            }
            remoteSyncDebounceJob.getAndSet(job)?.cancel()
        }
    }

    private suspend fun updateSyncEventStream(connectedHost: String? = null) {
        val conn = _connection.value
        val host = connectedHost ?: (conn?.state?.value as? com.tinyfish.jeekphoto.net.ConnectionState.Connected)?.host
        val enabled = settings.syncPhotosNow() || settings.syncScreenshotsNow()
        if (conn != null && host != null && enabled && syncNetworkBlock() == SyncNetworkBlock.None) {
            syncEvents.start(conn, host)
        } else {
            syncEvents.stop()
        }
    }

    suspend fun refreshSyncSchedule(
        triggerImmediate: Boolean = false,
        trigger: String = PhotoSyncStore.TRIGGER_CONNECT,
    ) {
        val enabled = settings.syncPhotosNow() || settings.syncScreenshotsNow()
        val wifiOnly = settings.syncWifiOnlyNow()
        val paired = _connection.value != null
        photoSync.configurePeriodic(enabled && paired, wifiOnly)
        updateSyncEventStream()
        if (enabled && paired && triggerImmediate) {
            if (syncNetworkBlock() == SyncNetworkBlock.None) {
                photoSync.triggerSync(wifiOnly = wifiOnly, allowMeteredOnce = false, replace = false, trigger = trigger)
            }
        } else if (!enabled) {
            photoSync.requestCancel()
        }
    }

    fun scheduleSyncIfEnabled(
        manual: Boolean = false,
        allowMeteredOnce: Boolean = false,
        trigger: String = if (manual) PhotoSyncStore.TRIGGER_MANUAL else PhotoSyncStore.TRIGGER_LOCAL,
    ) {
        scope.launch {
            if (_connection.value == null) return@launch
            val enabled = settings.syncPhotosNow() || settings.syncScreenshotsNow()
            if (!enabled) return@launch
            val wifiOnly = settings.syncWifiOnlyNow()
            when (val block = syncNetworkBlock(allowMeteredOnce)) {
                SyncNetworkBlock.None -> {
                    photoSync.triggerSync(wifiOnly = wifiOnly, allowMeteredOnce = allowMeteredOnce, replace = manual, trigger = trigger)
                }
                SyncNetworkBlock.WaitingWifi -> {
                    if (manual) photoSync.markWaitingWifi()
                }
                is SyncNetworkBlock.ExcludedWifi -> {
                    if (manual) photoSync.markWaitingWifi(blockedWifiSsid = block.ssid)
                }
            }
        }
    }

    /** Wi-Fi or other unmetered network: originals load automatically and queued moves start on their own. */
    fun isUnmetered(): Boolean {
        if (BuildConfig.DEBUG && !mockWifiSsidForTesting.isNullOrBlank()) return true
        if (BuildConfig.DEBUG && forceMeteredForTesting) return false
        val manager = getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        val capabilities = manager.getNetworkCapabilities(manager.activeNetwork) ?: return false
        return capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED)
    }

    /** True when the active network uses Wi-Fi transport. */
    fun isOnWifi(): Boolean {
        if (BuildConfig.DEBUG && !mockWifiSsidForTesting.isNullOrBlank()) return true
        if (BuildConfig.DEBUG && forceMeteredForTesting) return false
        val manager = getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        val capabilities = manager.getNetworkCapabilities(manager.activeNetwork) ?: return false
        return capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
    }

    /** Normalized SSID of the currently connected Wi-Fi network, or null if not on Wi-Fi or permission missing. */
    fun currentWifiSsid(): String? {
        if (BuildConfig.DEBUG) {
            normalizeWifiSsid(mockWifiSsidForTesting)?.let { return it }
            if (forceMeteredForTesting) return null
        }
        if (!isOnWifi()) return null
        val ssid = WifiSyncHelper.readCurrentWifiSsid(this, latestCallbackWifiSsid)
        if (ssid != null) {
            latestCallbackWifiSsid = ssid
            scope.launch { settings.recordKnownWifiSsid(ssid) }
        }
        return ssid
    }

    suspend fun syncNetworkBlock(allowMeteredOnce: Boolean = false): SyncNetworkBlock =
        syncNetworkBlock(
            wifiOnly = settings.syncWifiOnlyNow(),
            allowMeteredOnce = allowMeteredOnce,
            excludedWifiSsids = settings.syncExcludedWifisNow(),
        )

    fun syncNetworkBlock(
        wifiOnly: Boolean,
        allowMeteredOnce: Boolean,
        excludedWifiSsids: Collection<String>,
    ): SyncNetworkBlock = evaluateSyncNetworkPolicy(
        wifiOnly = wifiOnly,
        allowMeteredOnce = allowMeteredOnce,
        isUnmetered = isUnmetered(),
        isOnWifi = isOnWifi(),
        currentWifiSsid = currentWifiSsid(),
        excludedWifiSsids = excludedWifiSsids,
    )

    /** Whether the phone is currently on a metered mobile network (as opposed to offline). */
    fun isCellularNetwork(): Boolean {
        if (BuildConfig.DEBUG && forceMeteredForTesting) return true
        val manager = getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        val capabilities = manager.getNetworkCapabilities(manager.activeNetwork) ?: return false
        return capabilities.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) &&
            !capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED)
    }

    companion object {
        lateinit var instance: JeekPhotoApp
            private set

        private const val MB = 1024L * 1024
        const val MIN_FULL_CACHE_MB = 200L
        const val MIN_THUMB_CACHE_MB = 100L
    }
}

/** Grid thumbnails and full-size images (previews, originals) are cached separately. */
data class ImageLoaders(val thumbs: ImageLoader, val full: ImageLoader)
