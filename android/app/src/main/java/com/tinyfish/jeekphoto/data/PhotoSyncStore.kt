package com.tinyfish.jeekphoto.data

import android.content.Context
import android.provider.MediaStore
import androidx.work.BackoffPolicy
import androidx.work.Constraints
import androidx.work.Data
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkManager
import com.tinyfish.jeekphoto.api.models.SyncCategory
import java.io.File
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json

@Serializable
data class CategorySyncBaseline(
    val directoryKey: String = "",
    val entries: Map<String, SyncBaselineEntry> = emptyMap(),
    val lastRemoteRevision: Long = 0L,
    val lastLocalMediaToken: String = "",
    val cachedLocalFiles: List<LocalSyncItem>? = null,
    val cachedRemoteFiles: List<RemoteSyncItem>? = null,
)

@Serializable
data class SyncBaselineSnapshot(
    val categories: Map<String, CategorySyncBaseline> = emptyMap(),
    val pendingLocalDeletes: List<PendingLocalDelete> = emptyList(),
    val lastSyncAt: Long? = null,
    val lastSummary: String? = null,
    val lastError: String? = null,
    val lastErrorDetail: String? = null,
    val lastErrorAt: Long? = null,
)

enum class SyncRunState {
    IDLE,
    SCANNING,
    SYNCING,
    WAITING_WIFI,
    AWAITING_DELETE,
    ERROR,
}

data class SyncUiStatus(
    val state: SyncRunState = SyncRunState.IDLE,
    val activeCategory: SyncCategory? = null,
    val phase: String = "",
    val done: Int = 0,
    val total: Int = 0,
    val currentFile: String = "",
    val uploaded: Int = 0,
    val downloaded: Int = 0,
    val deletedRemote: Int = 0,
    val deletedLocal: Int = 0,
    val pendingLocalDeletes: List<PendingLocalDelete> = emptyList(),
    val lastSyncAt: Long? = null,
    val lastSummary: String? = null,
    val error: String? = null,
    val errorDetail: String? = null,
    val errorAt: Long? = null,
    val showCompletionBanner: Boolean = false,
    val blockedWifiSsid: String? = null,
) {
    val isRunning: Boolean get() = state == SyncRunState.SCANNING || state == SyncRunState.SYNCING
    val hasBanner: Boolean
        get() = isRunning ||
            state == SyncRunState.WAITING_WIFI ||
            state == SyncRunState.AWAITING_DELETE ||
            state == SyncRunState.ERROR ||
            pendingLocalDeletes.isNotEmpty() ||
            showCompletionBanner
}

data class LiveRemoteCategory(
    val category: SyncCategory,
    val configured: Boolean,
    val directoryExists: Boolean,
    val directoryKey: String,
    val revision: Long,
    val markerValid: Boolean = true,
)

/**
 * Durable store for the bidirectional sync baseline (used to distinguish deletions from new files),
 * pending user-confirmed local deletes, live UI progress and WorkManager scheduling.
 */
class PhotoSyncStore(
    private val storageFile: File,
    private val scheduleOneTime: (wifiOnly: Boolean, allowMeteredOnce: Boolean, replace: Boolean, trigger: String) -> Unit,
    private val scheduleWatch: (enabled: Boolean, wifiOnly: Boolean) -> Unit,
    private val cancelWork: () -> Unit,
    private val completionBannerTimeoutMs: Long = DEFAULT_COMPLETION_BANNER_TIMEOUT_MS,
    private val scheduleAutoDismiss: (delayMs: Long, action: () -> Unit) -> (() -> Unit) = ::defaultAutoDismissScheduler,
) {
    constructor(context: Context) : this(
        storageFile = File(File(context.applicationContext.filesDir, "photo-sync"), "state.json"),
        scheduleOneTime = { wifiOnly, allowMeteredOnce, replace, trigger ->
            scheduleImmediateWork(context.applicationContext, wifiOnly, allowMeteredOnce, replace, trigger)
        },
        scheduleWatch = { enabled, wifiOnly ->
            configureMediaWatch(context.applicationContext, enabled, wifiOnly)
        },
        cancelWork = { cancelAllWork(context.applicationContext) },
    )

    private val json = Json { ignoreUnknownKeys = true }
    private val lock = Any()
    private val liveRemote = LinkedHashMap<SyncCategory, LiveRemoteCategory>()
    private val stagedRemote = LinkedHashMap<SyncCategory, StagedRemoteSnapshot>()
    private var liveRemotePhoneSyncEnabled: Boolean? = null
    private var completionBannerToken = 0L
    private var cancelCompletionBannerTimer: (() -> Unit)? = null

    private data class StagedRemoteSnapshot(
        val directoryKey: String,
        val revision: Long,
        val files: List<RemoteSyncItem>,
    )

    @Volatile
    var cancelRequested: Boolean = false
        private set

    private var snapshot: SyncBaselineSnapshot = load()

    private val _status = MutableStateFlow(
        SyncUiStatus(
            state = when {
                snapshot.pendingLocalDeletes.isNotEmpty() -> SyncRunState.AWAITING_DELETE
                !snapshot.lastError.isNullOrBlank() -> SyncRunState.ERROR
                else -> SyncRunState.IDLE
            },
            pendingLocalDeletes = snapshot.pendingLocalDeletes,
            lastSyncAt = snapshot.lastSyncAt,
            lastSummary = snapshot.lastSummary,
            error = snapshot.lastError,
            errorDetail = snapshot.lastErrorDetail,
            errorAt = snapshot.lastErrorAt,
        ),
    )
    val status: StateFlow<SyncUiStatus> = _status

    private val _localUpdates = MutableStateFlow(0L)
    val localUpdates: StateFlow<Long> = _localUpdates

    private val _remoteUpdates = MutableStateFlow(0L)
    val remoteUpdates: StateFlow<Long> = _remoteUpdates

    private val _liveConfigVersion = MutableStateFlow(0L)
    val liveConfigVersion: StateFlow<Long> = _liveConfigVersion

    fun baselineKey(deviceId: String, category: SyncCategory): String = "$deviceId:${category.name}"

    fun getBaseline(deviceId: String, category: SyncCategory): CategorySyncBaseline = synchronized(lock) {
        snapshot.categories[baselineKey(deviceId, category)] ?: CategorySyncBaseline()
    }

    fun baselineCount(deviceId: String, category: SyncCategory): Int = synchronized(lock) {
        snapshot.categories[baselineKey(deviceId, category)]?.entries?.size ?: 0
    }

    /**
     * Ensures the baseline matches the current PC [directoryKey]. If the user pointed PC to a
     * different directory, resets the baseline for this category so no spurious deletions happen.
     */
    fun ensureDirectoryKey(deviceId: String, category: SyncCategory, directoryKey: String): Boolean = synchronized(lock) {
        val key = baselineKey(deviceId, category)
        var current = snapshot.categories[key]
        // Seamless one-time migration from legacy unscoped "$phoneDeviceId:CATEGORY" key when the
        // server directoryKey matches, so switching servers never resets either server's baseline.
        if (current == null && '|' in deviceId) {
            val legacyDeviceId = deviceId.substringAfterLast('|')
            val legacyKey = baselineKey(legacyDeviceId, category)
            val legacy = snapshot.categories[legacyKey]
            if (legacy != null && (legacy.directoryKey.isEmpty() || legacy.directoryKey == directoryKey)) {
                val migrated = legacy.copy(directoryKey = directoryKey)
                val nextCategories = snapshot.categories.toMutableMap()
                nextCategories.remove(legacyKey)
                nextCategories[key] = migrated
                snapshot = snapshot.copy(categories = nextCategories)
                persist(snapshot)
                return@synchronized false
            }
        }
        if (current != null && current.directoryKey.isNotEmpty() && current.directoryKey != directoryKey) {
            val nextCategories = snapshot.categories.toMutableMap()
            nextCategories[key] = CategorySyncBaseline(directoryKey = directoryKey, entries = emptyMap())
            val nextPending = snapshot.pendingLocalDeletes.filterNot { it.category == category }
            snapshot = snapshot.copy(categories = nextCategories, pendingLocalDeletes = nextPending)
            persist(snapshot)
            updatePendingDeletesInStatus()
            true
        } else if (current == null || current.directoryKey.isEmpty()) {
            val nextCategories = snapshot.categories.toMutableMap()
            nextCategories[key] = CategorySyncBaseline(directoryKey = directoryKey, entries = current?.entries ?: emptyMap())
            snapshot = snapshot.copy(categories = nextCategories)
            persist(snapshot)
            false
        } else {
            false
        }
    }

    fun lastRemoteRevision(deviceId: String, category: SyncCategory): Long = synchronized(lock) {
        snapshot.categories[baselineKey(deviceId, category)]?.lastRemoteRevision ?: 0L
    }

    fun setLiveRemoteCategories(categories: List<LiveRemoteCategory>, phoneSyncEnabled: Boolean = true) {
        synchronized(lock) {
            liveRemotePhoneSyncEnabled = phoneSyncEnabled
            liveRemote.clear()
            for (cat in categories) liveRemote[cat.category] = cat
        }
        _liveConfigVersion.value++
    }

    fun isLiveRemotePhoneSyncEnabled(): Boolean? = synchronized(lock) { liveRemotePhoneSyncEnabled }

    fun bumpLiveRemoteRevision(category: SyncCategory, revision: Long) = synchronized(lock) {
        val current = liveRemote[category] ?: return@synchronized
        if (revision > current.revision) {
            liveRemote[category] = current.copy(revision = revision)
        }
    }

    /**
     * Stages an inline SSE delta in memory without advancing persisted `lastRemoteRevision` until
     * `PhotoSyncWorker` finishes applying the resulting actions (crash-safe, saves a manifest RTT).
     */
    fun stageInlineRemoteDelta(deviceId: String, event: RemoteSyncChangeEvent): Boolean {
        if (!event.hasInlineDelta || event.baseRevision <= 0L) return false
        return synchronized(lock) {
            val key = baselineKey(deviceId, event.category)
            val current = snapshot.categories[key] ?: return@synchronized false
            val existingStaged = stagedRemote[event.category]
            val (baseFiles, baseRev) = when {
                existingStaged != null && existingStaged.directoryKey == current.directoryKey && existingStaged.revision == event.baseRevision ->
                    existingStaged.files to existingStaged.revision
                current.cachedRemoteFiles != null && current.lastRemoteRevision == event.baseRevision ->
                    current.cachedRemoteFiles to current.lastRemoteRevision
                else -> return@synchronized false
            }
            if (baseRev != event.baseRevision) return@synchronized false
            val merged = applyRemoteManifestDelta(baseFiles, event.upserted, event.deleted)
            stagedRemote[event.category] = StagedRemoteSnapshot(current.directoryKey, event.revision, merged)
            bumpLiveRemoteRevision(event.category, event.revision)
            true
        }
    }

    /** Returns a staged SSE inline remote snapshot if it matches [directoryKey] and [expectedRevision]. */
    fun consumeStagedRemoteSnapshot(
        category: SyncCategory,
        directoryKey: String,
        expectedRevision: Long,
    ): List<RemoteSyncItem>? = synchronized(lock) {
        val staged = stagedRemote[category] ?: return@synchronized null
        if (staged.directoryKey == directoryKey && staged.revision == expectedRevision) {
            stagedRemote.remove(category)
            staged.files
        } else {
            null
        }
    }

    fun clearLiveRemoteCategories() = synchronized(lock) {
        liveRemotePhoneSyncEnabled = null
        liveRemote.clear()
        stagedRemote.clear()
    }

    fun liveRemoteSnapshot(): Map<SyncCategory, LiveRemoteCategory> = synchronized(lock) {
        LinkedHashMap(liveRemote)
    }

    fun updateLocalMediaTokenOnly(deviceId: String, category: SyncCategory, localMediaToken: String) {
        if (localMediaToken.isEmpty()) return
        synchronized(lock) {
            val key = baselineKey(deviceId, category)
            val current = snapshot.categories[key] ?: return
            if (current.lastLocalMediaToken == localMediaToken) return
            val nextCategories = snapshot.categories.toMutableMap()
            nextCategories[key] = current.copy(lastLocalMediaToken = localMediaToken)
            snapshot = snapshot.copy(categories = nextCategories)
            persist(snapshot)
        }
    }

    fun updateCategoryCheckpoints(
        deviceId: String,
        category: SyncCategory,
        directoryKey: String,
        remoteRevision: Long,
        localMediaToken: String,
        localFiles: List<LocalSyncItem>,
        remoteFiles: List<RemoteSyncItem>,
    ) {
        synchronized(lock) {
            val key = baselineKey(deviceId, category)
            val current = snapshot.categories[key] ?: CategorySyncBaseline(directoryKey = directoryKey)
            val nextCategories = snapshot.categories.toMutableMap()
            nextCategories[key] = current.copy(
                directoryKey = directoryKey,
                lastRemoteRevision = remoteRevision,
                lastLocalMediaToken = localMediaToken,
                cachedLocalFiles = localFiles,
                cachedRemoteFiles = remoteFiles,
            )
            snapshot = snapshot.copy(categories = nextCategories)
            persist(snapshot)
        }
    }

    fun updateBaselineBatch(
        deviceId: String,
        category: SyncCategory,
        directoryKey: String,
        toPut: List<SyncBaselineEntry>,
        toRemove: List<String>,
    ) {
        if (toPut.isEmpty() && toRemove.isEmpty()) return
        synchronized(lock) {
            val key = baselineKey(deviceId, category)
            val current = snapshot.categories[key] ?: CategorySyncBaseline(directoryKey = directoryKey)
            val nextEntries = current.entries.toMutableMap()
            var changed = false
            for (name in toRemove) {
                if (nextEntries.remove(syncKeyOf(name)) != null) changed = true
            }
            for (entry in toPut) {
                nextEntries[syncKeyOf(entry.fileName)] = entry
                changed = true
            }
            if (!changed && current.directoryKey == directoryKey) return
            val nextCategories = snapshot.categories.toMutableMap()
            nextCategories[key] = current.copy(directoryKey = directoryKey, entries = nextEntries)
            snapshot = snapshot.copy(categories = nextCategories)
            persist(snapshot)
        }
    }

    fun putBaselineEntry(deviceId: String, category: SyncCategory, directoryKey: String, entry: SyncBaselineEntry) {
        synchronized(lock) {
            val key = baselineKey(deviceId, category)
            val current = snapshot.categories[key] ?: CategorySyncBaseline(directoryKey = directoryKey)
            val nextEntries = current.entries.toMutableMap()
            nextEntries[syncKeyOf(entry.fileName)] = entry
            val nextCategories = snapshot.categories.toMutableMap()
            nextCategories[key] = current.copy(directoryKey = directoryKey, entries = nextEntries)
            snapshot = snapshot.copy(categories = nextCategories)
            persist(snapshot)
        }
    }

    fun removeBaselineEntry(deviceId: String, category: SyncCategory, fileName: String) {
        synchronized(lock) {
            val key = baselineKey(deviceId, category)
            val current = snapshot.categories[key] ?: return
            val entryKey = syncKeyOf(fileName)
            if (entryKey !in current.entries) return
            val nextEntries = current.entries.toMutableMap()
            nextEntries.remove(entryKey)
            val nextCategories = snapshot.categories.toMutableMap()
            nextCategories[key] = current.copy(entries = nextEntries)
            snapshot = snapshot.copy(categories = nextCategories)
            persist(snapshot)
        }
    }

    fun pendingDeletesFor(category: SyncCategory): List<PendingLocalDelete> = synchronized(lock) {
        snapshot.pendingLocalDeletes.filter { it.category == category }
    }

    fun addPendingLocalDelete(item: PendingLocalDelete) {
        synchronized(lock) {
            val existing = snapshot.pendingLocalDeletes
            if (existing.any { it.category == item.category && syncKeyOf(it.fileName) == syncKeyOf(item.fileName) }) {
                return
            }
            snapshot = snapshot.copy(pendingLocalDeletes = existing + item)
            persist(snapshot)
            updatePendingDeletesInStatus()
        }
    }

    fun markPendingLocalDeletesRemoved(deviceId: String, deletedUris: Set<String>) {
        if (deletedUris.isEmpty()) return
        synchronized(lock) {
            val removed = snapshot.pendingLocalDeletes.filter { it.uri in deletedUris }
            val remaining = snapshot.pendingLocalDeletes.filterNot { it.uri in deletedUris }
            val nextCategories = snapshot.categories.toMutableMap()
            for (item in removed) {
                val key = baselineKey(deviceId, item.category)
                val cat = nextCategories[key] ?: continue
                val nextEntries = cat.entries.toMutableMap()
                nextEntries.remove(syncKeyOf(item.fileName))
                nextCategories[key] = cat.copy(entries = nextEntries)
            }
            snapshot = snapshot.copy(categories = nextCategories, pendingLocalDeletes = remaining)
            persist(snapshot)
            updatePendingDeletesInStatus()
        }
        _localUpdates.value++
    }

    fun beginRun(category: SyncCategory?, phase: String) {
        cancelRequested = false
        synchronized(lock) { cancelCompletionBannerTimerLocked() }
        _status.value = _status.value.copy(
            state = SyncRunState.SCANNING,
            activeCategory = category,
            phase = phase,
            done = 0,
            total = 0,
            currentFile = "",
            uploaded = 0,
            downloaded = 0,
            deletedRemote = 0,
            deletedLocal = 0,
            error = null,
            errorDetail = null,
            errorAt = null,
            showCompletionBanner = false,
            blockedWifiSsid = null,
            pendingLocalDeletes = currentPendingDeletes(),
        )
    }

    fun updateProgress(
        state: SyncRunState,
        category: SyncCategory?,
        phase: String,
        done: Int,
        total: Int,
        currentFile: String,
        uploaded: Int,
        downloaded: Int,
        deletedRemote: Int,
        deletedLocal: Int,
    ) {
        _status.value = _status.value.copy(
            state = state,
            activeCategory = category,
            phase = phase,
            done = done,
            total = total,
            currentFile = currentFile,
            uploaded = uploaded,
            downloaded = downloaded,
            deletedRemote = deletedRemote,
            deletedLocal = deletedLocal,
            error = null,
            errorDetail = null,
            errorAt = null,
            pendingLocalDeletes = currentPendingDeletes(),
        )
    }

    fun markWaitingWifi(blockedWifiSsid: String? = null) {
        synchronized(lock) { cancelCompletionBannerTimerLocked() }
        val normalized = normalizeWifiSsid(blockedWifiSsid)
        _status.value = _status.value.copy(
            state = SyncRunState.WAITING_WIFI,
            phase = if (normalized != null) "当前 Wi-Fi 已设为不同步" else "等待 Wi-Fi",
            currentFile = "",
            error = null,
            errorDetail = null,
            errorAt = null,
            showCompletionBanner = false,
            blockedWifiSsid = normalized,
            pendingLocalDeletes = currentPendingDeletes(),
        )
    }

    fun finishRun(
        uploaded: Int,
        downloaded: Int,
        deletedRemote: Int,
        deletedLocal: Int,
        error: String?,
        showBannerIfIdle: Boolean,
        errorDetail: String? = null,
    ) {
        val now = System.currentTimeMillis()
        val summary = formatSummary(uploaded, downloaded, deletedRemote, deletedLocal, error)
        synchronized(lock) {
            if (error == null) {
                snapshot = snapshot.copy(
                    lastSyncAt = now,
                    lastSummary = summary,
                    lastError = null,
                    lastErrorDetail = null,
                    lastErrorAt = null,
                )
                persist(snapshot)
            } else {
                snapshot = snapshot.copy(
                    lastError = error,
                    lastErrorDetail = errorDetail,
                    lastErrorAt = now,
                )
                persist(snapshot)
            }
        }
        val pending = currentPendingDeletes()
        val hadChanges = uploaded > 0 || downloaded > 0 || deletedRemote > 0 || deletedLocal > 0
        val shouldShowCompletionBanner = error == null && pending.isEmpty() && (hadChanges || showBannerIfIdle)
        val nextState = when {
            error != null -> SyncRunState.ERROR
            pending.isNotEmpty() -> SyncRunState.AWAITING_DELETE
            else -> SyncRunState.IDLE
        }
        val bannerToken = synchronized(lock) {
            cancelCompletionBannerTimerLocked()
            completionBannerToken
        }
        _status.value = _status.value.copy(
            state = nextState,
            activeCategory = null,
            phase = if (error != null) "同步出错" else "同步完成",
            currentFile = "",
            uploaded = uploaded,
            downloaded = downloaded,
            deletedRemote = deletedRemote,
            deletedLocal = deletedLocal,
            pendingLocalDeletes = pending,
            lastSyncAt = snapshot.lastSyncAt,
            lastSummary = snapshot.lastSummary ?: summary,
            error = error,
            errorDetail = if (error != null) errorDetail else null,
            errorAt = if (error != null) now else null,
            showCompletionBanner = shouldShowCompletionBanner,
            blockedWifiSsid = null,
        )
        if (shouldShowCompletionBanner && completionBannerTimeoutMs > 0L) {
            synchronized(lock) {
                if (completionBannerToken == bannerToken) {
                    cancelCompletionBannerTimer = scheduleAutoDismiss(completionBannerTimeoutMs) {
                        dismissCompletionBannerIfCurrent(bannerToken)
                    }
                }
            }
        }
        if (downloaded > 0 || deletedLocal > 0) _localUpdates.value++
        if (uploaded > 0 || deletedRemote > 0) _remoteUpdates.value++
    }

    fun dismissBanner() {
        val current = _status.value
        if (current.isRunning) return
        synchronized(lock) {
            cancelCompletionBannerTimerLocked()
            if (snapshot.lastError != null) {
                snapshot = snapshot.copy(lastError = null, lastErrorDetail = null, lastErrorAt = null)
                persist(snapshot)
            }
        }
        _status.value = current.copy(
            state = if (current.pendingLocalDeletes.isNotEmpty()) SyncRunState.AWAITING_DELETE else SyncRunState.IDLE,
            error = null,
            errorDetail = null,
            errorAt = null,
            showCompletionBanner = false,
            blockedWifiSsid = null,
        )
    }

    fun requestCancel() {
        cancelRequested = true
        cancelWork()
        synchronized(lock) { cancelCompletionBannerTimerLocked() }
        val current = _status.value
        _status.value = current.copy(
            state = if (current.pendingLocalDeletes.isNotEmpty()) SyncRunState.AWAITING_DELETE else SyncRunState.IDLE,
            phase = "",
            currentFile = "",
            error = null,
            errorDetail = null,
            errorAt = null,
            showCompletionBanner = false,
            blockedWifiSsid = null,
        )
    }

    fun triggerSync(
        wifiOnly: Boolean,
        allowMeteredOnce: Boolean = false,
        replace: Boolean = false,
        trigger: String = TRIGGER_MANUAL,
    ) {
        cancelRequested = false
        scheduleOneTime(wifiOnly, allowMeteredOnce, replace, trigger)
    }

    fun configurePeriodic(enabled: Boolean, wifiOnly: Boolean) {
        scheduleWatch(enabled, wifiOnly)
    }

    fun clearAll() {
        cancelRequested = true
        cancelWork()
        synchronized(lock) {
            cancelCompletionBannerTimerLocked()
            liveRemotePhoneSyncEnabled = null
            liveRemote.clear()
            stagedRemote.clear()
            snapshot = SyncBaselineSnapshot()
            persist(snapshot)
        }
        _status.value = SyncUiStatus()
    }

    private fun cancelCompletionBannerTimerLocked() {
        completionBannerToken++
        val cancel = cancelCompletionBannerTimer
        cancelCompletionBannerTimer = null
        cancel?.invoke()
    }

    private fun dismissCompletionBannerIfCurrent(token: Long) {
        synchronized(lock) {
            if (token != completionBannerToken) return
            cancelCompletionBannerTimer = null
        }
        val current = _status.value
        if (current.isRunning ||
            !current.showCompletionBanner ||
            current.state != SyncRunState.IDLE ||
            current.error != null ||
            current.pendingLocalDeletes.isNotEmpty()
        ) {
            return
        }
        _status.value = current.copy(showCompletionBanner = false)
    }

    private fun currentPendingDeletes(): List<PendingLocalDelete> = synchronized(lock) { snapshot.pendingLocalDeletes }

    private fun updatePendingDeletesInStatus() {
        val pending = snapshot.pendingLocalDeletes
        val current = _status.value
        val nextState = when {
            current.isRunning -> current.state
            pending.isNotEmpty() -> SyncRunState.AWAITING_DELETE
            current.state == SyncRunState.AWAITING_DELETE -> SyncRunState.IDLE
            else -> current.state
        }
        _status.value = current.copy(state = nextState, pendingLocalDeletes = pending)
    }

    private fun load(): SyncBaselineSnapshot {
        if (!storageFile.exists()) return SyncBaselineSnapshot()
        return runCatching {
            json.decodeFromString(SyncBaselineSnapshot.serializer(), storageFile.readText())
        }.getOrDefault(SyncBaselineSnapshot())
    }

    private fun persist(value: SyncBaselineSnapshot) {
        storageFile.parentFile?.mkdirs()
        val temp = File(storageFile.parentFile, "${storageFile.name}.tmp")
        temp.writeText(json.encodeToString(SyncBaselineSnapshot.serializer(), value))
        if (!temp.renameTo(storageFile)) {
            storageFile.writeText(temp.readText())
            temp.delete()
        }
    }

    companion object {
        const val DEFAULT_COMPLETION_BANNER_TIMEOUT_MS = 4_000L
        const val WORK_IMMEDIATE = "photo-sync-immediate"

        /**
         * Stable baseline scope key per (server, phoneDeviceId) so auto-switching between home and
         * office PCs in the same Mesh keeps independent baselines instead of resetting on each switch.
         */
        fun scopeKey(config: PairingConfig): String {
            val dev = config.deviceId.ifBlank { "default" }
            val srv = config.serverDeviceId.trim().ifEmpty { config.fingerprint.trim().lowercase().take(16) }
            return if (srv.isEmpty()) dev else "$srv|$dev"
        }

        private val autoDismissExecutor by lazy {
            Executors.newSingleThreadScheduledExecutor { runnable ->
                Thread(runnable, "photo-sync-banner-timer").apply { isDaemon = true }
            }
        }

        private fun defaultAutoDismissScheduler(delayMs: Long, action: () -> Unit): () -> Unit {
            val future = autoDismissExecutor.schedule({ try { action() } catch (_: Throwable) {} }, delayMs, TimeUnit.MILLISECONDS)
            return { future.cancel(false) }
        }
        const val WORK_MEDIA_WATCH = "photo-sync-media-watch"
        private const val LEGACY_WORK_FALLBACK = "photo-sync-fallback"
        private const val LEGACY_WORK_PERIODIC = "photo-sync-periodic"
        const val KEY_ALLOW_METERED_ONCE = "allow_metered_once"
        const val KEY_MANUAL = "manual"
        const val KEY_TRIGGER = "trigger"
        const val TRIGGER_LOCAL = "local"
        const val TRIGGER_REMOTE = "remote"
        const val TRIGGER_CONNECT = "connect"
        const val TRIGGER_MANUAL = "manual"

        fun formatSummary(
            uploaded: Int,
            downloaded: Int,
            deletedRemote: Int,
            deletedLocal: Int,
            error: String?,
        ): String {
            if (!error.isNullOrBlank()) return "同步出错：$error"
            val parts = buildList {
                if (uploaded > 0) add("上传 $uploaded")
                if (downloaded > 0) add("下载 $downloaded")
                if (deletedRemote > 0) add("电脑删除 $deletedRemote")
                if (deletedLocal > 0) add("手机删除 $deletedLocal")
            }
            return if (parts.isEmpty()) "已是最新" else parts.joinToString("，")
        }

        fun scheduleImmediateWork(
            context: Context,
            wifiOnly: Boolean,
            allowMeteredOnce: Boolean,
            replace: Boolean,
            trigger: String = TRIGGER_MANUAL,
        ) {
            val manager = WorkManager.getInstance(context)
            val networkType = if (wifiOnly && !allowMeteredOnce) NetworkType.UNMETERED else NetworkType.CONNECTED
            val isManual = trigger == TRIGGER_MANUAL || allowMeteredOnce
            val input = Data.Builder()
                .putBoolean(KEY_ALLOW_METERED_ONCE, allowMeteredOnce)
                .putBoolean(KEY_MANUAL, isManual)
                .putString(KEY_TRIGGER, trigger)
                .build()
            val request = OneTimeWorkRequestBuilder<PhotoSyncWorker>()
                .setConstraints(Constraints.Builder().setRequiredNetworkType(networkType).build())
                .setInputData(input)
                .setBackoffCriteria(BackoffPolicy.EXPONENTIAL, 30, TimeUnit.SECONDS)
                .build()
            manager.enqueueUniqueWork(
                WORK_IMMEDIATE,
                if (replace) ExistingWorkPolicy.REPLACE else ExistingWorkPolicy.KEEP,
                request,
            )
        }

        /**
         * Pure event-driven monitoring: uses Android's OS-level MediaStore ContentUriTrigger
         * (JobScheduler) for local changes and SSE for PC changes, with zero periodic polling.
         */
        fun configureMediaWatch(context: Context, enabled: Boolean, wifiOnly: Boolean) {
            val manager = WorkManager.getInstance(context)
            manager.cancelUniqueWork(LEGACY_WORK_PERIODIC)
            manager.cancelUniqueWork(LEGACY_WORK_FALLBACK)
            if (!enabled) {
                manager.cancelUniqueWork(WORK_MEDIA_WATCH)
                return
            }
            armMediaWatchWork(context, wifiOnly)
        }

        fun armMediaWatchWork(context: Context, wifiOnly: Boolean) {
            val manager = WorkManager.getInstance(context)
            val networkType = if (wifiOnly) NetworkType.UNMETERED else NetworkType.CONNECTED
            val constraints = Constraints.Builder()
                .setRequiredNetworkType(networkType)
                .addContentUriTrigger(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true)
                .addContentUriTrigger(MediaStore.Video.Media.EXTERNAL_CONTENT_URI, true)
                .setTriggerContentUpdateDelay(3, TimeUnit.SECONDS)
                .setTriggerContentMaxDelay(15, TimeUnit.SECONDS)
                .build()
            val input = Data.Builder()
                .putString(KEY_TRIGGER, TRIGGER_LOCAL)
                .build()
            val request = OneTimeWorkRequestBuilder<PhotoSyncWorker>()
                .setConstraints(constraints)
                .setInputData(input)
                .setBackoffCriteria(BackoffPolicy.EXPONENTIAL, 30, TimeUnit.SECONDS)
                .build()
            manager.enqueueUniqueWork(WORK_MEDIA_WATCH, ExistingWorkPolicy.REPLACE, request)
        }

        fun cancelAllWork(context: Context) {
            val manager = WorkManager.getInstance(context)
            manager.cancelUniqueWork(WORK_IMMEDIATE)
            manager.cancelUniqueWork(WORK_MEDIA_WATCH)
            manager.cancelUniqueWork(LEGACY_WORK_FALLBACK)
            manager.cancelUniqueWork(LEGACY_WORK_PERIODIC)
        }
    }
}
