package com.tinyfish.jeekphoto.data

import android.content.Context
import android.net.Uri
import androidx.work.CoroutineWorker
import androidx.work.WorkerParameters
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.api.models.SyncConflictRenameRequest
import com.tinyfish.jeekphoto.api.models.SyncDeleteRequest
import com.tinyfish.jeekphoto.api.models.SyncProgressReport
import com.tinyfish.jeekphoto.net.ServerConnection
import java.io.IOException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

/**
 * Executes bidirectional photo and screenshot synchronization between the phone and PC.
 * Compares files by size and modification time, uses persisted sync baselines to distinguish
 * deletions from new files, respects Wi-Fi-only settings, and reports live progress to both
 * the phone main screen and the PC management window.
 */
class PhotoSyncWorker(context: Context, params: WorkerParameters) : CoroutineWorker(context, params) {
    override suspend fun doWork(): Result = runMutex.withLock {
        withContext(Dispatchers.IO) {
            val app = applicationContext as JeekPhotoApp
            val store = app.photoSync
            val connection = app.connection.value ?: return@withContext Result.success()
            val syncPhotos = app.settings.syncPhotosNow()
            val syncScreenshots = app.settings.syncScreenshotsNow()
            val enabledCategories = buildList {
                if (syncPhotos) add(SyncCategory.PHOTOS)
                if (syncScreenshots) add(SyncCategory.SCREENSHOTS)
            }
            if (enabledCategories.isEmpty()) {
                return@withContext Result.success()
            }

            val wifiOnly = app.settings.syncWifiOnlyNow()
            val allowMeteredOnce = inputData.getBoolean(PhotoSyncStore.KEY_ALLOW_METERED_ONCE, false)
            val isManual = inputData.getBoolean(PhotoSyncStore.KEY_MANUAL, false)

            if (wifiOnly && !allowMeteredOnce && !app.isUnmetered()) {
                store.markWaitingWifi()
                return@withContext Result.success()
            }

            if (!LocalPhotos.hasAccess(app)) {
                store.finishRun(0, 0, 0, 0, error = "尚未授予手机照片访问权限", showBannerIfIdle = isManual)
                return@withContext Result.success()
            }

            val deviceId = connection.config.deviceId.ifBlank { "default" }
            var uploaded = 0
            var downloaded = 0
            var deletedRemote = 0
            var deletedLocal = 0

            try {
                store.beginRun(enabledCategories.first(), "正在连接电脑检查同步配置…")
                reportServerProgress(connection, active = true, category = enabledCategories.first(), phase = "扫描中", done = 0, total = 0, currentFile = "", uploaded = 0, downloaded = 0, deletedRemote = 0, deletedLocal = 0)

                // First clean up any pending local deletes that are already gone or can now be deleted silently.
                deletedLocal += processExistingPendingLocalDeletes(app, store, deviceId)

                val configResponse = connection.sync.getSyncConfig()
                if (!configResponse.isSuccessful || configResponse.body() == null) {
                    val code = configResponse.code()
                    throw IOException("获取电脑同步配置失败（HTTP $code）")
                }
                val configByCategory = configResponse.body()!!.categories.associateBy { it.category }

                val plans = ArrayList<CategoryPlan>()
                var unconfiguredCount = 0
                var missingDirError: String? = null

                for (category in enabledCategories) {
                    if (isStopped || store.cancelRequested) {
                        reportServerProgress(connection, active = false, category = category, phase = "已取消", done = 0, total = 0, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                        return@withContext Result.success()
                    }
                    val catCfg = configByCategory[category]
                    if (catCfg == null || !catCfg.configured) {
                        unconfiguredCount++
                        continue
                    }
                    if (!catCfg.directoryExists) {
                        missingDirError = "电脑端“${categoryLabel(category)}”同步目录不存在，请检查磁盘或重新配置"
                        continue
                    }

                    store.updateProgress(
                        state = SyncRunState.SCANNING,
                        category = category,
                        phase = "正在扫描${categoryLabel(category)}…",
                        done = 0,
                        total = 0,
                        currentFile = "",
                        uploaded = uploaded,
                        downloaded = downloaded,
                        deletedRemote = deletedRemote,
                        deletedLocal = deletedLocal,
                    )

                    val manifestResp = connection.sync.getSyncManifest(category)
                    if (!manifestResp.isSuccessful || manifestResp.body() == null) {
                        throw IOException("读取电脑${categoryLabel(category)}清单失败（HTTP ${manifestResp.code()}）")
                    }
                    val manifest = manifestResp.body()!!
                    store.ensureDirectoryKey(deviceId, category, manifest.directoryKey)

                    val localFiles = scanLocalSyncFiles(app, category)
                    val remoteFiles = manifest.files.map { RemoteSyncItem(it.fileName, it.propertySize, it.lastModifiedMs) }
                    val baseline = store.getBaseline(deviceId, category).entries
                    val skippedUris = hiddenUrisOf(app.moveQueue.jobs.value)
                    val pendingDeleteKeys = store.pendingDeletesFor(category).mapTo(HashSet()) { syncKeyOf(it.fileName) }

                    val allActions = planCategorySync(
                        localFiles = localFiles,
                        remoteFiles = remoteFiles,
                        baseline = baseline,
                        skippedLocalUris = skippedUris,
                        pendingLocalDeleteKeys = pendingDeleteKeys,
                    )

                    val workActions = ArrayList<SyncAction>()
                    val now = System.currentTimeMillis()
                    for (action in allActions) {
                        when (action) {
                            is SyncAction.RecordBaselineOnly -> {
                                store.putBaselineEntry(
                                    deviceId,
                                    category,
                                    manifest.directoryKey,
                                    SyncBaselineEntry(
                                        fileName = action.fileName,
                                        size = action.size,
                                        localMtimeMs = action.localMtimeMs,
                                        remoteMtimeMs = action.remoteMtimeMs,
                                        syncedAtMs = now,
                                    ),
                                )
                            }
                            is SyncAction.PruneBaseline -> {
                                store.removeBaselineEntry(deviceId, category, action.fileName)
                            }
                            else -> workActions += action
                        }
                    }

                    plans += CategoryPlan(category, manifest.directoryKey, workActions)
                }

                if (plans.isEmpty()) {
                    val errorMsg = missingDirError
                        ?: if (unconfiguredCount > 0) "请先在电脑管理窗口的“同步”页指定本地同步目录" else null
                    reportServerProgress(connection, active = false, category = null, phase = "完成", done = 0, total = 0, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal, error = errorMsg)
                    store.finishRun(uploaded, downloaded, deletedRemote, deletedLocal, error = errorMsg, showBannerIfIdle = isManual)
                    return@withContext Result.success()
                }

                val totalActions = plans.sumOf { it.actions.size }
                var doneActions = 0

                for (plan in plans) {
                    val cat = plan.category
                    for (action in plan.actions) {
                        if (isStopped || store.cancelRequested) {
                            reportServerProgress(connection, active = false, category = cat, phase = "已取消", done = doneActions, total = totalActions, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                            return@withContext Result.success()
                        }
                        if (wifiOnly && !allowMeteredOnce && !app.isUnmetered()) {
                            reportServerProgress(connection, active = false, category = cat, phase = "等待 Wi-Fi", done = doneActions, total = totalActions, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                            store.markWaitingWifi()
                            return@withContext Result.success()
                        }

                        val phaseText = actionPhase(action)
                        store.updateProgress(
                            state = SyncRunState.SYNCING,
                            category = cat,
                            phase = phaseText,
                            done = doneActions,
                            total = totalActions,
                            currentFile = action.fileName,
                            uploaded = uploaded,
                            downloaded = downloaded,
                            deletedRemote = deletedRemote,
                            deletedLocal = deletedLocal,
                        )
                        reportServerProgress(
                            connection,
                            active = true,
                            category = cat,
                            phase = phaseText,
                            done = doneActions,
                            total = totalActions,
                            currentFile = action.fileName,
                            uploaded = uploaded,
                            downloaded = downloaded,
                            deletedRemote = deletedRemote,
                            deletedLocal = deletedLocal,
                        )

                        when (action) {
                            is SyncAction.Upload -> {
                                val resp = uploadSyncFile(app, connection, cat, action.local, action.overwrite)
                                store.putBaselineEntry(
                                    deviceId,
                                    cat,
                                    plan.directoryKey,
                                    SyncBaselineEntry(
                                        fileName = resp.fileName,
                                        size = resp.propertySize,
                                        localMtimeMs = action.local.lastModifiedMs,
                                        remoteMtimeMs = resp.lastModifiedMs,
                                        syncedAtMs = System.currentTimeMillis(),
                                    ),
                                )
                                uploaded++
                            }

                            is SyncAction.Download -> {
                                val saved = downloadSyncFile(app, connection, cat, action.remote, action.replaceExisting)
                                store.putBaselineEntry(
                                    deviceId,
                                    cat,
                                    plan.directoryKey,
                                    SyncBaselineEntry(
                                        fileName = action.remote.fileName,
                                        size = saved.size,
                                        localMtimeMs = saved.actualLocalMtimeMs,
                                        remoteMtimeMs = saved.remoteMtimeMs,
                                        syncedAtMs = System.currentTimeMillis(),
                                    ),
                                )
                                downloaded++
                            }

                            is SyncAction.DeleteRemote -> {
                                val resp = connection.sync.deleteSyncFile(
                                    SyncDeleteRequest(
                                        category = cat,
                                        fileName = action.remote.fileName,
                                        expectedSize = action.remote.size,
                                        expectedLastModifiedMs = action.remote.lastModifiedMs,
                                    ),
                                )
                                if (!resp.isSuccessful || resp.body() == null) {
                                    throw IOException("删除电脑文件失败：${action.remote.fileName}（HTTP ${resp.code()}）")
                                }
                                if (resp.body()!!.deleted) {
                                    store.removeBaselineEntry(deviceId, cat, action.remote.fileName)
                                    deletedRemote++
                                }
                            }

                            is SyncAction.DeleteLocal -> {
                                if (canDeleteSilently(app, mediaStore = true, albumId = "")) {
                                    when (deleteLocalPhotoSilent(app, Uri.parse(action.local.uri), mediaStore = true)) {
                                        SilentDeleteOutcome.DELETED -> {
                                            store.removeBaselineEntry(deviceId, cat, action.local.fileName)
                                            deletedLocal++
                                        }
                                        SilentDeleteOutcome.NEEDS_CONSENT, SilentDeleteOutcome.FAILED -> {
                                            store.addPendingLocalDelete(
                                                PendingLocalDelete(
                                                    category = cat,
                                                    fileName = action.local.fileName,
                                                    uri = action.local.uri,
                                                    size = action.local.size,
                                                    localMtimeMs = action.local.lastModifiedMs,
                                                ),
                                            )
                                        }
                                    }
                                } else {
                                    store.addPendingLocalDelete(
                                        PendingLocalDelete(
                                            category = cat,
                                            fileName = action.local.fileName,
                                            uri = action.local.uri,
                                            size = action.local.size,
                                            localMtimeMs = action.local.lastModifiedMs,
                                        ),
                                    )
                                }
                            }

                            is SyncAction.ResolveConflict -> {
                                val renamedResp = connection.sync.renameSyncConflict(
                                    SyncConflictRenameRequest(category = cat, fileName = action.remote.fileName),
                                )
                                if (!renamedResp.isSuccessful || renamedResp.body() == null) {
                                    throw IOException("保留冲突副本失败：${action.remote.fileName}（HTTP ${renamedResp.code()}）")
                                }
                                val renamed = renamedResp.body()!!
                                val upResp = uploadSyncFile(app, connection, cat, action.local, overwrite = true)
                                store.putBaselineEntry(
                                    deviceId,
                                    cat,
                                    plan.directoryKey,
                                    SyncBaselineEntry(
                                        fileName = upResp.fileName,
                                        size = upResp.propertySize,
                                        localMtimeMs = action.local.lastModifiedMs,
                                        remoteMtimeMs = upResp.lastModifiedMs,
                                        syncedAtMs = System.currentTimeMillis(),
                                    ),
                                )
                                uploaded++

                                val conflictRemote = RemoteSyncItem(renamed.newFileName, renamed.propertySize, renamed.lastModifiedMs)
                                val downSaved = downloadSyncFile(app, connection, cat, conflictRemote, replaceExisting = null)
                                store.putBaselineEntry(
                                    deviceId,
                                    cat,
                                    plan.directoryKey,
                                    SyncBaselineEntry(
                                        fileName = renamed.newFileName,
                                        size = downSaved.size,
                                        localMtimeMs = downSaved.actualLocalMtimeMs,
                                        remoteMtimeMs = downSaved.remoteMtimeMs,
                                        syncedAtMs = System.currentTimeMillis(),
                                    ),
                                )
                                downloaded++
                            }

                            is SyncAction.RecordBaselineOnly, is SyncAction.PruneBaseline -> Unit
                        }

                        doneActions++
                        store.updateProgress(
                            state = SyncRunState.SYNCING,
                            category = cat,
                            phase = phaseText,
                            done = doneActions,
                            total = totalActions,
                            currentFile = action.fileName,
                            uploaded = uploaded,
                            downloaded = downloaded,
                            deletedRemote = deletedRemote,
                            deletedLocal = deletedLocal,
                        )
                    }
                }

                reportServerProgress(
                    connection,
                    active = false,
                    category = null,
                    phase = "完成",
                    done = totalActions,
                    total = totalActions,
                    currentFile = "",
                    uploaded = uploaded,
                    downloaded = downloaded,
                    deletedRemote = deletedRemote,
                    deletedLocal = deletedLocal,
                    error = missingDirError,
                )
                store.finishRun(
                    uploaded = uploaded,
                    downloaded = downloaded,
                    deletedRemote = deletedRemote,
                    deletedLocal = deletedLocal,
                    error = missingDirError,
                    showBannerIfIdle = isManual,
                )
                Result.success()
            } catch (e: CancellationException) {
                reportServerProgress(connection, active = false, category = null, phase = "已取消", done = 0, total = 0, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                throw e
            } catch (e: IOException) {
                if (store.cancelRequested) {
                    return@withContext Result.success()
                }
                if (wifiOnly && !allowMeteredOnce && !app.isUnmetered()) {
                    store.markWaitingWifi()
                    return@withContext Result.success()
                }
                val msg = e.message?.takeIf { it.isNotBlank() } ?: "同步失败，请检查网络连接"
                reportServerProgress(connection, active = false, category = null, phase = "出错", done = 0, total = 0, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal, error = msg)
                store.finishRun(uploaded, downloaded, deletedRemote, deletedLocal, error = msg, showBannerIfIdle = isManual)
                if (isManual) Result.success() else Result.retry()
            } catch (e: Exception) {
                val msg = e.message?.takeIf { it.isNotBlank() } ?: "同步失败"
                reportServerProgress(connection, active = false, category = null, phase = "出错", done = 0, total = 0, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal, error = msg)
                store.finishRun(uploaded, downloaded, deletedRemote, deletedLocal, error = msg, showBannerIfIdle = isManual)
                Result.success()
            }
        }
    }

    private suspend fun processExistingPendingLocalDeletes(
        app: JeekPhotoApp,
        store: PhotoSyncStore,
        deviceId: String,
    ): Int {
        val pending = store.status.value.pendingLocalDeletes
        if (pending.isEmpty()) return 0
        val canSilent = canDeleteSilently(app, mediaStore = true, albumId = "")
        val removedUris = HashSet<String>()
        for (item in pending) {
            val uri = Uri.parse(item.uri)
            val exists = runCatching {
                app.contentResolver.query(uri, arrayOf(android.provider.MediaStore.MediaColumns._ID), null, null, null)
                    ?.use { it.moveToFirst() } == true
            }.getOrDefault(false)
            if (!exists) {
                removedUris += item.uri
            } else if (canSilent) {
                if (deleteLocalPhotoSilent(app, uri, mediaStore = true) == SilentDeleteOutcome.DELETED) {
                    removedUris += item.uri
                }
            }
        }
        if (removedUris.isNotEmpty()) {
            store.markPendingLocalDeletesRemoved(deviceId, removedUris)
        }
        return removedUris.size
    }

    private suspend fun reportServerProgress(
        connection: ServerConnection,
        active: Boolean,
        category: SyncCategory?,
        phase: String,
        done: Int,
        total: Int,
        currentFile: String,
        uploaded: Int,
        downloaded: Int,
        deletedRemote: Int,
        deletedLocal: Int,
        error: String? = null,
    ) {
        val reportCategory = when (category) {
            SyncCategory.PHOTOS -> SyncProgressReport.Category.PHOTOS
            SyncCategory.SCREENSHOTS -> SyncProgressReport.Category.SCREENSHOTS
            null -> null
        }
        runCatching {
            connection.sync.reportSyncProgress(
                SyncProgressReport(
                    active = active,
                    category = reportCategory,
                    phase = phase,
                    done = done,
                    total = total,
                    currentFile = currentFile,
                    uploaded = uploaded,
                    downloaded = downloaded,
                    deletedRemote = deletedRemote,
                    deletedLocal = deletedLocal,
                    error = error,
                ),
            )
        }
    }

    private fun categoryLabel(category: SyncCategory): String = when (category) {
        SyncCategory.PHOTOS -> "照片"
        SyncCategory.SCREENSHOTS -> "截图"
    }

    private fun actionPhase(action: SyncAction): String = when (action) {
        is SyncAction.Upload -> "上传"
        is SyncAction.Download -> "下载"
        is SyncAction.DeleteRemote -> "同步删除电脑文件"
        is SyncAction.DeleteLocal -> "同步删除手机文件"
        is SyncAction.ResolveConflict -> "保留冲突副本"
        is SyncAction.RecordBaselineOnly, is SyncAction.PruneBaseline -> "更新记录"
    }

    private data class CategoryPlan(
        val category: SyncCategory,
        val directoryKey: String,
        val actions: List<SyncAction>,
    )

    companion object {
        private val runMutex = Mutex()
    }
}
