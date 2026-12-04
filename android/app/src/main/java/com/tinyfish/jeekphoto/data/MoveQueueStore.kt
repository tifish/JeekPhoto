package com.tinyfish.jeekphoto.data

import android.content.Context
import android.net.Uri
import androidx.work.BackoffPolicy
import androidx.work.Constraints
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkManager
import java.io.File
import java.util.UUID
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json

@Serializable
enum class MovePhotoState {
    PENDING,
    UPLOADED,
    DELETED,
}

@Serializable
data class MovePhotoEntry(
    val uri: String,
    val name: String,
    val takenAt: Long,
    val state: MovePhotoState = MovePhotoState.PENDING,
    val serverStatus: String? = null,
    val fromSync: Boolean = false,
    val isVideo: Boolean = false,
    val durationMs: Long = 0L,
) {
    fun toLocalPhoto(): LocalPhoto = LocalPhoto(Uri.parse(uri), name, takenAt, isVideo, durationMs)
}

@Serializable
enum class MoveJobStatus {
    WAITING_WIFI,
    QUEUED,
    RUNNING,
    AWAITING_DELETE,
    FAILED,
    COMPLETED,
}

@Serializable
data class MoveJob(
    val id: String,
    val year: String,
    val folderName: String,
    val albumId: String,
    val mediaStore: Boolean,
    val wifiOnly: Boolean,
    val createdAt: Long,
    val status: MoveJobStatus,
    val entries: List<MovePhotoEntry>,
    val currentFile: String = "",
    val error: String? = null,
    val completedAt: Long? = null,
) {
    val targetPath: String get() = "$year/$folderName"
    val totalCount: Int get() = entries.size
    val uploadedCount: Int get() = entries.count { it.state != MovePhotoState.PENDING }
    val deletedCount: Int get() = entries.count { it.state == MovePhotoState.DELETED }
    val duplicateCount: Int get() = entries.count { it.serverStatus == "DUPLICATE" }
    val renamedCount: Int get() = entries.count { it.serverStatus == "RENAMED" }
    val fromSyncCount: Int get() = entries.count { it.fromSync }

    val isActive: Boolean
        get() = status == MoveJobStatus.WAITING_WIFI ||
            status == MoveJobStatus.QUEUED ||
            status == MoveJobStatus.RUNNING ||
            status == MoveJobStatus.AWAITING_DELETE

    val isInBackground: Boolean
        get() = status == MoveJobStatus.WAITING_WIFI ||
            status == MoveJobStatus.QUEUED ||
            status == MoveJobStatus.RUNNING
}

@Serializable
internal data class MoveQueueSnapshot(
    val jobs: List<MoveJob> = emptyList(),
    val paused: Boolean = false,
)

/** Computes the set of local photo URIs currently hidden from the gallery because they are being moved. */
internal fun hiddenUrisOf(jobs: List<MoveJob>): Set<String> {
    val result = HashSet<String>()
    for (job in jobs) {
        if (!job.isActive) continue
        for (entry in job.entries) {
            if (entry.state != MovePhotoState.DELETED) result.add(entry.uri)
        }
    }
    return result
}

/**
 * Durable FIFO queue of background local-photo-to-PC move jobs, persisted atomically under
 * files/move-queue/jobs.json so interrupted or killed runs resume automatically on restart.
 */
class MoveQueueStore(
    private val storageFile: File,
    private val scheduler: (immediate: Boolean, waitWifi: Boolean) -> Unit,
    private val canceller: () -> Unit = {},
) {
    constructor(context: Context) : this(
        storageFile = File(File(context.applicationContext.filesDir, "move-queue"), "jobs.json"),
        scheduler = { immediate, waitWifi -> scheduleWork(context.applicationContext, immediate, waitWifi) },
        canceller = { cancelWork(context.applicationContext) },
    )

    private val json = Json { ignoreUnknownKeys = true }
    private val lock = Any()

    private val initialSnapshot = loadNormalized()
    private val _jobs = MutableStateFlow(initialSnapshot.jobs)
    val jobs: StateFlow<List<MoveJob>> = _jobs

    private val _paused = MutableStateFlow(initialSnapshot.paused)
    val paused: StateFlow<Boolean> = _paused

    /** Increments whenever a background move finishes uploading so remote gallery views revalidate. */
    private val _remoteUpdates = MutableStateFlow(0L)
    val remoteUpdates: StateFlow<Long> = _remoteUpdates

    /** Increments whenever a background move deletes local photos so the local grid refreshes. */
    private val _localUpdates = MutableStateFlow(0L)
    val localUpdates: StateFlow<Long> = _localUpdates

    fun enqueue(
        photos: List<LocalPhoto>,
        year: String,
        folderName: String,
        albumId: String,
        mediaStore: Boolean,
        wifiOnly: Boolean,
    ): MoveJob {
        require(photos.isNotEmpty())
        val job = MoveJob(
            id = UUID.randomUUID().toString(),
            year = year.trim(),
            folderName = folderName.trim(),
            albumId = albumId,
            mediaStore = mediaStore,
            wifiOnly = wifiOnly,
            createdAt = System.currentTimeMillis(),
            status = if (wifiOnly) MoveJobStatus.WAITING_WIFI else MoveJobStatus.QUEUED,
            entries = photos.map { MovePhotoEntry(it.uri.toString(), it.name, it.takenAt, isVideo = it.isVideo, durationMs = it.durationMs) },
        )
        synchronized(lock) {
            // Keep at most a few recent completed records while adding new active jobs.
            val next = trimCompleted(_jobs.value) + job
            persist(next, _paused.value)
            _jobs.value = next
        }
        schedulePendingWork()
        return job
    }

    fun pause() {
        synchronized(lock) {
            val next = _jobs.value.map { job ->
                if (job.status == MoveJobStatus.RUNNING) {
                    job.copy(
                        status = if (job.wifiOnly) MoveJobStatus.WAITING_WIFI else MoveJobStatus.QUEUED,
                        currentFile = "",
                    )
                } else job
            }
            _paused.value = true
            _jobs.value = next
            persist(next, paused = true)
        }
        canceller()
    }

    fun resume(canSilentDeleteAwaiting: Boolean = false) {
        synchronized(lock) {
            if (!_paused.value) return
            _paused.value = false
            persist(_jobs.value, paused = false)
        }
        schedulePendingWork(canSilentDeleteAwaiting)
    }

    fun findJob(jobId: String): MoveJob? = _jobs.value.firstOrNull { it.id == jobId }

    fun isJobPresent(jobId: String): Boolean = _jobs.value.any { it.id == jobId }

    /** Next job ready to execute given current Wi-Fi / unmetered status and silent-delete capability. */
    fun nextRunnableJob(
        isUnmetered: Boolean,
        excludeIds: Set<String> = emptySet(),
        canFinishAwaitingDelete: (MoveJob) -> Boolean,
    ): MoveJob? {
        if (_paused.value) return null
        return _jobs.value.firstOrNull { job ->
            if (job.id in excludeIds) return@firstOrNull false
            when (job.status) {
                MoveJobStatus.QUEUED, MoveJobStatus.RUNNING -> !job.wifiOnly || isUnmetered
                MoveJobStatus.WAITING_WIFI -> isUnmetered
                MoveJobStatus.AWAITING_DELETE -> canFinishAwaitingDelete(job)
                MoveJobStatus.FAILED, MoveJobStatus.COMPLETED -> false
            }
        }
    }

    fun markRunning(jobId: String, currentFile: String = "") = updateJob(jobId) { job ->
        job.copy(status = MoveJobStatus.RUNNING, currentFile = currentFile, error = null)
    }

    fun markWaitingWifi(jobId: String) = updateJob(jobId) { job ->
        job.copy(status = MoveJobStatus.WAITING_WIFI, currentFile = "", error = null)
    }

    fun markPhotoUploaded(jobId: String, uri: String, serverStatus: String, fromSync: Boolean = false) = updateJob(jobId) { job ->
        job.copy(
            entries = job.entries.map { entry ->
                if (entry.uri == uri && entry.state == MovePhotoState.PENDING) {
                    entry.copy(state = MovePhotoState.UPLOADED, serverStatus = serverStatus, fromSync = fromSync)
                } else entry
            },
        )
    }

    fun markPhotosDeleted(jobId: String, uris: Set<String>) {
        if (uris.isEmpty()) return
        updateJob(jobId) { job ->
            val entries = job.entries.map { entry ->
                if (entry.uri in uris) entry.copy(state = MovePhotoState.DELETED) else entry
            }
            val allDeleted = entries.all { it.state == MovePhotoState.DELETED }
            if (allDeleted) {
                job.copy(
                    entries = entries,
                    status = MoveJobStatus.COMPLETED,
                    currentFile = "",
                    error = null,
                    completedAt = System.currentTimeMillis(),
                )
            } else {
                job.copy(entries = entries)
            }
        }
        _localUpdates.value++
    }

    fun markAwaitingDelete(jobId: String, message: String? = null) = updateJob(jobId) { job ->
        job.copy(
            status = MoveJobStatus.AWAITING_DELETE,
            currentFile = "",
            error = message,
        )
    }

    fun markCompletedKeepingOriginals(jobId: String) = updateJob(jobId) { job ->
        job.copy(
            status = MoveJobStatus.COMPLETED,
            currentFile = "",
            error = "已保留手机原图",
            completedAt = System.currentTimeMillis(),
        )
    }

    fun markFailed(jobId: String, reason: String) = updateJob(jobId) { job ->
        job.copy(
            status = MoveJobStatus.FAILED,
            currentFile = "",
            error = reason,
        )
    }

    fun markQueuedForRetry(jobId: String, reason: String? = null) = updateJob(jobId) { job ->
        job.copy(
            status = if (job.wifiOnly) MoveJobStatus.WAITING_WIFI else MoveJobStatus.QUEUED,
            currentFile = "",
            error = reason,
        )
    }

    /** Lets the user promote a Wi-Fi-waiting job to start immediately over mobile data. */
    fun startNow(jobId: String) {
        synchronized(lock) {
            val next = _jobs.value.map { job ->
                if (job.id == jobId && (job.status == MoveJobStatus.WAITING_WIFI || job.status == MoveJobStatus.FAILED)) {
                    job.copy(wifiOnly = false, status = MoveJobStatus.QUEUED, error = null)
                } else job
            }
            _paused.value = false
            _jobs.value = next
            persist(next, paused = false)
        }
        schedulePendingWork()
    }

    /** Starts all Wi-Fi-waiting jobs immediately. */
    fun startAllWaitingNow() {
        var changed = false
        synchronized(lock) {
            val next = _jobs.value.map { job ->
                if (job.status == MoveJobStatus.WAITING_WIFI) {
                    changed = true
                    job.copy(wifiOnly = false, status = MoveJobStatus.QUEUED, error = null)
                } else job
            }
            if (changed || _paused.value) {
                _paused.value = false
                persist(next, paused = false)
                _jobs.value = next
                changed = true
            }
        }
        if (changed) schedulePendingWork()
    }

    fun retryJob(jobId: String, wifiOnly: Boolean? = null) {
        synchronized(lock) {
            val next = _jobs.value.map { job ->
                if (job.id == jobId) {
                    val requireWifi = wifiOnly ?: job.wifiOnly
                    job.copy(
                        wifiOnly = requireWifi,
                        status = if (requireWifi) MoveJobStatus.WAITING_WIFI else MoveJobStatus.QUEUED,
                        error = null,
                    )
                } else job
            }
            _paused.value = false
            _jobs.value = next
            persist(next, paused = false)
        }
        schedulePendingWork()
    }

    fun cancelJob(jobId: String) {
        synchronized(lock) {
            val next = _jobs.value.filterNot { it.id == jobId }
            if (next.size == _jobs.value.size) return
            val nextPaused = _paused.value && next.any { it.isInBackground }
            _paused.value = nextPaused
            persist(next, nextPaused)
            _jobs.value = next
        }
        _localUpdates.value++
    }

    fun dismissCompleted() {
        synchronized(lock) {
            val next = _jobs.value.filterNot { it.status == MoveJobStatus.COMPLETED }
            if (next.size == _jobs.value.size) return
            persist(next, _paused.value)
            _jobs.value = next
        }
    }

    fun clearAll() {
        synchronized(lock) {
            _paused.value = false
            persist(emptyList(), paused = false)
            _jobs.value = emptyList()
        }
        canceller()
        _localUpdates.value++
    }

    fun notifyRemoteLibraryChanged() {
        _remoteUpdates.value++
    }

    /** Schedules WorkManager for any incomplete jobs (called on enqueue, app startup, and Wi-Fi connect). */
    fun schedulePendingWork(canSilentDeleteAwaiting: Boolean = false) {
        if (_paused.value) return
        val current = _jobs.value
        val needsImmediate = current.any { job ->
            ((job.status == MoveJobStatus.QUEUED || job.status == MoveJobStatus.RUNNING) && !job.wifiOnly) ||
                (canSilentDeleteAwaiting && job.status == MoveJobStatus.AWAITING_DELETE)
        }
        val needsWifi = current.any { job ->
            job.status == MoveJobStatus.WAITING_WIFI ||
                ((job.status == MoveJobStatus.QUEUED || job.status == MoveJobStatus.RUNNING) && job.wifiOnly)
        }
        if (needsImmediate || needsWifi) {
            scheduler(needsImmediate, needsWifi)
        }
    }

    private fun updateJob(jobId: String, transform: (MoveJob) -> MoveJob) {
        synchronized(lock) {
            var changed = false
            val next = _jobs.value.map { job ->
                if (job.id == jobId) {
                    val updated = transform(job)
                    if (updated != job) changed = true
                    updated
                } else job
            }
            if (changed) {
                val nextPaused = _paused.value && next.any { it.isInBackground }
                _paused.value = nextPaused
                persist(next, nextPaused)
                _jobs.value = next
            }
        }
    }

    private fun trimCompleted(jobs: List<MoveJob>): List<MoveJob> {
        val completed = jobs.filter { it.status == MoveJobStatus.COMPLETED }.takeLast(4)
        val completedIds = completed.mapTo(HashSet()) { it.id }
        return jobs.filter { it.status != MoveJobStatus.COMPLETED || it.id in completedIds }
    }

    private fun persist(jobs: List<MoveJob>, paused: Boolean) {
        storageFile.parentFile?.mkdirs()
        val temp = File(storageFile.parentFile, "${storageFile.name}.tmp")
        temp.writeText(json.encodeToString(MoveQueueSnapshot.serializer(), MoveQueueSnapshot(jobs, paused)))
        if (!temp.renameTo(storageFile)) {
            storageFile.writeText(temp.readText())
            temp.delete()
        }
    }

    /** Normalizes any RUNNING job left behind by a sudden process kill back to QUEUED / WAITING_WIFI. */
    private fun loadNormalized(): MoveQueueSnapshot {
        if (!storageFile.exists()) return MoveQueueSnapshot()
        val loaded = runCatching {
            json.decodeFromString(MoveQueueSnapshot.serializer(), storageFile.readText())
        }.getOrDefault(MoveQueueSnapshot())
        var changed = false
        val normalized = loaded.jobs.map { job ->
            if (job.status == MoveJobStatus.RUNNING) {
                changed = true
                job.copy(
                    status = if (job.wifiOnly) MoveJobStatus.WAITING_WIFI else MoveJobStatus.QUEUED,
                    currentFile = "",
                )
            } else job
        }
        val effectivePaused = loaded.paused && normalized.any { it.isInBackground }
        if (effectivePaused != loaded.paused) changed = true
        if (changed) persist(normalized, effectivePaused)
        return MoveQueueSnapshot(normalized, effectivePaused)
    }

    companion object {
        const val WORK_IMMEDIATE = "photo-move-immediate"
        const val WORK_WIFI = "photo-move-wifi"

        fun scheduleWork(context: Context, immediate: Boolean, waitWifi: Boolean) {
            val manager = WorkManager.getInstance(context)
            if (immediate) {
                val request = OneTimeWorkRequestBuilder<PhotoMoveWorker>()
                    .setConstraints(Constraints.Builder().setRequiredNetworkType(NetworkType.CONNECTED).build())
                    .setBackoffCriteria(BackoffPolicy.EXPONENTIAL, 15, TimeUnit.SECONDS)
                    .build()
                manager.enqueueUniqueWork(WORK_IMMEDIATE, ExistingWorkPolicy.KEEP, request)
            }
            if (waitWifi) {
                val request = OneTimeWorkRequestBuilder<PhotoMoveWorker>()
                    .setConstraints(Constraints.Builder().setRequiredNetworkType(NetworkType.UNMETERED).build())
                    .setBackoffCriteria(BackoffPolicy.EXPONENTIAL, 15, TimeUnit.SECONDS)
                    .build()
                manager.enqueueUniqueWork(WORK_WIFI, ExistingWorkPolicy.KEEP, request)
            }
        }

        fun cancelWork(context: Context) {
            val manager = WorkManager.getInstance(context)
            manager.cancelUniqueWork(WORK_IMMEDIATE)
            manager.cancelUniqueWork(WORK_WIFI)
        }
    }
}
