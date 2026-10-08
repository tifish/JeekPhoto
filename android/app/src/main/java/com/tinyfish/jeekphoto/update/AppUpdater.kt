package com.tinyfish.jeekphoto.update

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.Settings
import androidx.core.content.FileProvider
import com.tinyfish.jeekphoto.BuildConfig
import com.tinyfish.jeekphoto.api.models.AppRelease
import com.tinyfish.jeekphoto.net.ServerConnection
import java.io.File
import java.io.IOException
import java.security.MessageDigest
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.withContext
import okhttp3.Request

sealed interface UpdateState {
    data object Idle : UpdateState
    data object Checking : UpdateState
    data object UpToDate : UpdateState
    data class Available(val release: AppRelease) : UpdateState
    data class Downloading(val release: AppRelease, val progress: Float) : UpdateState
    /** The user has to allow this app to install apps once; then [AppUpdater.install] again. */
    data class NeedsPermission(val file: File) : UpdateState
    data class Failed(val message: String) : UpdateState
}

/**
 * Self-update from the paired server: compares the server's APK with this build, downloads it
 * over the pinned connection, checks its SHA-256 and hands it to the system installer. Only an
 * APK with this app's own package id is offered, so a debug build never "updates" to release.
 */
object AppUpdater {
    private val _state = MutableStateFlow<UpdateState>(UpdateState.Idle)
    val state: StateFlow<UpdateState> = _state

    /** A newer version on the server; the home screen shows an update button while it is set. */
    private val _available = MutableStateFlow<AppRelease?>(null)
    val available: StateFlow<AppRelease?> = _available

    private var lastQuietCheck = 0L

    /** The version the user answered "later" to; it is not offered in a dialog again this run. */
    private var postponedVersion = 0L

    val currentVersion: Int get() = BuildConfig.VERSION_CODE

    /**
     * A quiet check (app start, back to the foreground) runs at most every 10 minutes and only
     * pops up a dialog for a version not postponed yet; a manual check also reports "up to date"
     * and errors.
     */
    suspend fun check(context: Context, connection: ServerConnection, manual: Boolean) {
        if (!manual) {
            val now = System.currentTimeMillis()
            if (now - lastQuietCheck < QUIET_INTERVAL_MS) return
            lastQuietCheck = now
        }
        if (manual) _state.value = UpdateState.Checking
        val release = try {
            val response = connection.app.getAppRelease()
            if (response.code() == 404) null else response.body()
        } catch (e: Exception) {
            if (manual) _state.value = UpdateState.Failed("无法连接服务器：${e.message}")
            return
        }
        val newer = release?.takeIf { it.applicationId == context.packageName && it.versionCode > BuildConfig.VERSION_CODE }
        _available.value = newer
        val busy = _state.value is UpdateState.Downloading || _state.value is UpdateState.NeedsPermission
        when {
            busy -> Unit
            newer != null && (manual || newer.versionCode != postponedVersion) -> _state.value = UpdateState.Available(newer)
            manual -> _state.value = UpdateState.UpToDate
            _state.value is UpdateState.Checking -> _state.value = UpdateState.Idle
        }
    }

    /** Shows the update dialog again, from the home screen's update button. */
    fun offer() {
        _available.value?.let { _state.value = UpdateState.Available(it) }
    }

    fun dismiss() {
        (_state.value as? UpdateState.Available)?.let { postponedVersion = it.release.versionCode }
        _state.value = UpdateState.Idle
    }

    private const val QUIET_INTERVAL_MS = 10 * 60 * 1000L

    suspend fun download(context: Context, connection: ServerConnection, release: AppRelease) {
        _state.value = UpdateState.Downloading(release, 0f)
        val directory = File(context.cacheDir, "updates").apply { mkdirs() }
        directory.listFiles()?.forEach { it.delete() }
        val target = File(directory, "JeekPhoto-${release.versionCode}.apk")
        try {
            withContext(Dispatchers.IO) {
                val request = Request.Builder().url("${ServerConnection.BASE_URL}api/v1/app/apk").build()
                connection.client.newCall(request).execute().use { response ->
                    if (!response.isSuccessful) throw IOException("HTTP ${response.code}")
                    val digest = MessageDigest.getInstance("SHA-256")
                    val total = response.body.contentLength().takeIf { it > 0 } ?: release.propertySize
                    var done = 0L
                    response.body.byteStream().use { input ->
                        target.outputStream().use { output ->
                            val buffer = ByteArray(64 * 1024)
                            while (true) {
                                val read = input.read(buffer)
                                if (read < 0) break
                                output.write(buffer, 0, read)
                                digest.update(buffer, 0, read)
                                done += read
                                _state.value = UpdateState.Downloading(release, (done.toFloat() / total).coerceIn(0f, 1f))
                            }
                        }
                    }
                    val hash = digest.digest().joinToString("") { "%02X".format(it) }
                    if (!hash.equals(release.sha256, ignoreCase = true)) throw IOException("安装包校验失败")
                }
            }
        } catch (e: Exception) {
            target.delete()
            _state.value = UpdateState.Failed("下载失败：${e.message}")
            return
        }
        install(context, target)
    }

    /** Opens the system installer, or asks for the "install unknown apps" permission first. */
    fun install(context: Context, file: File) {
        if (!context.packageManager.canRequestPackageInstalls()) {
            _state.value = UpdateState.NeedsPermission(file)
            context.startActivity(
                Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${context.packageName}"))
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            )
            return
        }
        val uri = FileProvider.getUriForFile(context, "${context.packageName}.files", file)
        context.startActivity(
            Intent(Intent.ACTION_VIEW)
                .setDataAndType(uri, "application/vnd.android.package-archive")
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        )
        _state.value = UpdateState.Idle
    }
}
