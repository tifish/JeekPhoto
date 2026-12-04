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
 * Pure event-driven, minimal-traffic bidirectional photo and screenshot sync worker:
 * 1. Local triggers check MediaStore locally BEFORE any HTTP call so unrelated writes (WeChat,
 *    browsers, etc.) exit with 0 network bytes.
 * 2. When SSE already provided live PC revisions, skips GET /sync/config and (if PC revision is
 *    unchanged) skips GET /sync/manifest — uploading new phone photos directly.
 * 3. When PC changed, GET /sync/manifest?sinceRevision=... returns an incremental delta (only
 *    added/modified/deleted filenames) instead of the whole directory listing.
 * 4. Progress POSTs to PC are throttled (skipped for 1-item syncs, >=2s interval mid-sync).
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
            val trigger = inputData.getString(PhotoSyncStore.KEY_TRIGGER) ?: PhotoSyncStore.TRIGGER_MANUAL
            val isManual = inputData.getBoolean(PhotoSyncStore.KEY_MANUAL, false) || trigger == PhotoSyncStore.TRIGGER_MANUAL

            try {
                if (wifiOnly && !allowMeteredOnce && !app.isUnmetered()) {
                    if (isManual) store.markWaitingWifi()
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
                var bannerStarted = false

                fun ensureBannerStarted(category: SyncCategory, phase: String) {
                    if (!bannerStarted) {
                        bannerStarted = true
                        store.beginRun(category, phase)
                    }
                }

                try {
                    if (isManual) {
                        ensureBannerStarted(enabledCategories.first(), "正在连接电脑检查同步配置…")
                    }

                    // Clean up any pending local deletes that are already gone or can now be deleted silently.
                    deletedLocal += processExistingPendingLocalDeletes(app, store, deviceId)

                    val initialLocalToken = readLocalMediaToken(app)
                    val preScannedLocal = LinkedHashMap<SyncCategory, List<LocalSyncItem>>()

                    // Local-first zero-network filter: if woken by a MediaStore event (e.g. WeChat saved an image),
                    // verify locally whether DCIM/Camera or Screenshots actually changed BEFORE making any HTTP call.
                    if (trigger == PhotoSyncStore.TRIGGER_LOCAL && !isManual && deletedLocal == 0) {
                        var anyLocalChange = false
                        var anyUninitialized = false
                        for (category in enabledCategories) {
                            val catBaseline = store.getBaseline(deviceId, category)
                            if (catBaseline.cachedLocalFiles == null || catBaseline.directoryKey.isEmpty()) {
                                anyUninitialized = true
                                continue
                            }
                            if (initialLocalToken.isNotEmpty() && catBaseline.lastLocalMediaToken == initialLocalToken) {
                                continue
                            }
                            val scanned = scanLocalSyncFiles(app, category)
                            preScannedLocal[category] = scanned
                            if (localSnapshotsEqual(scanned, catBaseline.cachedLocalFiles)) {
                                store.updateLocalMediaTokenOnly(deviceId, category, initialLocalToken)
                            } else {
                                anyLocalChange = true
                            }
                        }
                        if (!anyLocalChange && !anyUninitialized && store.status.value.pendingLocalDeletes.isEmpty()) {
                            // Zero changes in our synced directories -> ZERO network requests!
                            return@withContext Result.success()
                        }
                    }

                    // Prefer live category metadata already pushed over SSE; only call GET /sync/config if missing or manual.
                    val liveRemote = store.liveRemoteSnapshot()
                    val configByCategory: Map<SyncCategory, LiveRemoteCategory> =
                        if (!isManual && enabledCategories.all { it in liveRemote }) {
                            liveRemote
                        } else {
                            val configResponse = connection.sync.getSyncConfig()
                            if (!configResponse.isSuccessful || configResponse.body() == null) {
                                throw IOException("获取电脑同步配置失败（HTTP ${configResponse.code()}）")
                            }
                            val fetched = configResponse.body()!!.categories.map {
                                LiveRemoteCategory(
                                    category = it.category,
                                    configured = it.configured,
                                    directoryExists = it.directoryExists,
                                    directoryKey = it.directoryKey,
                                    revision = it.revision,
                                )
                            }
                            store.setLiveRemoteCategories(fetched)
                            fetched.associateBy { it.category }
                        }

                    val plans = ArrayList<CategoryPlan>()
                    var readyCategories = 0
                    var unconfiguredCount = 0
                    var missingDirError: String? = null

                    for (category in enabledCategories) {
                        if (isStopped || store.cancelRequested) {
                            if (bannerStarted) {
                                reportServerProgress(connection, active = false, category = category, phase = "已取消", done = 0, total = 0, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                            }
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
                        readyCategories++

                        val dirReset = store.ensureDirectoryKey(deviceId, category, catCfg.directoryKey)
                        val catBaseline = store.getBaseline(deviceId, category)
                        val pendingDeletes = store.pendingDeletesFor(category)
                        val pcRevision = catCfg.revision
                        val cachedLocal = catBaseline.cachedLocalFiles
                        val cachedRemote = catBaseline.cachedRemoteFiles

                        val localTokenUnchanged = !isManual && !dirReset &&
                            initialLocalToken.isNotEmpty() &&
                            catBaseline.lastLocalMediaToken == initialLocalToken &&
                            cachedLocal != null
                        val remoteUnchanged = !isManual && !dirReset &&
                            pcRevision > 0L &&
                            catBaseline.lastRemoteRevision == pcRevision &&
                            cachedRemote != null

                        // Fast-path 1: neither MediaStore nor PC watcher changed.
                        if (localTokenUnchanged && remoteUnchanged && pendingDeletes.isEmpty()) {
                            continue
                        }

                        // Fast-path 2: reuse cached local snapshot (or pre-scanned list) with zero redundant MediaStore query.
                        val localFiles = when {
                            preScannedLocal.containsKey(category) -> preScannedLocal.getValue(category)
                            localTokenUnchanged && cachedLocal != null -> cachedLocal
                            else -> scanLocalSyncFiles(app, category)
                        }

                        // If PC didn't change and local snapshot matches cachedLocal, update token and skip HTTP completely!
                        if (!isManual && !dirReset && remoteUnchanged && pendingDeletes.isEmpty() &&
                            cachedLocal != null && localSnapshotsEqual(localFiles, cachedLocal)
                        ) {
                            store.updateLocalMediaTokenOnly(deviceId, category, initialLocalToken)
                            continue
                        }

                        // Fast-path 3: fetch incremental delta (or reuse cached remote when PC revision matches).
                        val remoteFiles: List<RemoteSyncItem>
                        val resolvedRemoteRevision: Long
                        if (remoteUnchanged && cachedRemote != null) {
                            remoteFiles = cachedRemote
                            resolvedRemoteRevision = pcRevision
                        } else {
                            ensureBannerStarted(category, "正在检查${categoryLabel(category)}变更…")
                            val sinceRev = if (isManual || dirReset) null else catBaseline.lastRemoteRevision.takeIf { it > 0L }
                            val manifestResp = connection.sync.getSyncManifest(category, sinceRevision = sinceRev, refresh = isManual)
                            if (!manifestResp.isSuccessful || manifestResp.body() == null) {
                                throw IOException("读取电脑${categoryLabel(category)}清单失败（HTTP ${manifestResp.code()}）")
                            }
                            val manifest = manifestResp.body()!!
                            resolvedRemoteRevision = manifest.revision
                            remoteFiles = when {
                                manifest.unchanged && cachedRemote != null -> cachedRemote
                                manifest.isDelta && cachedRemote != null -> applyRemoteManifestDelta(
                                    previous = cachedRemote,
                                    upserted = manifest.files.map { RemoteSyncItem(it.fileName, it.propertySize, it.lastModifiedMs) },
                                    deleted = manifest.deletedFiles ?: emptyList(),
                                )
                                else -> manifest.files.map { RemoteSyncItem(it.fileName, it.propertySize, it.lastModifiedMs) }
                            }
                        }

                        val skippedUris = hiddenUrisOf(app.moveQueue.jobs.value)
                        val pendingDeleteKeys = pendingDeletes.mapTo(HashSet()) { syncKeyOf(it.fileName) }

                        val allActions = planCategorySync(
                            localFiles = localFiles,
                            remoteFiles = remoteFiles,
                            baseline = catBaseline.entries,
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
                                        catCfg.directoryKey,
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

                        if (workActions.isEmpty()) {
                            store.updateCategoryCheckpoints(
                                deviceId = deviceId,
                                category = category,
                                directoryKey = catCfg.directoryKey,
                                remoteRevision = resolvedRemoteRevision,
                                localMediaToken = initialLocalToken,
                                localFiles = localFiles,
                                remoteFiles = remoteFiles,
                            )
                        } else {
                            plans += CategoryPlan(
                                category = category,
                                directoryKey = catCfg.directoryKey,
                                initialRemoteRevision = resolvedRemoteRevision,
                                localFiles = localFiles,
                                remoteFiles = remoteFiles,
                                actions = workActions,
                            )
                        }
                    }

                    if (readyCategories == 0) {
                        val errorMsg = missingDirError
                            ?: if (unconfiguredCount > 0) "请先在电脑管理窗口的“同步”页指定本地同步目录" else null
                        if (bannerStarted || errorMsg != null) {
                            if (errorMsg != null) {
                                reportServerProgress(connection, active = false, category = null, phase = "完成", done = 0, total = 0, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal, error = errorMsg)
                            }
                            store.finishRun(uploaded, downloaded, deletedRemote, deletedLocal, error = errorMsg, showBannerIfIdle = isManual)
                        }
                        return@withContext Result.success()
                    }

                    if (plans.isEmpty()) {
                        if (bannerStarted || deletedLocal > 0 || missingDirError != null) {
                            if (deletedLocal > 0 || missingDirError != null) {
                                reportServerProgress(connection, active = false, category = null, phase = "完成", done = 0, total = 0, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal, error = missingDirError)
                            }
                            store.finishRun(uploaded, downloaded, deletedRemote, deletedLocal, error = missingDirError, showBannerIfIdle = isManual)
                        }
                        return@withContext Result.success()
                    }

                    val totalActions = plans.sumOf { it.actions.size }
                    var doneActions = 0
                    var lastProgressPostMs = 0L

                    for (plan in plans) {
                        val cat = plan.category
                        var currentRemoteRev = plan.initialRemoteRevision
                        val updatedRemote = plan.remoteFiles.associateByTo(LinkedHashMap()) { syncKeyOf(it.fileName) }
                        val updatedLocal = plan.localFiles.associateByTo(LinkedHashMap()) { syncKeyOf(it.fileName) }
                        var localMutated = false
                        var categoryCompleted = true

                        for (action in plan.actions) {
                            if (isStopped || store.cancelRequested) {
                                categoryCompleted = false
                                reportServerProgress(connection, active = false, category = cat, phase = "已取消", done = doneActions, total = totalActions, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                                return@withContext Result.success()
                            }
                            if (wifiOnly && !allowMeteredOnce && !app.isUnmetered()) {
                                categoryCompleted = false
                                reportServerProgress(connection, active = false, category = cat, phase = "等待 Wi-Fi", done = doneActions, total = totalActions, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                                store.markWaitingWifi()
                                return@withContext Result.success()
                            }

                            val phaseText = actionPhase(action)
                            ensureBannerStarted(cat, phaseText)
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

                            // Throttle active progress POSTs to PC: skip for single-file syncs, >=2s interval otherwise.
                            val nowMs = System.currentTimeMillis()
                            if (totalActions > 1 && (lastProgressPostMs == 0L || nowMs - lastProgressPostMs >= PROGRESS_REPORT_INTERVAL_MS)) {
                                lastProgressPostMs = nowMs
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
                            }

                            when (action) {
                                is SyncAction.Upload -> {
                                    val resp = uploadSyncFile(app, connection, cat, action.local, action.overwrite)
                                    if (resp.revision > currentRemoteRev) {
                                        currentRemoteRev = resp.revision
                                        store.bumpLiveRemoteRevision(cat, resp.revision)
                                    }
                                    updatedRemote[syncKeyOf(resp.fileName)] = RemoteSyncItem(resp.fileName, resp.propertySize, resp.lastModifiedMs)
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
                                    localMutated = true
                                    updatedLocal[syncKeyOf(action.remote.fileName)] = LocalSyncItem(
                                        uri = saved.uri,
                                        fileName = action.remote.fileName,
                                        size = saved.size,
                                        lastModifiedMs = saved.actualLocalMtimeMs,
                                        isVideo = isVideoFileName(action.remote.fileName),
                                    )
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
                                    val body = resp.body()!!
                                    if (body.revision > currentRemoteRev) {
                                        currentRemoteRev = body.revision
                                        store.bumpLiveRemoteRevision(cat, body.revision)
                                    }
                                    if (body.deleted) {
                                        updatedRemote.remove(syncKeyOf(action.remote.fileName))
                                        store.removeBaselineEntry(deviceId, cat, action.remote.fileName)
                                        deletedRemote++
                                    } else {
                                        categoryCompleted = false
                                    }
                                }

                                is SyncAction.DeleteLocal -> {
                                    if (canDeleteSilently(app, mediaStore = true, albumId = "")) {
                                        when (deleteLocalPhotoSilent(app, Uri.parse(action.local.uri), mediaStore = true)) {
                                            SilentDeleteOutcome.DELETED -> {
                                                localMutated = true
                                                updatedLocal.remove(syncKeyOf(action.local.fileName))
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
                                    if (renamed.revision > currentRemoteRev) {
                                        currentRemoteRev = renamed.revision
                                        store.bumpLiveRemoteRevision(cat, renamed.revision)
                                    }

                                    val upResp = uploadSyncFile(app, connection, cat, action.local, overwrite = true)
                                    if (upResp.revision > currentRemoteRev) {
                                        currentRemoteRev = upResp.revision
                                        store.bumpLiveRemoteRevision(cat, upResp.revision)
                                    }
                                    updatedRemote[syncKeyOf(upResp.fileName)] = RemoteSyncItem(upResp.fileName, upResp.propertySize, upResp.lastModifiedMs)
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
                                    updatedRemote[syncKeyOf(renamed.newFileName)] = conflictRemote
                                    val downSaved = downloadSyncFile(app, connection, cat, conflictRemote, replaceExisting = null)
                                    localMutated = true
                                    updatedLocal[syncKeyOf(renamed.newFileName)] = LocalSyncItem(
                                        uri = downSaved.uri,
                                        fileName = renamed.newFileName,
                                        size = downSaved.size,
                                        lastModifiedMs = downSaved.actualLocalMtimeMs,
                                        isVideo = isVideoFileName(renamed.newFileName),
                                    )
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

                        if (categoryCompleted) {
                            val finalLocalToken = if (localMutated) readLocalMediaToken(app) else initialLocalToken
                            store.updateCategoryCheckpoints(
                                deviceId = deviceId,
                                category = cat,
                                directoryKey = plan.directoryKey,
                                remoteRevision = currentRemoteRev,
                                localMediaToken = finalLocalToken,
                                localFiles = updatedLocal.values.toList(),
                                remoteFiles = updatedRemote.values.toList(),
                            )
                        }
                    }

                    // Send a single completion summary to PC only when real work occurred or an error needs reporting.
                    if (uploaded > 0 || downloaded > 0 || deletedRemote > 0 || deletedLocal > 0 || missingDirError != null) {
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
                    }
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
                    if (bannerStarted) {
                        reportServerProgress(connection, active = false, category = null, phase = "已取消", done = 0, total = 0, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                    }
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
            } finally {
                // Re-arm OS ContentUriTrigger watcher so the next media change wakes sync automatically.
                val stillEnabled = app.settings.syncPhotosNow() || app.settings.syncScreenshotsNow()
                if (stillEnabled && app.connection.value != null) {
                    PhotoSyncStore.armMediaWatchWork(app, app.settings.syncWifiOnlyNow())
                }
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
        val initialRemoteRevision: Long,
        val localFiles: List<LocalSyncItem>,
        val remoteFiles: List<RemoteSyncItem>,
        val actions: List<SyncAction>,
    )

    companion object {
        private val runMutex = Mutex()
        private const val PROGRESS_REPORT_INTERVAL_MS = 2_000L
    }
}
