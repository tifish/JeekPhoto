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
import com.tinyfish.jeekphoto.api.models.MediaLookupRequest
import com.tinyfish.jeekphoto.net.ServerConnection
import java.io.File
import java.util.UUID
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json

@Serializable
enum class OfflineKind { FOLDER, DAY, SELECTION }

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
    /** Render count of the thumbnail and preview, part of their URLs and file names. */
    val imageRev: Int = 0,
    /** Marked as a favorite when last seen from the server. */
    val favorite: Boolean = false,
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
        imageRev = imageRev,
        favorite = favorite,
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
 * cache these are never evicted; the user deletes them in the offline manager. Downloaded items are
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

    /*
     * File names follow the URLs: id and file version, plus the render count ("r2") for the
     * thumbnails and previews when it is not 0. The original only depends on the file version.
     */
    private fun base(id: Long, version: Long, rev: Int) = "${id}_$version" + if (rev > 0) "r$rev" else ""

    fun thumbFile(id: Long, version: Long, rev: Int = 0) = File(mediaDir, "${base(id, version, rev)}.t.webp")

    /** HDR photos also keep their Ultra HDR thumbnail, for the "缩略图显示 HDR" setting. */
    fun hdrThumbFile(id: Long, version: Long, rev: Int = 0) = File(mediaDir, "${base(id, version, rev)}.hdr.t.jpg")

    /** HDR previews (Ultra HDR JPEGs) have their own file, like their own URL. */
    fun previewFile(id: Long, version: Long, hdr: Boolean, rev: Int = 0) =
        File(mediaDir, base(id, version, rev) + if (hdr) ".hdr.p.jpg" else ".p.webp")

    /** The original as the server sends it (RAW files as their full-size JPEG); for photos. */
    fun originalFile(id: Long, version: Long) = File(mediaDir, "${id}_$version.o")

    /** Playable MP4 copy of a video (direct or transcoded by the server). */
    fun videoFile(id: Long, version: Long) = File(mediaDir, "${id}_$version.v.mp4")

    /** Every file a complete entry has. */
    private fun filesOf(entry: OfflineEntry): List<File> = with(entry) {
        listOfNotNull(
            thumbFile(id, version, imageRev),
            if (hdr) hdrThumbFile(id, version, imageRev) else null,
            previewFile(id, version, hdr, imageRev),
            if (video) videoFile(id, version) else originalFile(id, version),
        )
    }

    /** Whether everything an entry needs is on the phone. */
    private fun isComplete(entry: OfflineEntry) = filesOf(entry).all { it.exists() }

    /** Deletes an entry's files from older versions or renders, once the current ones are there. */
    fun deleteObsoleteFiles(entry: OfflineEntry) {
        val keep = filesOf(entry).map { it.name }.toSet()
        mediaDir.listFiles { f -> f.name.startsWith("${entry.id}_") && f.name !in keep && !f.name.endsWith(".tmp") }?.forEach { it.delete() }
    }

    /**
     * Compares the downloaded items with the server: an item whose file changed or whose images
     * were rendered again is downloaded anew (the worker then deletes the old files). Items the
     * server no longer has are kept as they are.
     */
    suspend fun refresh(connection: ServerConnection) {
        val ids = _sets.value.flatMap { set -> set.entries.map { it.id } }.distinct()
        if (ids.isEmpty()) return
        val current = HashMap<Long, MediaItem>()
        for (chunk in ids.chunked(500)) {
            val response = runCatching { connection.media.lookupMedia(MediaLookupRequest(chunk)) }.getOrNull() ?: return
            if (!response.isSuccessful) return
            response.body()?.items?.forEach { current[it.id] = it }
        }
        update(current.values)
    }

    /** Brings downloaded copies of these items up to their current state (e.g. after rotating one). */
    fun update(items: Collection<MediaItem>) {
        val current = items.associateBy { it.id }
        var changed = false
        synchronized(lock) {
            _sets.value = _sets.value.map { set ->
                var setChanged = false
                val entries = set.entries.map { entry ->
                    val now = current[entry.id]
                    if (now == null || (now.version == entry.version && now.imageRev == entry.imageRev && now.hdr == entry.hdr)) {
                        // A changed favorite needs nothing downloaded.
                        if (now == null || now.favorite == entry.favorite) entry
                        else entry.copy(favorite = now.favorite).also { setChanged = true }
                    } else {
                        setChanged = true
                        entry.copy(version = now.version, imageRev = now.imageRev, hdr = now.hdr, size = now.propertySize,
                            width = now.width, height = now.height, takenAt = now.takenAt, favorite = now.favorite, done = false)
                    }
                }
                if (setChanged) set.copy(entries = entries).also { save(it); changed = true } else set
            }
        }
        if (changed && _sets.value.any { set -> set.entries.any { !it.done } }) scheduleDownload(context)
    }

    fun add(kind: OfflineKind, title: String, subtitle: String, items: List<MediaItem>): OfflineSet {
        val set = OfflineSet(
            id = UUID.randomUUID().toString(),
            kind = kind,
            title = title,
            subtitle = subtitle,
            createdAt = System.currentTimeMillis(),
            entries = items.map {
                val entry = OfflineEntry(it.id, it.version, it.kind == MediaKind.VIDEO, it.width, it.height, it.takenAt, it.durationMs, false, it.hdr, it.propertySize, it.imageRev, it.favorite)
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
            // Sets share an item's files; refresh() keeps every set at the same version of it.
            val stillUsed = remaining.flatMap { set -> set.entries.map { it.id } }.toSet()
            val gone = removed.entries.map { it.id }.filter { it !in stillUsed }.toSet()
            mediaDir.listFiles { f -> f.name.substringBefore('_').toLongOrNull() in gone }?.forEach { it.delete() }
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

    fun clearAll() {
        WorkManager.getInstance(context).cancelUniqueWork(WORK_NAME)
        synchronized(lock) {
            setsDir.listFiles()?.forEach { it.delete() }
            mediaDir.listFiles()?.forEach { it.delete() }
            _sets.value = emptyList()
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
