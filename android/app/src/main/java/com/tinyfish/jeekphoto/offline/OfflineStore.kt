package com.tinyfish.jeekphoto.offline

import android.content.Context
import androidx.work.BackoffPolicy
import androidx.work.Constraints
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkManager
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.api.models.MediaKind
import java.io.File
import java.util.UUID
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json

@Serializable
enum class OfflineKind { FOLDER, MONTH, DAY, SELECTION }

@Serializable
data class OfflineEntry(
    val id: Long,
    val version: Long,
    val video: Boolean,
    val width: Int,
    val height: Int,
    val takenAt: String,
    val durationMs: Long,
    val done: Boolean = false,
    val hdr: Boolean = false,
    /** Size of the original file; 0 for entries kept before sizes were known. */
    val size: Long = 0,
) {
    fun toMediaItem() = MediaItem(
        id = id,
        kind = if (video) MediaKind.VIDEO else MediaKind.PHOTO,
        width = width,
        height = height,
        takenAt = takenAt,
        durationMs = durationMs,
        version = version,
        hdr = hdr,
        propertySize = size,
    )
}

/** Something the user chose to keep on the phone: a folder, a month or a selection. */
@Serializable
data class OfflineSet(
    val id: String,
    val kind: OfflineKind,
    val title: String,
    val subtitle: String,
    val createdAt: Long,
    val entries: List<OfflineEntry>,
) {
    val doneCount: Int get() = entries.count { it.done }
    val isComplete: Boolean get() = doneCount == entries.size
    val cover: OfflineEntry? get() = entries.firstOrNull { it.done } ?: entries.firstOrNull()
}

/**
 * Kept-offline (downloaded) items, one JSON file per set, with a complete copy of each item in
 * files/offline/media: thumbnail, preview and, for photos, the original. Unlike the automatic
 * cache these are never evicted; the user deletes them in the offline tab. Downloaded items are
 * never also kept in the automatic cache: the download moves cached copies over, and loads of
 * downloaded items read these files, which Coil does not cache on disk.
 */
class OfflineStore(private val context: Context) {
    private val json = Json { ignoreUnknownKeys = true }
    private val root = File(context.filesDir, "offline")
    private val setsDir = File(root, "sets")
    val mediaDir = File(root, "media")
    private val lock = Any()

    private val _sets = MutableStateFlow(load())
    val sets: StateFlow<List<OfflineSet>> = _sets

    fun thumbFile(id: Long, version: Long) = File(mediaDir, "${id}_$version.t.webp")

    /** HDR photos also keep their Ultra HDR thumbnail, for the "缩略图显示 HDR" setting. */
    fun hdrThumbFile(id: Long, version: Long) = File(mediaDir, "${id}_$version.hdr.t.jpg")

    /** The original as the server sends it (RAW files as their full-size JPEG); not for videos. */
    fun originalFile(id: Long, version: Long) = File(mediaDir, "${id}_$version.o")

    /** Whether everything an entry needs is on the phone. */
    private fun isComplete(entry: OfflineEntry) =
        thumbFile(entry.id, entry.version).exists() && previewFile(entry.id, entry.version, entry.hdr).exists() &&
            (!entry.hdr || hdrThumbFile(entry.id, entry.version).exists()) &&
            (entry.video || originalFile(entry.id, entry.version).exists())

    /** HDR previews (Ultra HDR JPEGs) have their own file, like their own URL. */
    fun previewFile(id: Long, version: Long, hdr: Boolean) =
        File(mediaDir, if (hdr) "${id}_$version.hdr.p.jpg" else "${id}_$version.p.webp")

    fun add(kind: OfflineKind, title: String, subtitle: String, items: List<MediaItem>): OfflineSet {
        val set = OfflineSet(
            id = UUID.randomUUID().toString(),
            kind = kind,
            title = title,
            subtitle = subtitle,
            createdAt = System.currentTimeMillis(),
            entries = items.map {
                val entry = OfflineEntry(it.id, it.version, it.kind == MediaKind.VIDEO, it.width, it.height, it.takenAt, it.durationMs, false, it.hdr, it.propertySize)
                entry.copy(done = isComplete(entry))
            },
        )
        synchronized(lock) {
            save(set)
            _sets.value = _sets.value + set
        }
        scheduleDownload(context)
        return set
    }

    /** Removes a set and the files no other set still needs. */
    fun delete(setId: String) {
        synchronized(lock) {
            val removed = _sets.value.firstOrNull { it.id == setId } ?: return
            val remaining = _sets.value.filter { it.id != setId }
            File(setsDir, "$setId.json").delete()
            _sets.value = remaining
            val stillUsed = remaining.flatMap { set -> set.entries.map { it.id to it.version } }.toSet()
            removed.entries.filter { (it.id to it.version) !in stillUsed }.forEach {
                thumbFile(it.id, it.version).delete()
                hdrThumbFile(it.id, it.version).delete()
                previewFile(it.id, it.version, hdr = false).delete()
                previewFile(it.id, it.version, hdr = true).delete()
                originalFile(it.id, it.version).delete()
            }
        }
    }

    fun markDone(setId: String, mediaIds: Set<Long>) {
        synchronized(lock) {
            val set = _sets.value.firstOrNull { it.id == setId } ?: return
            val updated = set.copy(entries = set.entries.map { if (it.id in mediaIds) it.copy(done = true) else it })
            save(updated)
            _sets.value = _sets.value.map { if (it.id == setId) updated else it }
        }
    }

    fun sizeBytes(): Long = mediaDir.listFiles()?.sumOf { it.length() } ?: 0

    private fun save(set: OfflineSet) {
        setsDir.mkdirs()
        val temp = File(setsDir, "${set.id}.json.tmp")
        temp.writeText(json.encodeToString(OfflineSet.serializer(), set))
        temp.renameTo(File(setsDir, "${set.id}.json"))
    }

    /**
     * Items kept by older versions lack what was added since (originals, HDR previews and
     * thumbnails); marking them not done makes the download worker fetch what is missing.
     */
    private fun load(): List<OfflineSet> =
        setsDir.listFiles { file -> file.extension == "json" }
            ?.mapNotNull { runCatching { json.decodeFromString(OfflineSet.serializer(), it.readText()) }.getOrNull() }
            ?.map { set ->
                if (set.entries.none { it.done && !isComplete(it) }) set
                else set.copy(entries = set.entries.map { if (it.done && !isComplete(it)) it.copy(done = false) else it }).also(::save)
            }
            ?.sortedByDescending { it.createdAt }
            ?: emptyList()

    companion object {
        const val WORK_NAME = "offline-download"

        /** Starts (or continues) downloading whatever is not on the phone yet. */
        fun scheduleDownload(context: Context) {
            val request = OneTimeWorkRequestBuilder<OfflineDownloadWorker>()
                .setConstraints(Constraints.Builder().setRequiredNetworkType(NetworkType.CONNECTED).build())
                .setBackoffCriteria(BackoffPolicy.EXPONENTIAL, 30, TimeUnit.SECONDS)
                .build()
            WorkManager.getInstance(context).enqueueUniqueWork(WORK_NAME, ExistingWorkPolicy.KEEP, request)
        }
    }
}
