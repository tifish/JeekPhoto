package com.tinyfish.jeekphoto.data

import android.content.Context
import android.net.Uri
import androidx.work.CoroutineWorker
import androidx.work.WorkerParameters
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.ImportFinishRequest
import java.io.IOException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

/**
 * Executes queued local-photo-to-PC move jobs sequentially in the background.
 * Each photo's upload and deletion state is persisted immediately, so process death, pause,
 * or network switch resumes seamlessly from the next unfinished photo.
 */
class PhotoMoveWorker(context: Context, params: WorkerParameters) : CoroutineWorker(context, params) {
    override suspend fun doWork(): Result = runMutex.withLock {
        withContext(Dispatchers.IO) {
            val app = applicationContext as JeekPhotoApp
            val store = app.moveQueue
            val connection = app.connection.value ?: return@withContext Result.retry()
            var needsRetry = false
            val attempted = HashSet<String>()

            while (!isStopped && !store.paused.value) {
                val isUnmetered = app.isUnmetered()
                val job = store.nextRunnableJob(
                    isUnmetered = isUnmetered,
                    canFinishAwaitingDelete = { it.id !in attempted && canDeleteSilently(app, it.mediaStore, it.albumId) },
                    excludeIds = attempted,
                ) ?: break
                attempted += job.id

                when (processJob(app, store, connection, job.id)) {
                    JobOutcome.DONE -> Unit
                    JobOutcome.PAUSED -> break
                    JobOutcome.WAIT_WIFI -> {
                        store.schedulePendingWork()
                        break
                    }
                    JobOutcome.RETRY -> {
                        needsRetry = true
                        break
                    }
                }
            }

            if (store.paused.value) {
                Result.success()
            } else if (isStopped) {
                store.schedulePendingWork()
                Result.retry()
            } else if (needsRetry) {
                Result.retry()
            } else {
                // Make sure any remaining Wi-Fi-only jobs stay scheduled.
                store.schedulePendingWork()
                Result.success()
            }
        }
    }

    private enum class JobOutcome { DONE, PAUSED, WAIT_WIFI, RETRY }

    private suspend fun processJob(
        app: JeekPhotoApp,
        store: MoveQueueStore,
        connection: com.tinyfish.jeekphoto.net.ServerConnection,
        jobId: String,
    ): JobOutcome {
        val resolver = app.contentResolver
        var uploadedAny = false

        while (!isStopped && !store.paused.value) {
            val job = store.findJob(jobId) ?: return JobOutcome.DONE
            if (job.wifiOnly && !app.isUnmetered()) {
                store.markWaitingWifi(jobId)
                return JobOutcome.WAIT_WIFI
            }

            val nextPending = job.entries.firstOrNull { it.state == MovePhotoState.PENDING } ?: break
            store.markRunning(jobId, nextPending.name)
            val photo = nextPending.toLocalPhoto()
            val useOriginal = !needsMediaLocationPermission(app, listOf(photo))

            try {
                val response = uploadSinglePhoto(
                    resolver = resolver,
                    connection = connection,
                    photo = photo,
                    year = job.year,
                    folderName = job.folderName,
                    useOriginal = useOriginal,
                )
                if (!store.isJobPresent(jobId)) return JobOutcome.DONE
                store.markPhotoUploaded(jobId, nextPending.uri, response.status.name)
                uploadedAny = true
            } catch (e: CancellationException) {
                store.markQueuedForRetry(jobId)
                throw e
            } catch (e: IOException) {
                if (store.paused.value) {
                    store.markQueuedForRetry(jobId)
                    return JobOutcome.PAUSED
                }
                val message = e.message.orEmpty()
                if (isPermanentError(message)) {
                    store.markFailed(jobId, message.ifBlank { "上传失败" })
                    return JobOutcome.DONE
                }
                if (job.wifiOnly && !app.isUnmetered()) {
                    store.markWaitingWifi(jobId)
                    return JobOutcome.WAIT_WIFI
                }
                store.markQueuedForRetry(jobId, "网络中断，等待自动重试")
                return JobOutcome.RETRY
            } catch (e: Exception) {
                store.markFailed(jobId, e.message?.takeIf { it.isNotBlank() } ?: "上传失败")
                return JobOutcome.DONE
            }
        }

        if (store.paused.value) {
            store.markQueuedForRetry(jobId)
            return JobOutcome.PAUSED
        }
        if (isStopped) {
            store.markQueuedForRetry(jobId)
            return JobOutcome.RETRY
        }

        val current = store.findJob(jobId) ?: return JobOutcome.DONE
        if (current.entries.any { it.state == MovePhotoState.PENDING }) {
            store.markQueuedForRetry(jobId)
            return JobOutcome.RETRY
        }

        if (uploadedAny) {
            runCatching {
                connection.imports.finishImport(ImportFinishRequest(year = current.year, folderName = current.folderName))
            }
            store.notifyRemoteLibraryChanged()
        }

        // All photos in this job are uploaded and SHA-256 verified on PC. Delete local originals now.
        val toDelete = current.entries.filter { it.state == MovePhotoState.UPLOADED }
        if (toDelete.isEmpty()) {
            store.markPhotosDeleted(jobId, emptySet())
            return JobOutcome.DONE
        }

        if (!canDeleteSilently(app, current.mediaStore, current.albumId)) {
            store.markAwaitingDelete(jobId)
            return JobOutcome.DONE
        }

        store.markRunning(jobId, "正在清理手机原图…")
        val deletedUris = mutableSetOf<String>()
        var needsConsent = false
        var failedCount = 0
        for (entry in toDelete) {
            if (isStopped || !store.isJobPresent(jobId)) break
            when (deleteLocalPhotoSilent(app, Uri.parse(entry.uri), current.mediaStore)) {
                SilentDeleteOutcome.DELETED -> deletedUris += entry.uri
                SilentDeleteOutcome.NEEDS_CONSENT -> needsConsent = true
                SilentDeleteOutcome.FAILED -> failedCount++
            }
        }
        if (deletedUris.isNotEmpty()) {
            store.markPhotosDeleted(jobId, deletedUris)
        }
        val after = store.findJob(jobId) ?: return JobOutcome.DONE
        if (after.status != MoveJobStatus.COMPLETED) {
            when {
                needsConsent -> store.markAwaitingDelete(jobId)
                failedCount > 0 -> store.markAwaitingDelete(jobId, "部分手机原图未能自动删除，请确认删除")
                else -> store.markQueuedForRetry(jobId)
            }
        }
        return JobOutcome.DONE
    }

    private fun isPermanentError(message: String): Boolean =
        message.startsWith("服务器返回 HTTP 400") ||
            message.startsWith("服务器返回 HTTP 422") ||
            message.startsWith("服务器返回 HTTP 413") ||
            message.contains("无法读取本地文件") ||
            message.contains("本地文件为空") ||
            message.contains("不支持的文件格式") ||
            message.contains("目录名") ||
            message.contains("年份必须")

    companion object {
        private val runMutex = Mutex()
    }
}
