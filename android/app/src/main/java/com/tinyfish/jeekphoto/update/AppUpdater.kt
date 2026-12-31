package com.tinyfish.jeekphoto.update

import android.app.Activity
import android.app.ActivityOptions
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.net.Uri
import android.os.Build
import android.provider.Settings
import android.util.Log
import androidx.core.content.IntentCompat
import com.tinyfish.jeekphoto.BuildConfig
import com.tinyfish.jeekphoto.MainActivity
import com.tinyfish.jeekphoto.api.models.AppRelease
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import com.tinyfish.jeekphoto.util.HttpStatusException
import java.io.File
import java.io.IOException
import java.security.MessageDigest
import java.util.UUID
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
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
    data class Installing(val sessionId: Int? = null, val awaitingConfirmation: Boolean = false) : UpdateState
    data class Failed(val message: String, val details: String? = null) : UpdateState
}

/**
 * Self-update from the paired server: compares the server's APK with this build, downloads it
 * over the pinned connection, checks its SHA-256 and hands it to the system installer. Only an
 * APK with this app's own package id is offered, so a debug build never "updates" to release.
 */
object AppUpdater {
    private const val TAG = "JeekPhotoUpdate"
    private const val PREFS = "app_update_install"
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    @Volatile
    private var preparingInstall = false
    @Volatile
    private var finishingSession: Int? = null
    // Controlled only by the receiver in src/debug; Release has no such entry point.
    @Volatile
    internal var forceConfirmationForTesting = false
    @Volatile
    internal var lastInstallStatus: Int? = null
    private val _state = MutableStateFlow<UpdateState>(UpdateState.Idle)
    val state: StateFlow<UpdateState> = _state

    /** A newer version on the server; the home screen shows an update button while it is set. */
    private val _available = MutableStateFlow<AppRelease?>(null)
    val available: StateFlow<AppRelease?> = _available

    @Volatile
    private var lastQuietCheck = 0L

    /** The version the user answered "later" to; it is not offered in a dialog again this run. */
    @Volatile
    private var postponedVersion = 0L

    val currentVersion: Int get() = BuildConfig.VERSION_CODE

    private fun busy() = _state.value is UpdateState.Downloading ||
        _state.value is UpdateState.NeedsPermission || _state.value is UpdateState.Installing

    /**
     * A quiet check (app start, back to the foreground) runs at most every 10 minutes and only
     * pops up a dialog for a version not postponed yet; a manual check also reports "up to date"
     * and errors. Always checks exclusively against the paired PC server (/api/v1/app).
     */
    suspend fun check(context: Context, connection: ServerConnection, manual: Boolean) {
        if (busy() || prefs(context).contains("session")) return
        if (!manual) {
            val now = System.currentTimeMillis()
            if (now - lastQuietCheck < QUIET_INTERVAL_MS) return
            lastQuietCheck = now
        }
        if (manual) _state.value = UpdateState.Checking

        val serverRelease = try {
            val response = connection.app.getAppRelease()
            when {
                response.code() == 404 -> null
                response.isSuccessful -> response.body()
                else -> {
                    if (manual) {
                        val raw = runCatching { response.errorBody()?.string() }.getOrNull()
                        val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail(raw)
                        val ex = HttpStatusException(
                            method = "GET",
                            path = "/api/v1/app",
                            host = connection.activeHost,
                            code = response.code(),
                            serverDetail = detail,
                            bodySnippet = snippet,
                        )
                        val diag = ErrorDiagnostics.format(
                            operation = "检查更新",
                            error = ex,
                            targetName = connection.config.serverName,
                            host = connection.activeHost,
                            network = connection.currentNetworkDescription(),
                        )
                        _state.value = UpdateState.Failed(diag.summary, diag.details)
                    }
                    return
                }
            }
        } catch (e: Exception) {
            if (e is CancellationException) throw e
            if (manual) {
                val diag = ErrorDiagnostics.format(
                    operation = "检查更新",
                    error = e,
                    targetName = connection.config.serverName,
                    host = connection.activeHost,
                    network = connection.currentNetworkDescription(),
                )
                _state.value = UpdateState.Failed(diag.summary, diag.details)
            }
            return
        }

        val chosen = serverRelease?.takeIf {
            it.applicationId == context.packageName && it.versionCode > BuildConfig.VERSION_CODE
        }

        _available.value = chosen
        when {
            busy() -> Unit
            chosen != null && (manual || chosen.versionCode != postponedVersion) -> _state.value = UpdateState.Available(chosen)
            manual -> _state.value = UpdateState.UpToDate
            _state.value is UpdateState.Checking -> _state.value = UpdateState.Idle
        }
    }

    /** Shows the update dialog again, from the home screen's update button. */
    fun offer() {
        if (busy()) return
        _available.value?.let { _state.value = UpdateState.Available(it) }
    }

    fun dismiss() {
        if (_state.value is UpdateState.Downloading || _state.value is UpdateState.Installing) return
        (_state.value as? UpdateState.NeedsPermission)?.file?.let { file ->
            scope.launch(Dispatchers.IO) { file.delete() }
        }
        (_state.value as? UpdateState.Available)?.let { postponedVersion = it.release.versionCode }
        _state.value = UpdateState.Idle
    }

    private const val QUIET_INTERVAL_MS = 10 * 60 * 1000L

    suspend fun download(context: Context, connection: ServerConnection, release: AppRelease) {
        if (busy()) return
        _state.value = UpdateState.Downloading(release, 0f)
        val directory = File(context.cacheDir, "updates")
        // A deferred permission-dialog cleanup must never delete a subsequent retry's file.
        val target = File(directory, "JeekPhoto-${release.versionCode}-${UUID.randomUUID()}.apk")
        try {
            withContext(Dispatchers.IO) {
                directory.mkdirs()
                directory.listFiles()?.forEach { it.delete() }
                downloadFromPairedServer(connection, release, target)
            }
        } catch (e: Exception) {
            withContext(NonCancellable + Dispatchers.IO) { target.delete() }
            if (e is CancellationException) {
                _state.value = UpdateState.Idle
                throw e
            }
            val diag = ErrorDiagnostics.format(
                operation = "下载更新包 v${release.versionCode}",
                error = e,
                targetName = connection.config.serverName,
                host = connection.activeHost,
                network = connection.currentNetworkDescription(),
                extra = listOf("目标版本" to "v${release.versionCode} (${release.propertySize} B)"),
            )
            _state.value = UpdateState.Failed(diag.summary, diag.details)
            return
        }
        install(context, target)
    }

    private suspend fun downloadFromPairedServer(connection: ServerConnection, release: AppRelease, target: File) {
        val request = Request.Builder().url("${ServerConnection.BASE_URL}api/v1/app/apk").build()
        connection.client.newCall(request).execute().use { response ->
            if (!response.isSuccessful) {
                val raw = runCatching { response.body.string() }.getOrNull()
                val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail(raw)
                throw HttpStatusException(
                    method = "GET",
                    path = "/api/v1/app/apk",
                    host = connection.activeHost,
                    code = response.code,
                    serverDetail = detail,
                    bodySnippet = snippet,
                )
            }
            val digest = MessageDigest.getInstance("SHA-256")
            val total = response.body.contentLength().takeIf { it > 0 } ?: release.propertySize
            var done = 0L
            response.body.byteStream().use { input ->
                target.outputStream().use { output ->
                    val buffer = ByteArray(64 * 1024)
                    while (true) {
                        currentCoroutineContext().ensureActive()
                        val read = input.read(buffer)
                        if (read < 0) break
                        output.write(buffer, 0, read)
                        digest.update(buffer, 0, read)
                        done += read
                        val progress = if (total > 0L) (done.toFloat() / total).coerceIn(0f, 1f) else 0f
                        _state.value = UpdateState.Downloading(release, progress)
                    }
                }
            }
            val hash = digest.digest().joinToString("") { "%02X".format(it) }
            if (done != release.propertySize || !hash.equals(release.sha256, ignoreCase = true)) {
                throw IOException(
                    "安装包校验失败（大小 actual=$done expected=${release.propertySize}，SHA256 actual=${hash.take(12)} expected=${release.sha256.take(12)}）",
                )
            }
        }
    }

    /** All supported Android versions use sessions; Android 12+ may omit confirmation. */
    suspend fun install(context: Context, file: File) {
        if (_state.value is UpdateState.Installing) return
        val app = context.applicationContext
        var sessionId: Int? = null
        var committed = false
        try {
            if (!app.packageManager.canRequestPackageInstalls()) {
                _state.value = UpdateState.NeedsPermission(file)
                context.startActivity(
                    Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${app.packageName}"))
                        .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                )
                return
            }
            preparingInstall = true
            lastInstallStatus = null
            _state.value = UpdateState.Installing()
            withContext(Dispatchers.IO) {
                val installer = app.packageManager.packageInstaller
                val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL).apply {
                    setAppPackageName(app.packageName)
                    setSize(file.length())
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                        setRequireUserAction(if (BuildConfig.DEBUG && forceConfirmationForTesting)
                            PackageInstaller.SessionParams.USER_ACTION_REQUIRED
                            else PackageInstaller.SessionParams.USER_ACTION_NOT_REQUIRED)
                    }
                }
                val id = installer.createSession(params)
                sessionId = id
                val token = UUID.randomUUID().toString()
                // Persist before commit: callbacks and recovery must also work after process death.
                check(prefs(app).edit().putInt("session", id).putString("token", token)
                    .putInt("version", currentVersion).commit()) { "无法保存安装状态" }
                installer.openSession(id).use { session ->
                    session.openWrite("base.apk", 0, file.length()).use { output ->
                        file.inputStream().use { input ->
                            val buffer = ByteArray(64 * 1024)
                            while (true) {
                                currentCoroutineContext().ensureActive()
                                val count = input.read(buffer)
                                if (count < 0) break
                                output.write(buffer, 0, count)
                            }
                        }
                        session.fsync(output)
                    }
                    currentCoroutineContext().ensureActive()
                    val options = when {
                        Build.VERSION.SDK_INT >= 36 -> ActivityOptions.makeBasic()
                            .setPendingIntentCreatorBackgroundActivityStartMode(ActivityOptions.MODE_BACKGROUND_ACTIVITY_START_ALLOW_ALWAYS)
                            .toBundle()
                        Build.VERSION.SDK_INT >= 34 -> @Suppress("DEPRECATION") ActivityOptions.makeBasic()
                            .setPendingIntentCreatorBackgroundActivityStartMode(ActivityOptions.MODE_BACKGROUND_ACTIVITY_START_ALLOWED)
                            .toBundle()
                        else -> null
                    }
                    val callback = PendingIntent.getActivity(app, id, statusIntent(app, token), pendingFlags(), options)
                    session.commit(callback.intentSender)
                    committed = true
                    Log.i(TAG, "Committed session $id; version=$currentVersion")
                }
            }
            // Do not offer cancellation while APK staging still owns an open writer.
            // A callback may already have changed the state while commit returned.
            if (_state.value == UpdateState.Installing()) _state.value = UpdateState.Installing(sessionId)
        } catch (e: Exception) {
            if (!committed) {
                withContext(NonCancellable + Dispatchers.IO) { finish(app, sessionId) }
                _state.value = if (e is CancellationException) UpdateState.Idle
                else {
                    val diag = ErrorDiagnostics.format(
                        operation = "安装更新包",
                        error = e,
                        extra = listOf(
                            "文件" to "${file.name} (${file.length()} B)",
                            "系统" to "Android API ${Build.VERSION.SDK_INT} (${app.packageName})",
                        ),
                    )
                    UpdateState.Failed(diag.summary, diag.details)
                }
            }
            if (e is CancellationException) throw e
        } finally {
            preparingInstall = false
            if (_state.value !is UpdateState.NeedsPermission) {
                withContext(NonCancellable + Dispatchers.IO) { file.delete() }
            }
        }
    }

    private fun prefs(context: Context) = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
    private fun pendingFlags() = PendingIntent.FLAG_UPDATE_CURRENT or
        (if (Build.VERSION.SDK_INT >= 31) PendingIntent.FLAG_MUTABLE else 0)
    private fun statusIntent(context: Context, token: String) = Intent(context, MainActivity::class.java)
        .setAction("${context.packageName}.INSTALL_STATUS")
        .setData(Uri.parse("jeekphoto-update://status/$token"))

    /** The exported activity only accepts callbacks bearing our private, persisted session token. */
    fun handleStatus(activity: Activity, intent: Intent?): Boolean {
        if (intent?.action != "${activity.packageName}.INSTALL_STATUS") return false
        val saved = prefs(activity)
        val id = saved.getInt("session", -1)
        val token = saved.getString("token", null)
        if (id < 0 || token == null || intent.data != statusIntent(activity, token).data ||
            intent.getIntExtra(PackageInstaller.EXTRA_SESSION_ID, -1) != id) return true
        val status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)
        lastInstallStatus = status
        Log.i(TAG, "Session $id status=$status")
        if (status == PackageInstaller.STATUS_PENDING_USER_ACTION) {
            if (_state.value == UpdateState.Installing(id, awaitingConfirmation = true)) return true
            _state.value = UpdateState.Installing(id, awaitingConfirmation = true)
            val confirm = IntentCompat.getParcelableExtra(intent, Intent.EXTRA_INTENT, Intent::class.java)
            try {
                checkNotNull(confirm) { "无法打开安装确认界面" }
                activity.startActivity(confirm)
            } catch (e: Exception) {
                val diag = ErrorDiagnostics.format(
                    operation = "启动系统安装确认",
                    error = e,
                    extra = listOf("系统" to "Android API ${Build.VERSION.SDK_INT} (session=$id)"),
                )
                complete(activity.applicationContext, id, UpdateState.Failed(diag.summary, diag.details))
            }
        } else {
            val result = when (status) {
                PackageInstaller.STATUS_SUCCESS -> UpdateState.Idle
                PackageInstaller.STATUS_FAILURE_ABORTED -> UpdateState.Failed("已取消更新")
                else -> {
                    val statusMsg = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE) ?: "未知错误"
                    val diag = ErrorDiagnostics.formatCustom(
                        summary = "安装更新失败（状态码 $status）",
                        operation = "系统安装 APK",
                        reason = "PackageInstaller status=$status: $statusMsg",
                        extra = listOf("系统" to "Android API ${Build.VERSION.SDK_INT} (${activity.packageName}, session=$id)"),
                    )
                    UpdateState.Failed(diag.summary, diag.details)
                }
            }
            if (status == PackageInstaller.STATUS_SUCCESS) _available.value = null
            complete(activity.applicationContext, id, result)
        }
        return true
    }

    private fun complete(context: Context, id: Int, result: UpdateState) {
        if (finishingSession == id) return
        finishingSession = id
        scope.launch {
            try {
                withContext(Dispatchers.IO) { finish(context, id) }
                _state.value = result
            } finally {
                finishingSession = null
            }
        }
    }

    /** Release both the system staging files and the callback; called on IO. */
    private fun finish(context: Context, id: Int?) {
        val saved = prefs(context)
        val savedId = saved.getInt("session", -1)
        if (id != null) try { context.packageManager.packageInstaller.abandonSession(id) } catch (_: Throwable) {}
        if (id == null || savedId == id) {
            saved.getString("token", null)?.let { token ->
                PendingIntent.getActivity(context, savedId, statusIntent(context, token),
                    PendingIntent.FLAG_NO_CREATE or (if (Build.VERSION.SDK_INT >= 31) PendingIntent.FLAG_MUTABLE else 0))?.cancel()
            }
            saved.edit().clear().commit()
            File(context.cacheDir, "updates").listFiles()?.forEach { it.delete() }
        }
    }

    /** Recover an install whose final callback was lost, including after process replacement. */
    suspend fun recover(context: Context) {
        if (preparingInstall || finishingSession != null) return
        val app = context.applicationContext
        val saved = prefs(app)
        val id = saved.getInt("session", -1)
        if (id < 0) return
        val installed = currentVersion > saved.getInt("version", currentVersion)
        val info = withContext(Dispatchers.IO) { app.packageManager.packageInstaller.getSessionInfo(id) }
        if (preparingInstall || finishingSession != null || saved.getInt("session", -1) != id) return
        when {
            installed -> {
                _available.value = null
                complete(app, id, UpdateState.Idle)
            }
            info == null -> {
                complete(app, id, UpdateState.Failed("更新未完成，请重试"))
            }
            _state.value !is UpdateState.Installing -> _state.value = UpdateState.Installing(id)
        }
    }

    fun cancelInstall(context: Context) {
        val id = (_state.value as? UpdateState.Installing)?.sessionId ?: return
        complete(context.applicationContext, id, UpdateState.Failed("已取消更新"))
    }
}
