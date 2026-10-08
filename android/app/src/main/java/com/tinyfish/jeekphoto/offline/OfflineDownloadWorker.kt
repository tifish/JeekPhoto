package com.tinyfish.jeekphoto.offline

import android.content.Context
import androidx.work.CoroutineWorker
import androidx.work.WorkerParameters
import androidx.work.workDataOf
import com.tinyfish.jeekphoto.JeekPhotoApp
import java.io.File
import java.io.IOException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request

/**
 * Downloads the thumbnails and previews of kept-offline items. Every finished item is recorded,
 * so an interrupted run (network lost, phone restarted) resumes where it stopped.
 */
class OfflineDownloadWorker(context: Context, params: WorkerParameters) : CoroutineWorker(context, params) {
    override suspend fun doWork(): Result = withContext(Dispatchers.IO) {
        val app = applicationContext as JeekPhotoApp
        val connection = app.connection.value ?: return@withContext Result.failure()
        val store = app.offline
        store.mediaDir.mkdirs()
        val gate = Semaphore(4)
        var failures = 0

        for (set in store.sets.value) {
            val pending = set.entries.filter { !it.done }
            for (chunk in pending.chunked(24)) {
                if (isStopped) return@withContext Result.retry()
                val finished = coroutineScope {
                    chunk.map { entry ->
                        async {
                            gate.withPermit {
                                try {
                                    download(connection.client, connection.thumbUrl(entry.id, entry.version), store.thumbFile(entry.id, entry.version))
                                    if (entry.hdr) download(connection.client, connection.thumbUrl(entry.id, entry.version, hdr = true), store.hdrThumbFile(entry.id, entry.version))
                                    download(connection.client, connection.previewUrl(entry.id, entry.version, entry.hdr), store.previewFile(entry.id, entry.version, entry.hdr))
                                    // An SDR preview kept before HDR previews existed is no longer used.
                                    if (entry.hdr) store.previewFile(entry.id, entry.version, hdr = false).delete()
                                    entry.id
                                } catch (_: IOException) {
                                    failures++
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

        if (failures > 0) Result.retry() else Result.success()
    }

    private fun download(client: OkHttpClient, url: String, target: File) {
        if (target.exists()) return
        client.newCall(Request.Builder().url(url).build()).execute().use { response ->
            if (!response.isSuccessful) throw IOException("HTTP ${response.code} for $url")
            val temp = File(target.path + ".tmp")
            temp.outputStream().use { response.body.byteStream().copyTo(it) }
            if (!temp.renameTo(target)) throw IOException("Cannot store $target")
        }
    }
}
