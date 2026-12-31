package com.tinyfish.jeekphoto.data

import android.content.Context
import android.net.Uri
import android.os.BatteryManager
import android.os.PowerManager
import androidx.work.CoroutineWorker
import androidx.work.WorkerParameters
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.api.models.SyncConflictRenameRequest
import com.tinyfish.jeekphoto.api.models.SyncDeleteRequest
import com.tinyfish.jeekphoto.api.models.SyncProgressReport
import com.tinyfish.jeekphoto.api.models.SyncRenameRequest
import com.tinyfish.jeekphoto.net.ConnectionState
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import com.tinyfish.jeekphoto.util.HttpStatusException
import java.io.IOException
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext

/**
 * Pure event-driven, minimal-traffic sync worker:
 * 1. Local triggers verify MediaStore locally BEFORE any HTTP call so unrelated writes exit with 0 bytes.
 * 2. Reuses SSE live config + inline deltas so small PC edits skip both GET /config and GET /manifest.
 * 3. Supports Syncthing-compatible `.stfolder` marker checks, `.stignore` rules, and SendReceive /
 *    SendOnly / ReceiveOnly folder directions.
 * 4. Lazily detects renames via lightweight 64KB head+tail fingerprints (zero-byte rename instead of
 *    delete + re-transfer).
 * 5. Uses HTTP Range resumable downloads and 4 MiB chunked resumable uploads for large files (>= 8 MiB),
 *    plus adaptive 2x concurrency for small files over LAN when battery/thermal state allows.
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
            val excludedWifis = app.settings.syncExcludedWifisNow()
            val allowMeteredOnce = inputData.getBoolean(PhotoSyncStore.KEY_ALLOW_METERED_ONCE, false)
            val trigger = inputData.getString(PhotoSyncStore.KEY_TRIGGER) ?: PhotoSyncStore.TRIGGER_MANUAL
            val isManual = inputData.getBoolean(PhotoSyncStore.KEY_MANUAL, false) || trigger == PhotoSyncStore.TRIGGER_MANUAL

            fun currentNetworkBlock(): SyncNetworkBlock =
                app.syncNetworkBlock(wifiOnly = wifiOnly, allowMeteredOnce = allowMeteredOnce, excludedWifiSsids = excludedWifis)

            try {
                when (val block = currentNetworkBlock()) {
                    SyncNetworkBlock.None -> Unit
                    SyncNetworkBlock.WaitingWifi -> {
                        if (isManual) store.markWaitingWifi()
                        return@withContext Result.success()
                    }
                    is SyncNetworkBlock.ExcludedWifi -> {
                        if (isManual) store.markWaitingWifi(blockedWifiSsid = block.ssid)
                        return@withContext Result.success()
                    }
                }

                if (!LocalPhotos.hasAccess(app)) {
                    val diag = ErrorDiagnostics.formatCustom(
                        summary = "尚未授予手机照片访问权限",
                        operation = "检查手机存储权限",
                        targetName = connection.config.serverName,
                        network = connection.currentNetworkDescription(),
                        reason = "LocalPhotos.hasAccess == false（请在系统设置中授予照片与视频读取权限）",
                        extra = listOf("触发" to if (isManual) "手动同步" else "自动同步 ($trigger)"),
                    )
                    store.finishRun(0, 0, 0, 0, error = diag.summary, errorDetail = diag.details, showBannerIfIdle = isManual)
                    return@withContext Result.success()
                }

                val deviceId = PhotoSyncStore.scopeKey(connection.config)
                var uploaded = 0
                var downloaded = 0
                var deletedRemote = 0
                var deletedLocal = 0
                var bannerStarted = false
                val currentStage = AtomicReference("初始化同步")
                val currentCategory = AtomicReference<SyncCategory?>(null)
                val currentFileName = AtomicReference("")
                val trackedDone = AtomicInteger(0)
                val trackedTotal = AtomicInteger(0)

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
                            return@withContext Result.success()
                        }
                    }

                    // Prefer live category metadata already pushed over SSE; only call GET /sync/config if missing or manual.
                    val liveRemote = store.liveRemoteSnapshot()
                    val livePhoneSyncEnabled = store.isLiveRemotePhoneSyncEnabled()
                    val configByCategory: Map<SyncCategory, LiveRemoteCategory> =
                        if (!isManual && livePhoneSyncEnabled != null && enabledCategories.all { it in liveRemote }) {
                            if (!livePhoneSyncEnabled) {
                                store.finishRun(0, 0, 0, 0, error = null, showBannerIfIdle = false)
                                return@withContext Result.success()
                            }
                            liveRemote
                        } else {
                            currentStage.set("获取同步配置")
                            val configResponse = connection.sync.getSyncConfig()
                            if (!configResponse.isSuccessful || configResponse.body() == null) {
                                val raw = runCatching { configResponse.errorBody()?.string() }.getOrNull()
                                val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail(raw)
                                throw HttpStatusException(
                                    method = "GET",
                                    path = "/api/v1/sync/config",
                                    host = connection.activeHost,
                                    code = configResponse.code(),
                                    serverDetail = detail,
                                    bodySnippet = snippet,
                                )
                            }
                            val body = configResponse.body()!!
                            val fetched = body.categories.map {
                                LiveRemoteCategory(
                                    category = it.category,
                                    configured = it.configured,
                                    directoryExists = it.directoryExists,
                                    directoryKey = it.directoryKey,
                                    revision = it.revision,
                                    markerValid = it.markerValid,
                                )
                            }
                            store.setLiveRemoteCategories(fetched, phoneSyncEnabled = body.phoneSyncEnabled)
                            if (!body.phoneSyncEnabled) {
                                if (bannerStarted || !store.status.value.error.isNullOrBlank()) {
                                    store.finishRun(0, 0, 0, 0, error = null, showBannerIfIdle = false)
                                }
                                return@withContext Result.success()
                            }
                            fetched.associateBy { it.category }
                        }

                    val plans = ArrayList<CategoryPlan>()
                    var readyCategories = 0
                    var unconfiguredCount = 0
                    var missingDirError: String? = null
                    var missingDirDetail: String? = null

                    for (category in enabledCategories) {
                        currentCategory.set(category)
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
                            val diag = ErrorDiagnostics.formatCustom(
                                summary = "电脑端“${categoryLabel(category)}”同步目录不存在，请检查磁盘或重新配置",
                                operation = "校验电脑同步目录",
                                targetName = connection.config.serverName,
                                host = connection.activeHost,
                                network = connection.currentNetworkDescription(),
                                reason = "directoryExists=false (category=${category.value}, directoryKey=${catCfg.directoryKey.ifBlank { "空" }})",
                                extra = listOf("触发" to if (isManual) "手动同步" else "自动同步 ($trigger)"),
                            )
                            missingDirError = diag.summary
                            missingDirDetail = diag.details
                            continue
                        }
                        if (!catCfg.markerValid) {
                            val diag = ErrorDiagnostics.formatCustom(
                                summary = "电脑端“${categoryLabel(category)}”目录缺少 .stfolder 标记，已暂停同步以防误删",
                                operation = "校验电脑同步目录标记",
                                targetName = connection.config.serverName,
                                host = connection.activeHost,
                                network = connection.currentNetworkDescription(),
                                reason = "markerValid=false (category=${category.value}, directoryKey=${catCfg.directoryKey.ifBlank { "空" }})",
                                extra = listOf("触发" to if (isManual) "手动同步" else "自动同步 ($trigger)"),
                            )
                            missingDirError = diag.summary
                            missingDirDetail = diag.details
                            continue
                        }
                        readyCategories++

                        val dirReset = store.ensureDirectoryKey(deviceId, category, catCfg.directoryKey)
                        val catBaseline = store.getBaseline(deviceId, category)
                        val pendingDeletes = store.pendingDeletesFor(category)
                        val pcRevision = catCfg.revision
                        val cachedLocal = catBaseline.cachedLocalFiles
                        val cachedRemote = catBaseline.cachedRemoteFiles
                        val direction = app.settings.syncDirectionFor(category)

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
                            localTokenUnchanged -> cachedLocal
                            else -> scanLocalSyncFiles(app, category)
                        }

                        if (!isManual && !dirReset && remoteUnchanged && pendingDeletes.isEmpty() &&
                            cachedLocal != null && localSnapshotsEqual(localFiles, cachedLocal)
                        ) {
                            store.updateLocalMediaTokenOnly(deviceId, category, initialLocalToken)
                            continue
                        }

                        // Fast-path 3: reuse unchanged remote cache, or staged SSE inline delta (0 manifest RTT!),
                        // or fetch incremental delta from PC.
                        val remoteFiles: List<RemoteSyncItem>
                        val resolvedRemoteRevision: Long
                        val stagedInline = if (!isManual && !dirReset && pcRevision > 0L) {
                            store.consumeStagedRemoteSnapshot(category, catCfg.directoryKey, pcRevision)
                        } else {
                            null
                        }
                        when {
                            remoteUnchanged -> {
                                remoteFiles = cachedRemote
                                resolvedRemoteRevision = pcRevision
                            }
                            stagedInline != null -> {
                                remoteFiles = stagedInline
                                resolvedRemoteRevision = pcRevision
                            }
                            else -> {
                                currentStage.set("读取电脑${categoryLabel(category)}清单")
                                ensureBannerStarted(category, "正在检查${categoryLabel(category)}变更…")
                                val sinceRev = if (isManual || dirReset) null else catBaseline.lastRemoteRevision.takeIf { it > 0L }
                                val manifestResp = connection.sync.getSyncManifest(category, sinceRevision = sinceRev, refresh = isManual)
                                if (!manifestResp.isSuccessful || manifestResp.body() == null) {
                                    val raw = runCatching { manifestResp.errorBody()?.string() }.getOrNull()
                                    val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail(raw)
                                    throw HttpStatusException(
                                        method = "GET",
                                        path = "/api/v1/sync/manifest",
                                        host = connection.activeHost,
                                        code = manifestResp.code(),
                                        serverDetail = detail,
                                        bodySnippet = snippet,
                                    )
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
                        }

                        val skippedUris = hiddenUrisOf(app.moveQueue.jobs.value)
                        val pendingDeleteKeys = pendingDeletes.mapTo(HashSet()) { syncKeyOf(it.fileName) }

                        val rawActions = planCategorySync(
                            localFiles = localFiles,
                            remoteFiles = remoteFiles,
                            baseline = catBaseline.entries,
                            skippedLocalUris = skippedUris,
                            pendingLocalDeleteKeys = pendingDeleteKeys,
                            direction = direction,
                        )
                        // Fold same-size delete+add pairs into zero-byte renames using lazy 64KB head+tail fingerprints.
                        val allActions = foldSyncRenames(
                            actions = rawActions,
                            localFingerprintOf = { localItem -> SyncFingerprint.computeForLocalItem(app, localItem) },
                            remoteFingerprintOf = { remoteItem ->
                                runCatching {
                                    val resp = connection.sync.getSyncFingerprint(category, remoteItem.fileName)
                                    if (resp.isSuccessful) resp.body()?.fingerprint else null
                                }.getOrNull()
                            },
                        )

                        val workActions = ArrayList<SyncAction>()
                        val baselinePuts = ArrayList<SyncBaselineEntry>()
                        val baselineRemoves = ArrayList<String>()
                        val now = System.currentTimeMillis()
                        for (action in allActions) {
                            when (action) {
                                is SyncAction.RecordBaselineOnly -> {
                                    baselinePuts += SyncBaselineEntry(
                                        fileName = action.fileName,
                                        size = action.size,
                                        localMtimeMs = action.localMtimeMs,
                                        remoteMtimeMs = action.remoteMtimeMs,
                                        syncedAtMs = now,
                                    )
                                }
                                is SyncAction.PruneBaseline -> {
                                    baselineRemoves += action.fileName
                                }
                                else -> workActions += action
                            }
                        }
                        if (baselinePuts.isNotEmpty() || baselineRemoves.isNotEmpty()) {
                            store.updateBaselineBatch(deviceId, category, catCfg.directoryKey, baselinePuts, baselineRemoves)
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
                        if (missingDirError != null) {
                            reportServerProgress(connection, active = false, category = null, phase = "完成", done = 0, total = 0, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal, error = missingDirError)
                            store.finishRun(uploaded, downloaded, deletedRemote, deletedLocal, error = missingDirError, showBannerIfIdle = isManual)
                        } else if (bannerStarted || !store.status.value.error.isNullOrBlank()) {
                            // Unconfigured per-phone sync folders are normal ("do not sync"): skip silently without error.
                            store.finishRun(uploaded, downloaded, deletedRemote, deletedLocal, error = null, showBannerIfIdle = false)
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
                    var lastReportedDirection: SyncProgressReport.Direction? = null
                    val stateMutex = Mutex()
                    val smallFileParallelism = computeAdaptiveConcurrency(app, connection)

                    fun shouldPauseOrCancel(): Boolean =
                        isStopped || store.cancelRequested || currentNetworkBlock() != SyncNetworkBlock.None

                    suspend fun recordProgressLocked(
                        cat: SyncCategory,
                        phaseText: String,
                        fileName: String,
                        direction: SyncProgressReport.Direction,
                    ) {
                        ensureBannerStarted(cat, phaseText)
                        store.updateProgress(
                            state = SyncRunState.SYNCING,
                            category = cat,
                            phase = phaseText,
                            done = doneActions,
                            total = totalActions,
                            currentFile = fileName,
                            uploaded = uploaded,
                            downloaded = downloaded,
                            deletedRemote = deletedRemote,
                            deletedLocal = deletedLocal,
                        )
                        val nowMs = System.currentTimeMillis()
                        val directionChanged = lastReportedDirection != direction
                        if (totalActions > 1 && (lastProgressPostMs == 0L || directionChanged || nowMs - lastProgressPostMs >= PROGRESS_REPORT_INTERVAL_MS)) {
                            lastProgressPostMs = nowMs
                            lastReportedDirection = direction
                            reportServerProgress(
                                connection,
                                active = true,
                                category = cat,
                                phase = phaseText,
                                done = doneActions,
                                total = totalActions,
                                currentFile = fileName,
                                uploaded = uploaded,
                                downloaded = downloaded,
                                deletedRemote = deletedRemote,
                                deletedLocal = deletedLocal,
                                direction = direction,
                            )
                        }
                    }

                    for (plan in plans) {
                        val cat = plan.category
                        var currentRemoteRev = plan.initialRemoteRevision
                        val updatedRemote = plan.remoteFiles.associateByTo(LinkedHashMap()) { syncKeyOf(it.fileName) }
                        val updatedLocal = plan.localFiles.associateByTo(LinkedHashMap()) { syncKeyOf(it.fileName) }
                        var localMutated = false
                        var categoryCompleted = true

                        suspend fun executeSingleAction(action: SyncAction): Boolean {
                            if (isStopped || store.cancelRequested) {
                                categoryCompleted = false
                                return false
                            }
                            if (currentNetworkBlock() != SyncNetworkBlock.None) {
                                categoryCompleted = false
                                return false
                            }

                            val phaseText = actionPhase(action)
                            val direction = actionDirection(action)
                            currentCategory.set(cat)
                            currentStage.set(phaseText)
                            currentFileName.set(action.fileName)
                            trackedDone.set(doneActions)
                            trackedTotal.set(totalActions)
                            stateMutex.withLock { recordProgressLocked(cat, phaseText, action.fileName, direction) }

                            when (action) {
                                is SyncAction.Upload -> {
                                    val resp = uploadSyncFile(
                                        context = app,
                                        connection = connection,
                                        category = cat,
                                        item = action.local,
                                        overwrite = action.overwrite,
                                        shouldPauseOrCancel = ::shouldPauseOrCancel,
                                    )
                                    stateMutex.withLock {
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
                                }

                                is SyncAction.Download -> {
                                    val saved = downloadSyncFile(app, connection, cat, action.remote, action.replaceExisting)
                                    stateMutex.withLock {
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
                                }

                                is SyncAction.RenameRemote -> {
                                    val renameResp = connection.sync.renameSyncFile(
                                        SyncRenameRequest(
                                            category = cat,
                                            fromFileName = action.fromRemote.fileName,
                                            toFileName = action.toLocal.fileName,
                                            expectedSize = action.fromRemote.size,
                                            expectedLastModifiedMs = action.fromRemote.lastModifiedMs,
                                            expectedFingerprint = action.fingerprint,
                                        ),
                                    )
                                    val body = if (renameResp.isSuccessful) renameResp.body() else null
                                    if (body != null && body.renamed) {
                                        stateMutex.withLock {
                                            if (body.revision > currentRemoteRev) {
                                                currentRemoteRev = body.revision
                                                store.bumpLiveRemoteRevision(cat, body.revision)
                                            }
                                            updatedRemote.remove(syncKeyOf(action.fromRemote.fileName))
                                            updatedRemote[syncKeyOf(body.fileName)] = RemoteSyncItem(body.fileName, body.propertySize, body.lastModifiedMs)
                                            store.removeBaselineEntry(deviceId, cat, action.fromRemote.fileName)
                                            store.putBaselineEntry(
                                                deviceId,
                                                cat,
                                                plan.directoryKey,
                                                SyncBaselineEntry(
                                                    fileName = body.fileName,
                                                    size = body.propertySize,
                                                    localMtimeMs = action.toLocal.lastModifiedMs,
                                                    remoteMtimeMs = body.lastModifiedMs,
                                                    syncedAtMs = System.currentTimeMillis(),
                                                ),
                                            )
                                            uploaded++
                                        }
                                    } else {
                                        // Fallback safely to normal Upload + DeleteRemote if PC file changed in between.
                                        val upResp = uploadSyncFile(app, connection, cat, action.toLocal, overwrite = false, shouldPauseOrCancel = ::shouldPauseOrCancel)
                                        val delResp = connection.sync.deleteSyncFile(
                                            SyncDeleteRequest(cat, action.fromRemote.fileName, action.fromRemote.size, action.fromRemote.lastModifiedMs),
                                        )
                                        stateMutex.withLock {
                                            val maxRev = maxOf(upResp.revision, delResp.body()?.revision ?: 0L)
                                            if (maxRev > currentRemoteRev) {
                                                currentRemoteRev = maxRev
                                                store.bumpLiveRemoteRevision(cat, maxRev)
                                            }
                                            updatedRemote[syncKeyOf(upResp.fileName)] = RemoteSyncItem(upResp.fileName, upResp.propertySize, upResp.lastModifiedMs)
                                            store.putBaselineEntry(
                                                deviceId, cat, plan.directoryKey,
                                                SyncBaselineEntry(upResp.fileName, upResp.propertySize, action.toLocal.lastModifiedMs, upResp.lastModifiedMs, System.currentTimeMillis()),
                                            )
                                            uploaded++
                                            if (delResp.body()?.deleted == true) {
                                                updatedRemote.remove(syncKeyOf(action.fromRemote.fileName))
                                                store.removeBaselineEntry(deviceId, cat, action.fromRemote.fileName)
                                                deletedRemote++
                                            }
                                        }
                                    }
                                }

                                is SyncAction.RenameLocal -> {
                                    val renamed = renameLocalSyncFile(app, action.fromLocal, action.toRemote.fileName, action.toRemote.lastModifiedMs)
                                    if (renamed != null) {
                                        stateMutex.withLock {
                                            localMutated = true
                                            updatedLocal.remove(syncKeyOf(action.fromLocal.fileName))
                                            updatedLocal[syncKeyOf(renamed.fileName)] = renamed
                                            store.removeBaselineEntry(deviceId, cat, action.fromLocal.fileName)
                                            store.putBaselineEntry(
                                                deviceId,
                                                cat,
                                                plan.directoryKey,
                                                SyncBaselineEntry(
                                                    fileName = renamed.fileName,
                                                    size = renamed.size,
                                                    localMtimeMs = renamed.lastModifiedMs,
                                                    remoteMtimeMs = action.toRemote.lastModifiedMs,
                                                    syncedAtMs = System.currentTimeMillis(),
                                                ),
                                            )
                                            downloaded++
                                        }
                                    } else {
                                        // Fallback cleanly to Download + DeleteLocal when OS permissions block in-place rename.
                                        val saved = downloadSyncFile(app, connection, cat, action.toRemote, replaceExisting = null)
                                        stateMutex.withLock {
                                            localMutated = true
                                            updatedLocal[syncKeyOf(action.toRemote.fileName)] = LocalSyncItem(
                                                uri = saved.uri,
                                                fileName = action.toRemote.fileName,
                                                size = saved.size,
                                                lastModifiedMs = saved.actualLocalMtimeMs,
                                                isVideo = isVideoFileName(action.toRemote.fileName),
                                            )
                                            store.putBaselineEntry(
                                                deviceId, cat, plan.directoryKey,
                                                SyncBaselineEntry(action.toRemote.fileName, saved.size, saved.actualLocalMtimeMs, saved.remoteMtimeMs, System.currentTimeMillis()),
                                            )
                                            downloaded++
                                        }
                                        performLocalDelete(app, store, deviceId, cat, action.fromLocal, stateMutex,
                                            onDeleted = {
                                                localMutated = true
                                                updatedLocal.remove(syncKeyOf(action.fromLocal.fileName))
                                                deletedLocal++
                                            },
                                        )
                                    }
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
                                    stateMutex.withLock {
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
                                }

                                is SyncAction.DeleteLocal -> {
                                    performLocalDelete(app, store, deviceId, cat, action.local, stateMutex,
                                        onDeleted = {
                                            localMutated = true
                                            updatedLocal.remove(syncKeyOf(action.local.fileName))
                                            deletedLocal++
                                        },
                                    )
                                }

                                is SyncAction.ResolveConflict -> {
                                    val renamedResp = connection.sync.renameSyncConflict(
                                        SyncConflictRenameRequest(category = cat, fileName = action.remote.fileName),
                                    )
                                    if (!renamedResp.isSuccessful || renamedResp.body() == null) {
                                        throw IOException("保留冲突副本失败：${action.remote.fileName}（HTTP ${renamedResp.code()}）")
                                    }
                                    val renamed = renamedResp.body()!!
                                    val upResp = uploadSyncFile(app, connection, cat, action.local, overwrite = true, shouldPauseOrCancel = ::shouldPauseOrCancel)
                                    val conflictRemote = RemoteSyncItem(renamed.newFileName, renamed.propertySize, renamed.lastModifiedMs)
                                    val downSaved = downloadSyncFile(app, connection, cat, conflictRemote, replaceExisting = null)

                                    stateMutex.withLock {
                                        val maxRev = maxOf(renamed.revision, upResp.revision)
                                        if (maxRev > currentRemoteRev) {
                                            currentRemoteRev = maxRev
                                            store.bumpLiveRemoteRevision(cat, maxRev)
                                        }
                                        updatedRemote[syncKeyOf(upResp.fileName)] = RemoteSyncItem(upResp.fileName, upResp.propertySize, upResp.lastModifiedMs)
                                        store.putBaselineEntry(
                                            deviceId, cat, plan.directoryKey,
                                            SyncBaselineEntry(upResp.fileName, upResp.propertySize, action.local.lastModifiedMs, upResp.lastModifiedMs, System.currentTimeMillis()),
                                        )
                                        uploaded++

                                        updatedRemote[syncKeyOf(renamed.newFileName)] = conflictRemote
                                        localMutated = true
                                        updatedLocal[syncKeyOf(renamed.newFileName)] = LocalSyncItem(
                                            uri = downSaved.uri,
                                            fileName = renamed.newFileName,
                                            size = downSaved.size,
                                            lastModifiedMs = downSaved.actualLocalMtimeMs,
                                            isVideo = isVideoFileName(renamed.newFileName),
                                        )
                                        store.putBaselineEntry(
                                            deviceId, cat, plan.directoryKey,
                                            SyncBaselineEntry(renamed.newFileName, downSaved.size, downSaved.actualLocalMtimeMs, downSaved.remoteMtimeMs, System.currentTimeMillis()),
                                        )
                                        downloaded++
                                    }
                                }

                                is SyncAction.RecordBaselineOnly, is SyncAction.PruneBaseline -> Unit
                            }

                            stateMutex.withLock {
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
                            return true
                        }

                        // Partition actions: small independent uploads/downloads can run with bounded 2x LAN concurrency;
                        // large files (>= 8 MiB), renames, deletes, and conflicts run sequentially for predictability.
                        val parallelSmall = ArrayList<SyncAction>()
                        val sequential = ArrayList<SyncAction>()
                        for (action in plan.actions) {
                            val isSmallTransfer = when (action) {
                                is SyncAction.Upload -> action.local.size < SYNC_RESUMABLE_THRESHOLD_BYTES
                                is SyncAction.Download -> action.remote.size < SYNC_RESUMABLE_THRESHOLD_BYTES
                                else -> false
                            }
                            if (smallFileParallelism > 1 && isSmallTransfer) {
                                parallelSmall += action
                            } else {
                                sequential += action
                            }
                        }

                        if (parallelSmall.isNotEmpty()) {
                            val sem = Semaphore(smallFileParallelism)
                            val okList = coroutineScope {
                                parallelSmall.map { act ->
                                    async {
                                        sem.withPermit { executeSingleAction(act) }
                                    }
                                }.awaitAll()
                            }
                            if (okList.any { !it }) {
                                if (isStopped || store.cancelRequested) {
                                    reportServerProgress(connection, active = false, category = cat, phase = "已取消", done = doneActions, total = totalActions, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                                } else {
                                    when (val block = currentNetworkBlock()) {
                                        SyncNetworkBlock.WaitingWifi -> {
                                            reportServerProgress(connection, active = false, category = cat, phase = "等待 Wi-Fi", done = doneActions, total = totalActions, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                                            store.markWaitingWifi()
                                        }
                                        is SyncNetworkBlock.ExcludedWifi -> {
                                            reportServerProgress(connection, active = false, category = cat, phase = "当前 Wi-Fi 已设为不同步", done = doneActions, total = totalActions, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                                            store.markWaitingWifi(blockedWifiSsid = block.ssid)
                                        }
                                        SyncNetworkBlock.None -> Unit
                                    }
                                }
                                return@withContext Result.success()
                            }
                        }

                        for (action in sequential) {
                            if (!executeSingleAction(action)) {
                                if (isStopped || store.cancelRequested) {
                                    reportServerProgress(connection, active = false, category = cat, phase = "已取消", done = doneActions, total = totalActions, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                                } else {
                                    when (val block = currentNetworkBlock()) {
                                        SyncNetworkBlock.WaitingWifi -> {
                                            reportServerProgress(connection, active = false, category = cat, phase = "等待 Wi-Fi", done = doneActions, total = totalActions, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                                            store.markWaitingWifi()
                                        }
                                        is SyncNetworkBlock.ExcludedWifi -> {
                                            reportServerProgress(connection, active = false, category = cat, phase = "当前 Wi-Fi 已设为不同步", done = doneActions, total = totalActions, currentFile = "", uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal)
                                            store.markWaitingWifi(blockedWifiSsid = block.ssid)
                                        }
                                        SyncNetworkBlock.None -> Unit
                                    }
                                }
                                return@withContext Result.success()
                            }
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
                        errorDetail = missingDirDetail,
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
                    when (val block = currentNetworkBlock()) {
                        SyncNetworkBlock.WaitingWifi -> {
                            store.markWaitingWifi()
                            return@withContext Result.success()
                        }
                        is SyncNetworkBlock.ExcludedWifi -> {
                            store.markWaitingWifi(blockedWifiSsid = block.ssid)
                            return@withContext Result.success()
                        }
                        SyncNetworkBlock.None -> Unit
                    }
                    val stage = currentStage.get()
                    val cat = currentCategory.get()
                    val file = currentFileName.get()
                    val done = trackedDone.get()
                    val total = trackedTotal.get()
                    val diag = ErrorDiagnostics.format(
                        operation = stage,
                        error = e,
                        targetName = connection.config.serverName,
                        host = connection.activeHost,
                        network = connection.currentNetworkDescription(),
                        extra = buildList {
                            add("触发" to if (isManual) "手动同步" else "自动同步 ($trigger)")
                            cat?.let { add("目录" to categoryLabel(it)) }
                            if (file.isNotBlank()) add("文件" to file)
                            if (total > 0) add("进度" to "$done/$total (上传$uploaded 下载$downloaded)")
                        },
                    )
                    reportServerProgress(connection, active = false, category = cat, phase = "出错", done = done, total = total, currentFile = file, uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal, error = diag.toCompactReport())
                    store.finishRun(uploaded, downloaded, deletedRemote, deletedLocal, error = diag.summary, errorDetail = diag.details, showBannerIfIdle = isManual)
                    if (isManual) Result.success() else Result.retry()
                } catch (e: Exception) {
                    val stage = currentStage.get()
                    val cat = currentCategory.get()
                    val file = currentFileName.get()
                    val done = trackedDone.get()
                    val total = trackedTotal.get()
                    val diag = ErrorDiagnostics.format(
                        operation = stage,
                        error = e,
                        targetName = connection.config.serverName,
                        host = connection.activeHost,
                        network = connection.currentNetworkDescription(),
                        extra = buildList {
                            add("触发" to if (isManual) "手动同步" else "自动同步 ($trigger)")
                            cat?.let { add("目录" to categoryLabel(it)) }
                            if (file.isNotBlank()) add("文件" to file)
                            if (total > 0) add("进度" to "$done/$total (上传$uploaded 下载$downloaded)")
                        },
                    )
                    reportServerProgress(connection, active = false, category = cat, phase = "出错", done = done, total = total, currentFile = file, uploaded = uploaded, downloaded = downloaded, deletedRemote = deletedRemote, deletedLocal = deletedLocal, error = diag.toCompactReport())
                    store.finishRun(uploaded, downloaded, deletedRemote, deletedLocal, error = diag.summary, errorDetail = diag.details, showBannerIfIdle = isManual)
                    Result.success()
                }
            } finally {
                withContext(NonCancellable) {
                    val stillEnabled = app.settings.syncPhotosNow() || app.settings.syncScreenshotsNow()
                    if (stillEnabled && app.connection.value != null) {
                        PhotoSyncStore.armMediaWatchWork(app, app.settings.syncWifiOnlyNow())
                    }
                }
            }
        }
    }

    private suspend fun performLocalDelete(
        app: JeekPhotoApp,
        store: PhotoSyncStore,
        deviceId: String,
        cat: SyncCategory,
        local: LocalSyncItem,
        stateMutex: Mutex,
        onDeleted: () -> Unit,
    ) {
        if (canDeleteSilently(app, mediaStore = true, albumId = "")) {
            when (deleteLocalPhotoSilent(app, Uri.parse(local.uri), mediaStore = true)) {
                SilentDeleteOutcome.DELETED -> {
                    stateMutex.withLock {
                        store.removeBaselineEntry(deviceId, cat, local.fileName)
                        onDeleted()
                    }
                }
                SilentDeleteOutcome.NEEDS_CONSENT, SilentDeleteOutcome.FAILED -> {
                    store.addPendingLocalDelete(
                        PendingLocalDelete(cat, local.fileName, local.uri, local.size, local.lastModifiedMs),
                    )
                }
            }
        } else {
            store.addPendingLocalDelete(
                PendingLocalDelete(cat, local.fileName, local.uri, local.size, local.lastModifiedMs),
            )
        }
    }

    /**
     * Battery & thermal-aware transfer concurrency: uses 2 parallel streams for small files when
     * connected over LAN and not in power-save/low-battery mode; drops to 1 over WAN or low battery.
     */
    private fun computeAdaptiveConcurrency(context: Context, connection: ServerConnection): Int {
        val isLan = (connection.state.value as? ConnectionState.Connected)?.isLan == true
        if (!isLan) return 1
        val power = context.getSystemService(Context.POWER_SERVICE) as? PowerManager
        if (power?.isPowerSaveMode == true) return 1
        val battery = context.getSystemService(Context.BATTERY_SERVICE) as? BatteryManager
        val pct = battery?.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY) ?: 100
        val charging = battery?.isCharging == true
        if (!charging && pct in 1..20) return 1
        return 2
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
        direction: SyncProgressReport.Direction = SyncProgressReport.Direction.NONE,
    ) {
        val reportCategory = when (category) {
            SyncCategory.PHOTOS -> SyncProgressReport.Category.PHOTOS
            SyncCategory.SCREENSHOTS -> SyncProgressReport.Category.SCREENSHOTS
            null -> null
        }
        try {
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
                    direction = if (active) direction else SyncProgressReport.Direction.NONE,
                ),
            )
        } catch (_: Throwable) {}
    }

    private fun categoryLabel(category: SyncCategory): String = when (category) {
        SyncCategory.PHOTOS -> "照片"
        SyncCategory.SCREENSHOTS -> "截图"
    }

    private fun actionDirection(action: SyncAction): SyncProgressReport.Direction = when (action) {
        is SyncAction.Upload -> SyncProgressReport.Direction.UPLOAD
        is SyncAction.Download -> SyncProgressReport.Direction.DOWNLOAD
        else -> SyncProgressReport.Direction.NONE
    }

    private fun actionPhase(action: SyncAction): String = when (action) {
        is SyncAction.Upload -> "上传"
        is SyncAction.Download -> "下载"
        is SyncAction.RenameRemote -> "重命名电脑文件"
        is SyncAction.RenameLocal -> "重命名手机文件"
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
