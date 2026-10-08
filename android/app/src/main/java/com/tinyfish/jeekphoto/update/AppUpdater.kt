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

    private var checkedThisRun = false

    val currentVersion: String get() = "${BuildConfig.VERSION_NAME}"

    /** Checks once per app run, quietly; a manual check also reports "up to date" and errors. */
    suspend fun check(context: Context, connection: ServerConnection, manual: Boolean) {
        if (!manual && checkedThisRun) return
        checkedThisRun = true
        if (manual) _state.value = UpdateState.Checking
        val release = try {
            val response = connection.app.getAppRelease()
            if (response.code() == 404) null else response.body()
        } catch (e: Exception) {
            if (manual) _state.value = UpdateState.Failed("无法连接服务器：${e.message}")
            return
        }
        _state.value = when {
            release != null && release.applicationId == context.packageName && release.versionCode > BuildConfig.VERSION_CODE ->
                UpdateState.Available(release)
            manual -> UpdateState.UpToDate
            else -> UpdateState.Idle
        }
    }

    fun dismiss() {
        _state.value = UpdateState.Idle
    }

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
