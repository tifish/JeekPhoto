package com.tinyfish.jeekphoto.data

import android.content.Context
import android.graphics.Bitmap
import android.media.MediaMetadataRetriever
import android.net.Uri
import android.os.Build
import android.util.Size
import coil3.ImageLoader
import coil3.asImage
import coil3.decode.DataSource
import coil3.fetch.FetchResult
import coil3.fetch.Fetcher
import coil3.fetch.ImageFetchResult
import coil3.request.Options

/** Decodes a thumbnail frame for local video content URIs using MediaStore or MediaMetadataRetriever. */
internal class LocalVideoThumbnailFetcher(
    private val context: Context,
    private val uri: Uri,
) : Fetcher {
    override suspend fun fetch(): FetchResult? {
        val bitmap = loadVideoThumbnail(context, uri) ?: return null
        return ImageFetchResult(
            image = bitmap.asImage(),
            isSampled = true,
            dataSource = DataSource.DISK,
        )
    }

    class Factory(private val context: Context) : Fetcher.Factory<Uri> {
        override fun create(data: Uri, options: Options, imageLoader: ImageLoader): Fetcher? {
            if (data.scheme != "content" && data.scheme != "file") return null
            val mime = runCatching { context.contentResolver.getType(data) }.getOrNull().orEmpty()
            val isVideo = mime.startsWith("video/") || data.toString().contains("/video/media/")
            return if (isVideo) LocalVideoThumbnailFetcher(context, data) else null
        }
    }
}

private fun loadVideoThumbnail(context: Context, uri: Uri): Bitmap? {
    if (Build.VERSION.SDK_INT >= 29) {
        runCatching { context.contentResolver.loadThumbnail(uri, Size(480, 480), null) }
            .getOrNull()
            ?.let { return it }
    }
    val retriever = MediaMetadataRetriever()
    return try {
        retriever.setDataSource(context, uri)
        if (Build.VERSION.SDK_INT >= 27) {
            retriever.getScaledFrameAtTime(1_000_000L, MediaMetadataRetriever.OPTION_CLOSEST_SYNC, 480, 480)
                ?: retriever.getScaledFrameAtTime(0L, MediaMetadataRetriever.OPTION_CLOSEST_SYNC, 480, 480)
        } else {
            retriever.getFrameAtTime(1_000_000L, MediaMetadataRetriever.OPTION_CLOSEST_SYNC)
                ?: retriever.getFrameAtTime(0L, MediaMetadataRetriever.OPTION_CLOSEST_SYNC)
        }
    } catch (_: Exception) {
        null
    } finally {
        runCatching { retriever.release() }
    }
}
