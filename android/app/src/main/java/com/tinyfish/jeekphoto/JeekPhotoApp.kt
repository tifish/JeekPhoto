package com.tinyfish.jeekphoto

import android.app.Application
import android.content.Context
import android.database.ContentObserver
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import coil3.ImageLoader
import coil3.disk.DiskCache
import coil3.memory.MemoryCache
import coil3.network.okhttp.OkHttpNetworkFetcherFactory
import coil3.request.crossfade
import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.data.MoveQueueStore
import com.tinyfish.jeekphoto.data.PairingConfig
import com.tinyfish.jeekphoto.data.PhotoSyncStore
import com.tinyfish.jeekphoto.data.Settings
import com.tinyfish.jeekphoto.data.SyncEventClient
import com.tinyfish.jeekphoto.data.canManageMedia
import com.tinyfish.jeekphoto.net.OfflineApiCache
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.offline.OfflineInterceptor
import com.tinyfish.jeekphoto.offline.OfflineStore
import com.tinyfish.jeekphoto.ui.GridColumns
import java.io.File
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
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

    /** Passive SSE listener for real-time PC FileSystemWatcher sync notifications. */
    private val syncEvents by lazy {
        SyncEventClient(scope) { category, revision ->
            onRemoteSyncEvent(category, revision)
        }
    }

    // Controlled only by the debug receiver in src/debug; Release always uses real network state.
    @Volatile
    internal var forceMeteredForTesting: Boolean = false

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
        if (_connection.value != null) {
            if (offline.sets.value.any { !it.isComplete }) OfflineStore.scheduleDownload(this)
            moveQueue.schedulePendingWork(canSilentDeleteAwaiting = canManageMedia())
            scope.launch { refreshSyncSchedule(triggerImmediate = true) }
        }
    }

    suspend fun pairWith(config: PairingConfig) {
        settings.savePairing(config)
        connect(settings.currentPairing() ?: config)
        refreshSyncSchedule(triggerImmediate = true)
    }

    /** Saves a hand-entered address ("host:port", "" removes it) and reconnects with it. */
    suspend fun setManualHost(host: String) {
        settings.setManualHost(host)
        settings.currentPairing()?.let { connect(it) }
    }

    suspend fun unpair() {
        syncEvents.stop()
        MoveQueueStore.cancelWork(this)
        PhotoSyncStore.cancelAllWork(this)
        settings.clearPairing()
        apiCache.clear()
        _connection.value?.close()
        _connection.value = null
        _imageLoader.value?.let { loaders ->
            loaders.full.memoryCache?.clear()
            loaders.thumbs.diskCache?.clear()
            loaders.full.diskCache?.clear()
        }
    }

    private var offlineRefresh: kotlinx.coroutines.Job? = null
    private var lastOfflineRefresh = 0L

    private fun connect(config: PairingConfig) {
        _connection.value?.close()
        val connection = ServerConnection(config, settings, scope, apiCache, isLanPreferred = ::isLanPreferredNetwork)
        _connection.value = connection
        connection.connect()
        // Whenever the server is reachable (at most hourly), bring downloaded items up to date.
        offlineRefresh?.cancel()
        offlineRefresh = scope.launch {
            connection.state.collect { state ->
                val connected = state is com.tinyfish.jeekphoto.net.ConnectionState.Connected
                val now = System.currentTimeMillis()
                if (connected && now - lastOfflineRefresh > 60 * 60 * 1000L) {
                    lastOfflineRefresh = now
                    offline.refresh(connection)
                }
                updateSyncEventStream()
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
        manager.registerDefaultNetworkCallback(object : ConnectivityManager.NetworkCallback() {
            private var last: Network? = null

            override fun onAvailable(network: Network) {
                if (last != null && last != network) _connection.value?.reconnect()
                last = network
                if (_connection.value != null && isUnmetered()) {
                    moveQueue.schedulePendingWork(canSilentDeleteAwaiting = canManageMedia())
                    scheduleSyncIfEnabled(manual = false)
                }
            }

            override fun onCapabilitiesChanged(network: Network, networkCapabilities: NetworkCapabilities) {
                if (_connection.value != null && isLanPreferredNetwork()) {
                    _connection.value?.preferLanIfAvailable()
                }
                if (_connection.value != null && isUnmetered()) {
                    moveQueue.schedulePendingWork(canSilentDeleteAwaiting = canManageMedia())
                    scheduleSyncIfEnabled(manual = false)
                }
                scope.launch { updateSyncEventStream() }
            }
        })
    }

    /** True on Wi-Fi, Ethernet, or VPN (or when active network capabilities cannot be read): try LAN first. */
    fun isLanPreferredNetwork(): Boolean {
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

    private var mediaSyncDebounceJob: kotlinx.coroutines.Job? = null

    private fun watchLocalMediaForSync() {
        val observer = object : ContentObserver(Handler(Looper.getMainLooper())) {
            override fun onChange(selfChange: Boolean) {
                if (_connection.value == null || photoSync.status.value.isRunning) return
                mediaSyncDebounceJob?.cancel()
                mediaSyncDebounceJob = scope.launch {
                    kotlinx.coroutines.delay(5_000)
                    if (!photoSync.status.value.isRunning) {
                        scheduleSyncIfEnabled(manual = false)
                    }
                }
            }
        }
        runCatching {
            contentResolver.registerContentObserver(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true, observer)
            contentResolver.registerContentObserver(MediaStore.Video.Media.EXTERNAL_CONTENT_URI, true, observer)
        }
    }

    private var remoteSyncDebounceJob: kotlinx.coroutines.Job? = null

    private fun onRemoteSyncEvent(category: SyncCategory, revision: Long) {
        scope.launch {
            val conn = _connection.value ?: return@launch
            val categoryEnabled = when (category) {
                SyncCategory.PHOTOS -> settings.syncPhotosNow()
                SyncCategory.SCREENSHOTS -> settings.syncScreenshotsNow()
            }
            if (!categoryEnabled) return@launch
            val deviceId = conn.config.deviceId.ifBlank { "default" }
            if (revision <= photoSync.lastRemoteRevision(deviceId, category)) return@launch
            val wifiOnly = settings.syncWifiOnlyNow()
            if (wifiOnly && !isUnmetered()) return@launch

            remoteSyncDebounceJob?.cancel()
            remoteSyncDebounceJob = scope.launch {
                kotlinx.coroutines.delay(500)
                if (!photoSync.status.value.isRunning) {
                    scheduleSyncIfEnabled(manual = false)
                }
            }
        }
    }

    private suspend fun updateSyncEventStream() {
        val conn = _connection.value
        val enabled = settings.syncPhotosNow() || settings.syncScreenshotsNow()
        val wifiOnly = settings.syncWifiOnlyNow()
        val allowed = conn != null && conn.isConnected && enabled && (!wifiOnly || isUnmetered())
        if (allowed && conn != null) {
            syncEvents.start(conn)
        } else {
            syncEvents.stop()
        }
    }

    suspend fun refreshSyncSchedule(triggerImmediate: Boolean = false) {
        val enabled = settings.syncPhotosNow() || settings.syncScreenshotsNow()
        val wifiOnly = settings.syncWifiOnlyNow()
        val paired = _connection.value != null
        photoSync.configurePeriodic(enabled && paired, wifiOnly)
        updateSyncEventStream()
        if (enabled && paired && triggerImmediate) {
            if (!wifiOnly || isUnmetered()) {
                photoSync.triggerSync(wifiOnly = wifiOnly, allowMeteredOnce = false, replace = false)
            }
        } else if (!enabled) {
            photoSync.requestCancel()
        }
    }

    fun scheduleSyncIfEnabled(manual: Boolean = false, allowMeteredOnce: Boolean = false) {
        scope.launch {
            if (_connection.value == null) return@launch
            val enabled = settings.syncPhotosNow() || settings.syncScreenshotsNow()
            if (!enabled) return@launch
            val wifiOnly = settings.syncWifiOnlyNow()
            if (wifiOnly && !allowMeteredOnce && !isUnmetered()) {
                if (manual) photoSync.markWaitingWifi()
                return@launch
            }
            photoSync.triggerSync(wifiOnly = wifiOnly, allowMeteredOnce = allowMeteredOnce, replace = manual)
        }
    }

    /** Wi-Fi or other unmetered network: originals load automatically and queued moves start on their own. */
    fun isUnmetered(): Boolean {
        if (BuildConfig.DEBUG && forceMeteredForTesting) return false
        val manager = getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        val capabilities = manager.getNetworkCapabilities(manager.activeNetwork) ?: return false
        return capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED)
    }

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
