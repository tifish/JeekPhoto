package com.tinyfish.jeekphoto

import android.app.Application
import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import coil3.ImageLoader
import coil3.disk.DiskCache
import coil3.network.okhttp.OkHttpNetworkFetcherFactory
import coil3.request.crossfade
import com.tinyfish.jeekphoto.data.PairingConfig
import com.tinyfish.jeekphoto.data.Settings
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.offline.OfflineInterceptor
import com.tinyfish.jeekphoto.offline.OfflineStore
import java.io.File
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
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

    private val _imageLoader = MutableStateFlow<ImageLoader?>(null)
    val imageLoader: StateFlow<ImageLoader?> = _imageLoader

    private val fallbackClient by lazy { OkHttpClient() }

    val imageCacheDirectory: File get() = File(cacheDir, "images")

    /** Items the user chose to keep on the phone. */
    val offline: OfflineStore by lazy { OfflineStore(this) }

    override fun onCreate() {
        super.onCreate()
        instance = this
        settings = Settings(this)
        runBlocking { settings.currentPairing() }?.let { connect(it) }
        rebuildImageLoader(runBlocking { settings.cacheSizeMbNow() })
        watchNetwork()
        if (_connection.value != null && offline.sets.value.any { !it.isComplete }) OfflineStore.scheduleDownload(this)
    }

    suspend fun pairWith(config: PairingConfig) {
        settings.savePairing(config)
        connect(config)
    }

    suspend fun unpair() {
        settings.clearPairing()
        _connection.value = null
        _imageLoader.value?.let { loader ->
            loader.memoryCache?.clear()
            loader.diskCache?.clear()
        }
    }

    private fun connect(config: PairingConfig) {
        val connection = ServerConnection(config, settings, scope)
        _connection.value = connection
        connection.connect()
    }

    /** Recreates the loader with a new disk cache limit; the cached files stay. */
    fun rebuildImageLoader(cacheSizeMb: Int) {
        _imageLoader.value?.shutdown()
        // Requests go through whatever connection is current, so pairing again needs no new loader.
        val callFactory = Call.Factory { request -> (_connection.value?.client ?: fallbackClient).newCall(request) }
        _imageLoader.value = ImageLoader.Builder(this)
            .components {
                add(OfflineInterceptor(offline))
                add(OkHttpNetworkFetcherFactory(callFactory = { callFactory }))
            }
            .diskCache {
                DiskCache.Builder()
                    .directory(imageCacheDirectory.toOkioPath())
                    .maxSizeBytes(cacheSizeMb.toLong() * 1024 * 1024)
                    .build()
            }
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
            }
        })
    }

    /** Wi-Fi or other unmetered network: originals load automatically when zooming in. */
    fun isUnmetered(): Boolean {
        val manager = getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        val capabilities = manager.getNetworkCapabilities(manager.activeNetwork) ?: return false
        return capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED)
    }

    companion object {
        lateinit var instance: JeekPhotoApp
            private set
    }
}
