package com.tinyfish.jeekphoto.data

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.media.MediaMetadataRetriever
import android.net.Uri
import android.os.Build
import android.util.Size
import coil3.ImageLoader
import coil3.Uri as CoilUri
import coil3.asImage
import coil3.decode.DataSource
import coil3.fetch.FetchResult
import coil3.fetch.Fetcher
import coil3.fetch.ImageFetchResult
import coil3.key.Keyer
import coil3.request.Options
import java.io.File
import java.security.MessageDigest
import java.util.concurrent.atomic.AtomicInteger

/** Explicit Coil model for a local video's first-frame thumbnail so the cache key carries its timestamp and target size. */
internal data class LocalVideoThumbModel(
    val uri: Uri,
    val stamp: Long,
    val maxSide: Int = 480,
)

internal class LocalVideoThumbKeyer : Keyer<LocalVideoThumbModel> {
    override fun key(data: LocalVideoThumbModel, options: Options): String =
        localVideoThumbCacheKey(data.uri.toString(), data.stamp, data.maxSide)
}

internal fun localVideoThumbCacheKey(uri: String, stamp: Long, maxSide: Int): String =
    "local-video:$uri:$stamp:$maxSide"

internal fun localVideoThumbFileName(key: String): String {
    val digest = MessageDigest.getInstance("SHA-256").digest(key.toByteArray(Charsets.UTF_8))
    return digest.joinToString("") { "%02x".format(it) } + ".jpg"
}

/** Persistent disk cache for extracted local video first frames, trimmed by LRU when over the byte limit. */
internal class LocalVideoThumbDiskCache(
    private val directory: File,
    private val maxBytes: Long = 128L * 1024 * 1024,
    private val trimTargetBytes: Long = 96L * 1024 * 1024,
) {
    private val writes = AtomicInteger(0)

    fun fileFor(key: String): File = File(directory, localVideoThumbFileName(key))

    fun readBytes(key: String): ByteArray? {
        val file = fileFor(key)
        if (!file.isFile) return null
        val bytes = runCatching { file.readBytes() }.getOrNull() ?: return null
        if (bytes.isEmpty()) return null
        // Touch mtime for LRU ordering without blocking on errors.
        try { file.setLastModified(System.currentTimeMillis()) } catch (_: Throwable) {}
        return bytes
    }

    fun writeBytes(key: String, bytes: ByteArray) {
        if (bytes.isEmpty()) return
        try {
            directory.mkdirs()
            val target = fileFor(key)
            val temp = File(directory, "${target.name}.tmp")
            temp.writeBytes(bytes)
            if (!temp.renameTo(target)) {
                target.writeBytes(bytes)
                temp.delete()
            }
            if (writes.incrementAndGet() % 20 == 0) trimIfNeeded()
        } catch (_: Throwable) {}
    }

    fun trimIfNeeded() {
        val files = directory.listFiles { f -> f.isFile && f.name.endsWith(".jpg") } ?: return
        var total = files.sumOf { it.length() }
        if (total <= maxBytes) return
        val oldestFirst = files.sortedBy { it.lastModified() }
        for (file in oldestFirst) {
            if (total <= trimTargetBytes) break
            val size = file.length()
            if (file.delete()) total -= size
        }
    }
}

/**
 * Extracts and caches the first frame of a local video (MediaStore or SAF document URI).
 * Note: Coil 3 maps android.net.Uri to coil3.Uri before fetcher lookup, so both [LocalVideoThumbModel]
 * and [CoilUri] factories are provided.
 */
internal class LocalVideoThumbnailFetcher(
    private val context: Context,
    private val uri: Uri,
    private val cacheKey: String,
    private val maxSide: Int,
    private val diskCache: LocalVideoThumbDiskCache,
) : Fetcher {
    override suspend fun fetch(): FetchResult? {
        diskCache.readBytes(cacheKey)?.let { cached ->
            val decoded = BitmapFactory.decodeByteArray(cached, 0, cached.size)
            if (decoded != null) {
                return ImageFetchResult(
                    image = decoded.asImage(),
                    isSampled = true,
                    dataSource = DataSource.DISK,
                )
            }
        }

        val bitmap = extractFirstVideoFrame(context, uri, maxSide) ?: return null
        try {
            val out = java.io.ByteArrayOutputStream()
            if (bitmap.compress(Bitmap.CompressFormat.JPEG, 85, out)) {
                diskCache.writeBytes(cacheKey, out.toByteArray())
            }
        } catch (_: Throwable) {}
        return ImageFetchResult(
            image = bitmap.asImage(),
            isSampled = true,
            dataSource = DataSource.DISK,
        )
    }

    class ModelFactory(
        private val context: Context,
        private val diskCache: LocalVideoThumbDiskCache = defaultDiskCache(context),
    ) : Fetcher.Factory<LocalVideoThumbModel> {
        override fun create(data: LocalVideoThumbModel, options: Options, imageLoader: ImageLoader): Fetcher {
            val key = localVideoThumbCacheKey(data.uri.toString(), data.stamp, data.maxSide)
            return LocalVideoThumbnailFetcher(context, data.uri, key, data.maxSide, diskCache)
        }
    }

    /** Fallback factory when a raw video URI is passed directly to Coil 3 (mapped to coil3.Uri). */
    class UriFactory(
        private val context: Context,
        private val diskCache: LocalVideoThumbDiskCache = defaultDiskCache(context),
    ) : Fetcher.Factory<CoilUri> {
        override fun create(data: CoilUri, options: Options, imageLoader: ImageLoader): Fetcher? {
            if (data.scheme != "content" && data.scheme != "file") return null
            val androidUri = Uri.parse(data.toString())
            val mime = runCatching { context.contentResolver.getType(androidUri) }.getOrNull().orEmpty()
            val isVideo = mime.startsWith("video/") || data.toString().contains("/video/media/")
            if (!isVideo) return null
            val key = localVideoThumbCacheKey(data.toString(), 0L, 480)
            return LocalVideoThumbnailFetcher(context, androidUri, key, 480, diskCache)
        }
    }

    companion object {
        fun defaultDiskCache(context: Context): LocalVideoThumbDiskCache =
            LocalVideoThumbDiskCache(File(context.applicationContext.cacheDir, "local_video_frames"))
    }
}

private fun extractFirstVideoFrame(context: Context, uri: Uri, maxSide: Int): Bitmap? {
    val retriever = MediaMetadataRetriever()
    val fromRetriever = try {
        retriever.setDataSource(context, uri)
        if (Build.VERSION.SDK_INT >= 27) {
            retriever.getScaledFrameAtTime(0L, MediaMetadataRetriever.OPTION_CLOSEST_SYNC, maxSide, maxSide)
                ?: retriever.getScaledFrameAtTime(0L, MediaMetadataRetriever.OPTION_CLOSEST, maxSide, maxSide)
                ?: retriever.getFrameAtTime(0L, MediaMetadataRetriever.OPTION_CLOSEST_SYNC)?.let { scaleDown(it, maxSide) }
                ?: retriever.getFrameAtTime(-1L)?.let { scaleDown(it, maxSide) }
        } else {
            (retriever.getFrameAtTime(0L, MediaMetadataRetriever.OPTION_CLOSEST_SYNC)
                ?: retriever.getFrameAtTime(0L, MediaMetadataRetriever.OPTION_CLOSEST)
                ?: retriever.getFrameAtTime(-1L))
                ?.let { scaleDown(it, maxSide) }
        }
    } catch (_: Exception) {
        null
    } finally {
        try { retriever.release() } catch (_: Throwable) {}
    }
    if (fromRetriever != null) return fromRetriever

    if (Build.VERSION.SDK_INT >= 29) {
        return runCatching { context.contentResolver.loadThumbnail(uri, Size(maxSide, maxSide), null) }.getOrNull()
    }
    return null
}

private fun scaleDown(bitmap: Bitmap, maxSide: Int): Bitmap {
    val longest = maxOf(bitmap.width, bitmap.height)
    if (longest <= maxSide || longest <= 0) return bitmap
    val scale = maxSide.toFloat() / longest
    val targetW = (bitmap.width * scale).toInt().coerceAtLeast(1)
    val targetH = (bitmap.height * scale).toInt().coerceAtLeast(1)
    val scaled = Bitmap.createScaledBitmap(bitmap, targetW, targetH, true)
    if (scaled != bitmap) bitmap.recycle()
    return scaled
}
