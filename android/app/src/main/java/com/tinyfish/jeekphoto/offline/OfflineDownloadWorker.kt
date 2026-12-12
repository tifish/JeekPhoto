package com.tinyfish.jeekphoto.offline

import android.content.Context
import androidx.work.CoroutineWorker
import androidx.work.WorkerParameters
import androidx.work.workDataOf
import coil3.disk.DiskCache
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.infrastructure.Serializer
import com.tinyfish.jeekphoto.api.models.VideoState
import java.io.File
import java.io.IOException
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request

/**
 * Downloads kept-offline items: thumbnail, preview and, for photos, the original. A file the
 * automatic cache already holds (same URL, so the same version) is moved over instead of
 * downloaded again, and once an item is complete the cache keeps nothing of it, so no item is
 * stored twice. Every finished item is recorded, so an interrupted run (network lost, phone
 * restarted) resumes where it stopped.
 */
class OfflineDownloadWorker(context: Context, params: WorkerParameters) : CoroutineWorker(context, params) {
    override suspend fun doWork(): Result = withContext(Dispatchers.IO) {
        val app = applicationContext as JeekPhotoApp
        val connection = app.connection.value ?: return@withContext Result.failure()
        val store = app.offline
        val thumbCache = app.imageLoader.value?.thumbs?.diskCache
        val fullCache = app.imageLoader.value?.full?.diskCache
        store.mediaDir.mkdirs()

        fun fetch(url: String, target: File, cache: DiskCache?) {
            if (target.exists()) return
            if (cache != null && moveFromCache(cache, url, target)) return
            download(connection.client, url, target)
        }
        val gate = Semaphore(4)
        val failures = AtomicInteger(0)
        val failedKeys = ConcurrentHashMap.newKeySet<String>()

        while (!isStopped) {
            var didWork = false
            for (set in store.sets.value) {
                val pending = set.entries.filter { !it.done && "${set.id}:${it.id}" !in failedKeys }
                if (pending.isEmpty()) continue
                didWork = true
                for (chunk in pending.chunked(24)) {
                    if (isStopped) return@withContext Result.retry()
                    val finished = coroutineScope {
                        chunk.map { entry ->
                            async {
                                gate.withPermit {
                                    try {
                                        val (id, version, rev) = Triple(entry.id, entry.version, entry.imageRev)
                                        fetch(connection.thumbUrl(id, version, rev = rev), store.thumbFile(id, version, rev), thumbCache)
                                        if (entry.hdr) fetch(connection.thumbUrl(id, version, hdr = true, rev = rev), store.hdrThumbFile(id, version, rev), thumbCache)
                                        fetch(connection.previewUrl(id, version, entry.hdr, rev), store.previewFile(id, version, entry.hdr, rev), fullCache)
                                        if (entry.video) downloadVideo(connection.client, connection.videoUrl(id, version), store.videoFile(id, version))
                                        else fetch(connection.originalUrl(id, version), store.originalFile(id, version), fullCache)
                                        // Files of an older version or render (and SDR previews from before HDR ones) are no longer used.
                                        store.deleteObsoleteFiles(entry)
                                        // Whatever else the automatic cache has of this item (other variants) is now redundant.
                                        listOf(connection.thumbUrl(id, version, rev = rev), connection.thumbUrl(id, version, hdr = true, rev = rev)).forEach { thumbCache?.remove(it) }
                                        listOf(connection.previewUrl(id, version, false, rev), connection.previewUrl(id, version, true, rev), connection.originalUrl(id, version))
                                            .forEach { fullCache?.remove(it) }
                                        entry.id
                                    } catch (_: IOException) {
                                        failures.incrementAndGet()
                                        failedKeys.add("${set.id}:${entry.id}")
                                        null
                                    }
                                }
                            }
                        }.awaitAll().filterNotNull().toSet()
                    }
                    store.markDone(set.id, finished)
                    val total = store.sets.value.sumOf { it.entries.size }
                    val done = store.sets.value.sumOf { it.doneCount }
                    setProgress(workDataOf("done" to done, "total" to total))
                }
            }
            if (!didWork) break
        }

        if (failures.get() > 0) Result.retry() else Result.success()
    }

    /** Takes the cached copy of [url] (Coil stores the response body as is) and drops it from the cache. */
    private fun moveFromCache(cache: DiskCache, url: String, target: File): Boolean {
        val snapshot = cache.openSnapshot(url) ?: return false
        val copied = snapshot.use {
            val temp = File(target.path + ".tmp")
            try {
                it.data.toFile().copyTo(temp, overwrite = true)
                temp.renameTo(target)
            } catch (_: Exception) {
                false
            } finally {
                if (temp.exists()) temp.delete()
            }
        }
        if (copied) cache.remove(url)
        return copied
    }

    private fun download(client: OkHttpClient, url: String, target: File) {
        if (target.exists()) return
        client.newCall(Request.Builder().url(url).build()).execute().use { response ->
            if (!response.isSuccessful) throw IOException("HTTP ${response.code} for $url")
            val temp = File(target.path + ".tmp")
            try {
                temp.outputStream().use { response.body.byteStream().copyTo(it) }
                if (!temp.renameTo(target)) throw IOException("Cannot store $target")
            } finally {
                if (temp.exists()) temp.delete()
            }
        }
    }

    private suspend fun downloadVideo(client: OkHttpClient, url: String, target: File) {
        if (target.exists()) return
        while (!isStopped) {
            var retryLater = false
            client.newCall(Request.Builder().url(url).build()).execute().use { response ->
                when (response.code) {
                    200, 206 -> {
                        val temp = File(target.path + ".tmp")
                        try {
                            temp.outputStream().use { response.body.byteStream().copyTo(it) }
                            if (!temp.renameTo(target)) throw IOException("Cannot store $target")
                        } finally {
                            if (temp.exists()) temp.delete()
                        }
                        return
                    }
                    202 -> {
                        val state = runCatching {
                            Serializer.kotlinxSerializationJson.decodeFromString(VideoState.serializer(), response.body.string())
                        }.getOrNull()
                        if (state?.status?.startsWith("failed") == true) {
                            throw IOException("Video transcode failed: ${state.status}")
                        }
                        retryLater = true
                    }
                    else -> throw IOException("HTTP ${response.code} for $url")
                }
            }
            if (retryLater) delay(2000)
        }
        throw IOException("Worker stopped while downloading video")
    }
}
