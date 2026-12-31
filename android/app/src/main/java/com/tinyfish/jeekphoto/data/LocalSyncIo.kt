package com.tinyfish.jeekphoto.data

import android.Manifest
import android.content.ContentUris
import android.content.ContentValues
import android.content.Context
import android.content.pm.PackageManager
import android.media.MediaScannerConnection
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import androidx.core.content.ContextCompat
import com.tinyfish.jeekphoto.api.infrastructure.Serializer
import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.api.models.SyncUploadChunkResponse
import com.tinyfish.jeekphoto.api.models.SyncUploadResponse
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import com.tinyfish.jeekphoto.util.HttpStatusException
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.RandomAccessFile
import java.security.MessageDigest
import java.util.Locale
import java.util.UUID
import kotlin.coroutines.resume
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.MediaType
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.Request
import okhttp3.RequestBody
import okio.BufferedSink

internal const val SYNC_RESUMABLE_THRESHOLD_BYTES = 8L * 1024 * 1024
internal const val SYNC_UPLOAD_CHUNK_BYTES = 4 * 1024 * 1024
private const val SYNC_PART_RETENTION_MS = 24L * 60 * 60 * 1000

internal data class LocalFileSyncMeta(
    val fileName: String,
    val size: Long,
    val lastModifiedMs: Long,
)

internal data class DownloadedLocalFile(
    val uri: String,
    val size: Long,
    val actualLocalMtimeMs: Long,
    val remoteMtimeMs: Long,
)

private val videoExtensions = setOf("mp4", "m4v", "mov", "avi", "m2ts", "mts", "mpg", "mpeg", "mkv", "webm", "3gp")
private val syncSupportedExtensions = setOf(
    "jpg", "jpeg", "png", "gif", "bmp", "webp", "heic", "heif", "pef", "arw", "cr2", "dng", "nef",
    "mp4", "m4v", "mov", "avi", "m2ts", "mts", "mpg", "mpeg", "mkv", "webm", "3gp",
)

internal fun isVideoFileName(fileName: String): Boolean {
    val ext = fileName.substringAfterLast('.', "").lowercase(Locale.ROOT)
    return ext in videoExtensions
}

internal fun mimeTypeForFileName(fileName: String): String = when (fileName.substringAfterLast('.', "").lowercase(Locale.ROOT)) {
    "jpg", "jpeg" -> "image/jpeg"
    "png" -> "image/png"
    "gif" -> "image/gif"
    "bmp" -> "image/bmp"
    "webp" -> "image/webp"
    "heic" -> "image/heic"
    "heif" -> "image/heif"
    "dng" -> "image/x-adobe-dng"
    "mp4", "m4v" -> "video/mp4"
    "mov" -> "video/quicktime"
    "avi" -> "video/x-msvideo"
    "mts", "m2ts" -> "video/mp2t"
    "mpg", "mpeg" -> "video/mpeg"
    "mkv" -> "video/x-matroska"
    "webm" -> "video/webm"
    "3gp" -> "video/3gpp"
    else -> "application/octet-stream"
}

/**
 * O(1) system MediaStore change token:
 * - Android 11+ (API 30+): uses MediaStore.getVersion + MediaStore.getGeneration (single IPC, zero scan).
 * - Android 8–10 (API 26–29): uses MediaStore.getVersion + lightweight newest-item fingerprint.
 */
internal fun readLocalMediaToken(context: Context): String = runCatching {
    val version = MediaStore.getVersion(context)
    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
        val gen = MediaStore.getGeneration(context, MediaStore.VOLUME_EXTERNAL_PRIMARY)
        "$version:$gen"
    } else {
        val resolver = context.contentResolver
        fun collectionSig(uri: Uri): String = resolver.query(
            uri,
            arrayOf(MediaStore.MediaColumns._ID, MediaStore.MediaColumns.DATE_MODIFIED),
            null,
            null,
            "${MediaStore.MediaColumns.DATE_MODIFIED} DESC, ${MediaStore.MediaColumns._ID} DESC",
        )?.use { c ->
            val count = c.count
            if (c.moveToFirst()) "$count:${c.getLong(0)}:${c.getLong(1)}" else "0"
        } ?: "0"
        "$version:${collectionSig(MediaStore.Images.Media.EXTERNAL_CONTENT_URI)}:${collectionSig(MediaStore.Video.Media.EXTERNAL_CONTENT_URI)}"
    }
}.getOrDefault("")

@Suppress("DEPRECATION")
private fun loadLocalStIgnore(category: SyncCategory): StIgnoreMatcher {
    val root = runCatching { Environment.getExternalStorageDirectory() }.getOrNull() ?: return StIgnoreMatcher.EMPTY
    val candidate = when (category) {
        SyncCategory.PHOTOS -> File(root, "DCIM/Camera")
        SyncCategory.SCREENSHOTS -> listOf(
            File(root, "Pictures/Screenshots"),
            File(root, "DCIM/Screenshots"),
        ).firstOrNull { File(it, StIgnoreMatcher.IGNORE_FILE_NAME).isFile }
    }
    return StIgnoreMatcher.loadFromDirectory(candidate, defaultCaseInsensitive = true)
}

/**
 * Scans the phone's Photos (DCIM/Camera) or Screenshots (Screenshots / ScreenRecordings) media
 * using SQL-filtered MediaStore queries (zero per-file filesystem stat() syscalls), honoring
 * Syncthing-compatible `.stignore` and built-in ignore rules.
 */
internal suspend fun scanLocalSyncFiles(context: Context, category: SyncCategory): List<LocalSyncItem> = withContext(Dispatchers.IO) {
    if (!LocalPhotos.hasAccess(context)) return@withContext emptyList()
    val screenshots = category == SyncCategory.SCREENSHOTS
    val result = ArrayList<LocalSyncItem>()
    val relativePaths = Build.VERSION.SDK_INT >= 29
    val legacyCameraDirs = if (!relativePaths && !screenshots) legacyCameraDirectories(context) else emptyList()
    val ignoreMatcher = loadLocalStIgnore(category)

    if (LocalPhotos.hasImageAccess(context)) {
        querySyncCollection(
            context = context,
            collection = MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            isVideo = false,
            screenshots = screenshots,
            relativePaths = relativePaths,
            legacyCameraDirs = legacyCameraDirs,
            ignoreMatcher = ignoreMatcher,
            out = result,
        )
    }
    if (LocalPhotos.hasVideoAccess(context)) {
        querySyncCollection(
            context = context,
            collection = MediaStore.Video.Media.EXTERNAL_CONTENT_URI,
            isVideo = true,
            screenshots = screenshots,
            relativePaths = relativePaths,
            legacyCameraDirs = legacyCameraDirs,
            ignoreMatcher = ignoreMatcher,
            out = result,
        )
    }
    result
}

private suspend fun querySyncCollection(
    context: Context,
    collection: Uri,
    isVideo: Boolean,
    screenshots: Boolean,
    relativePaths: Boolean,
    legacyCameraDirs: List<String>,
    ignoreMatcher: StIgnoreMatcher,
    out: MutableList<LocalSyncItem>,
) {
    @Suppress("DEPRECATION")
    val projection = mutableListOf(
        MediaStore.MediaColumns._ID,
        MediaStore.MediaColumns.DISPLAY_NAME,
        MediaStore.MediaColumns.SIZE,
        MediaStore.MediaColumns.DATE_MODIFIED,
        MediaStore.MediaColumns.DATE_ADDED,
        MediaStore.MediaColumns.BUCKET_DISPLAY_NAME,
        MediaStore.MediaColumns.DATA,
    )
    val relPathIndex = if (relativePaths) {
        projection += MediaStore.MediaColumns.RELATIVE_PATH
        projection.lastIndex
    } else -1
    val volumeIndex = if (Build.VERSION.SDK_INT >= 29) {
        projection += MediaStore.MediaColumns.VOLUME_NAME
        projection.lastIndex
    } else -1
    val pendingIndex = if (Build.VERSION.SDK_INT >= 29) {
        projection += MediaStore.MediaColumns.IS_PENDING
        projection.lastIndex
    } else -1

    val (selection, selectionArgs) = if (relativePaths) {
        if (!screenshots) {
            "${MediaStore.MediaColumns.IS_PENDING}=0 AND ${MediaStore.MediaColumns.SIZE}>0 AND (" +
                "${MediaStore.MediaColumns.RELATIVE_PATH}=? OR ${MediaStore.MediaColumns.RELATIVE_PATH}=?)" to
                arrayOf("DCIM/Camera/", "DCIM/Camera")
        } else {
            "${MediaStore.MediaColumns.IS_PENDING}=0 AND ${MediaStore.MediaColumns.SIZE}>0 AND (" +
                "${MediaStore.MediaColumns.RELATIVE_PATH} LIKE ? OR " +
                "${MediaStore.MediaColumns.RELATIVE_PATH} LIKE ? OR " +
                "${MediaStore.MediaColumns.RELATIVE_PATH} LIKE ? OR " +
                "${MediaStore.MediaColumns.RELATIVE_PATH} LIKE ? OR " +
                "${MediaStore.MediaColumns.RELATIVE_PATH} LIKE ? OR " +
                "${MediaStore.MediaColumns.RELATIVE_PATH} LIKE ? OR " +
                "${MediaStore.MediaColumns.BUCKET_DISPLAY_NAME} IN (?,?,?,?,?,?,?))" to arrayOf(
                "%Screenshot%", "%ScreenRecord%", "%截图%", "%截屏%", "%录屏%", "%screenshot%",
                "Screenshots", "Screenshot", "截图", "截屏", "录屏", "ScreenRecordings", "ScreenRecorder",
            )
        }
    } else {
        "${MediaStore.MediaColumns.SIZE}>0" to null
    }

    context.contentResolver.query(collection, projection.toTypedArray(), selection, selectionArgs, null)?.use { cursor ->
        while (cursor.moveToNext()) {
            currentCoroutineContext().ensureActive()
            if (pendingIndex >= 0 && cursor.getInt(pendingIndex) != 0) continue

            val dataPath = cursor.getString(6).orEmpty().replace('\\', '/')
            val relOrData = if (relPathIndex >= 0) cursor.getString(relPathIndex).orEmpty().replace('\\', '/') else dataPath
            val bucket = cursor.getString(5).orEmpty()
            val matchesAlbum = when {
                screenshots -> (relOrData.split('/') + bucket).any {
                    it.equals("Screenshots", true) || it.equals("Screenshot", true) ||
                        it == "截图" || it == "截屏" || it == "录屏" ||
                        it.equals("ScreenRecordings", true) || it.equals("ScreenRecorder", true)
                }
                relativePaths -> relOrData.trimEnd('/').equals("DCIM/Camera", ignoreCase = true)
                else -> isLegacyCameraPath(dataPath, legacyCameraDirs)
            }
            if (!matchesAlbum) continue

            val rawName = cursor.getString(1).orEmpty().trim()
            if (rawName.isEmpty() || ignoreMatcher.isIgnored(rawName, isDirectory = false)) continue
            val ext = rawName.substringAfterLast('.', "").lowercase(Locale.ROOT)
            if (ext !in syncSupportedExtensions) continue

            // Read size and modified time straight from MediaStore SQLite without per-file FUSE stat().
            val size = cursor.getLong(2)
            if (size <= 0L) continue
            val mtimeMs = (cursor.getLong(3).takeIf { it > 0L } ?: cursor.getLong(4)) * 1000L
            if (mtimeMs <= 0L) continue

            val volume = if (volumeIndex >= 0) cursor.getString(volumeIndex) else null
            val source = if (volume.isNullOrBlank()) {
                collection
            } else if (isVideo) {
                MediaStore.Video.Media.getContentUri(volume)
            } else {
                MediaStore.Images.Media.getContentUri(volume)
            }
            val uri = ContentUris.withAppendedId(source, cursor.getLong(0))
            out += LocalSyncItem(
                uri = uri.toString(),
                fileName = rawName,
                size = size,
                lastModifiedMs = mtimeMs,
                isVideo = isVideo,
                filePath = dataPath.takeIf { it.isNotBlank() },
            )
        }
    }
}

private fun legacyCameraDirectories(context: Context): List<String> {
    val appDirectorySuffix = "/Android/data/${context.packageName}/files"
    return context.getExternalFilesDirs(null).mapNotNull { directory ->
        val path = directory?.path ?: return@mapNotNull null
        if (!path.endsWith(appDirectorySuffix)) return@mapNotNull null
        val cameraDirectory = "${path.removeSuffix(appDirectorySuffix)}/DCIM/Camera"
        runCatching { File(cameraDirectory).canonicalPath }.getOrDefault(cameraDirectory)
    }
}

private fun isLegacyCameraPath(path: String, cameraDirs: List<String>): Boolean {
    val parent = path.substringBeforeLast('/', "")
    if (!parent.endsWith("/DCIM/Camera", ignoreCase = true)) return false
    if (cameraDirs.any { it.equals(parent, ignoreCase = true) }) return true
    val resolved = runCatching { File(parent).canonicalPath }.getOrNull() ?: return false
    return cameraDirs.any { it.equals(resolved, ignoreCase = true) }
}

/**
 * Reads exact file name, byte size, and modification time of one local MediaStore photo/video
 * so Move-to-PC can check whether PC's sync directory already has the identical file.
 */
internal fun readLocalFileSyncMeta(context: Context, uri: Uri, fallbackName: String): LocalFileSyncMeta? {
    val resolver = context.contentResolver
    @Suppress("DEPRECATION")
    val projection = arrayOf(
        MediaStore.MediaColumns.DISPLAY_NAME,
        MediaStore.MediaColumns.SIZE,
        MediaStore.MediaColumns.DATE_MODIFIED,
        MediaStore.MediaColumns.DATE_ADDED,
        MediaStore.MediaColumns.DATA,
    )
    return runCatching {
        resolver.query(uri, projection, null, null, null)?.use { cursor ->
            if (!cursor.moveToFirst()) return@use null
            val displayName = cursor.getString(0)?.takeIf { it.isNotBlank() } ?: fallbackName
            val dataPath = cursor.getString(4)?.takeIf { it.isNotBlank() }
            var size = cursor.getLong(1)
            var mtimeMs = (cursor.getLong(2).takeIf { it > 0L } ?: cursor.getLong(3)) * 1000L
            if (size <= 0L || mtimeMs <= 0L) {
                val fileOnDisk = dataPath?.let { File(it) }?.takeIf { it.isFile && it.canRead() && it.length() > 0L }
                if (fileOnDisk != null) {
                    if (size <= 0L) size = fileOnDisk.length()
                    if (mtimeMs <= 0L) mtimeMs = fileOnDisk.lastModified()
                }
            }
            if (size <= 0L || mtimeMs <= 0L) return@use null
            val mimeType = runCatching { resolver.getType(uri) }.getOrNull()
            val normalizedName = normalizeUploadFileName(displayName, mimeType)
            LocalFileSyncMeta(normalizedName, size, mtimeMs)
        }
    }.getOrNull()
}

private fun openSyncInputStream(context: Context, item: LocalSyncItem): InputStream {
    val uri = Uri.parse(item.uri)
    val resolver = context.contentResolver
    val hasLocation = Build.VERSION.SDK_INT < 29 || ContextCompat.checkSelfPermission(
        context,
        Manifest.permission.ACCESS_MEDIA_LOCATION,
    ) == PackageManager.PERMISSION_GRANTED

    if (hasLocation && Build.VERSION.SDK_INT >= 29 && uri.authority == MediaStore.AUTHORITY) {
        try {
            resolver.openInputStream(MediaStore.setRequireOriginal(uri))?.let { return it }
        } catch (_: SecurityException) {
            // Fall back to direct file / standard MediaStore stream.
        } catch (_: UnsupportedOperationException) {
            // Provider does not support requireOriginal.
        }
    }
    if (!item.filePath.isNullOrBlank()) {
        val file = File(item.filePath)
        if (file.isFile && file.canRead()) {
            return file.inputStream()
        }
    }
    return resolver.openInputStream(uri) ?: throw IOException("无法读取本地文件：${item.fileName}")
}

/**
 * Uploads a local file to PC. Uses single-shot POST for small/medium files (< 8 MiB) and
 * resumable 4 MiB chunked upload (GET /upload/status + PUT /upload/chunk) for large files/videos.
 */
internal suspend fun uploadSyncFile(
    context: Context,
    connection: ServerConnection,
    category: SyncCategory,
    item: LocalSyncItem,
    overwrite: Boolean,
    shouldPauseOrCancel: () -> Boolean = { false },
): SyncUploadResponse = withContext(Dispatchers.IO) {
    if (item.size >= SYNC_RESUMABLE_THRESHOLD_BYTES) {
        uploadSyncFileResumable(context, connection, category, item, overwrite, shouldPauseOrCancel)
    } else {
        uploadSyncFileSingleShot(context, connection, category, item, overwrite)
    }
}

private fun uploadSyncFileSingleShot(
    context: Context,
    connection: ServerConnection,
    category: SyncCategory,
    item: LocalSyncItem,
    overwrite: Boolean,
): SyncUploadResponse {
    val url = "${ServerConnection.BASE_URL}api/v1/sync/upload".toHttpUrl().newBuilder()
        .addQueryParameter("category", category.value)
        .addQueryParameter("fileName", item.fileName)
        .addQueryParameter("lastModifiedMs", item.lastModifiedMs.toString())
        .addQueryParameter("overwrite", overwrite.toString())
        .build()

    val mediaType = mimeTypeForFileName(item.fileName).toMediaType()
    val body = object : RequestBody() {
        override fun contentType(): MediaType = mediaType
        override fun contentLength(): Long = item.size
        override fun writeTo(sink: BufferedSink) {
            openSyncInputStream(context, item).use { input ->
                val buffer = ByteArray(64 * 1024)
                while (true) {
                    val read = input.read(buffer)
                    if (read < 0) break
                    sink.write(buffer, 0, read)
                }
            }
        }
    }

    val request = Request.Builder().url(url).post(body).build()
    connection.uploadClient.newCall(request).execute().use { response ->
        val text = response.body.string()
        if (!response.isSuccessful) {
            val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail(text)
            throw HttpStatusException(
                method = "POST",
                path = url.encodedPath,
                host = connection.activeHost,
                code = response.code,
                serverDetail = detail,
                bodySnippet = snippet,
            )
        }
        return Serializer.kotlinxSerializationJson.decodeFromString(SyncUploadResponse.serializer(), text)
    }
}

private suspend fun uploadSyncFileResumable(
    context: Context,
    connection: ServerConnection,
    category: SyncCategory,
    item: LocalSyncItem,
    overwrite: Boolean,
    shouldPauseOrCancel: () -> Boolean,
): SyncUploadResponse {
    val statusResp = connection.sync.getSyncUploadStatus(
        category = category,
        fileName = item.fileName,
        totalSize = item.size,
        lastModifiedMs = item.lastModifiedMs,
    )
    var offset = if (statusResp.isSuccessful) {
        statusResp.body()?.receivedBytes?.coerceIn(0L, item.size) ?: 0L
    } else {
        0L
    }

    val mediaType = "application/octet-stream".toMediaType()
    val chunkBuffer = ByteArray(SYNC_UPLOAD_CHUNK_BYTES)

    var input = openSyncInputStream(context, item)
    try {
        if (offset > 0L) {
            var remainingToSkip = offset
            while (remainingToSkip > 0L) {
                currentCoroutineContext().ensureActive()
                val skipped = input.skip(remainingToSkip)
                if (skipped > 0L) {
                    remainingToSkip -= skipped
                } else {
                    val discard = input.read(chunkBuffer, 0, remainingToSkip.coerceAtMost(chunkBuffer.size.toLong()).toInt())
                    if (discard < 0) {
                        offset = 0L
                        input.close()
                        input = openSyncInputStream(context, item)
                        break
                    }
                    remainingToSkip -= discard
                }
            }
        }

        while (offset < item.size) {
            currentCoroutineContext().ensureActive()
            if (shouldPauseOrCancel()) {
                throw IOException("同步已暂停，下次将从断点继续上传：${item.fileName}")
            }

            val want = (item.size - offset).coerceAtMost(chunkBuffer.size.toLong()).toInt()
            var chunkRead = 0
            while (chunkRead < want) {
                val n = input.read(chunkBuffer, chunkRead, want - chunkRead)
                if (n < 0) break
                chunkRead += n
            }
            if (chunkRead <= 0) {
                throw IOException("读取本地文件提前结束：${item.fileName}")
            }

            val chunkUrl = "${ServerConnection.BASE_URL}api/v1/sync/upload/chunk".toHttpUrl().newBuilder()
                .addQueryParameter("category", category.value)
                .addQueryParameter("fileName", item.fileName)
                .addQueryParameter("offset", offset.toString())
                .addQueryParameter("totalSize", item.size.toString())
                .addQueryParameter("lastModifiedMs", item.lastModifiedMs.toString())
                .addQueryParameter("overwrite", overwrite.toString())
                .build()

            val chunkLen = chunkRead
            val body = object : RequestBody() {
                override fun contentType(): MediaType = mediaType
                override fun contentLength(): Long = chunkLen.toLong()
                override fun writeTo(sink: BufferedSink) {
                    sink.write(chunkBuffer, 0, chunkLen)
                }
            }

            val request = Request.Builder().url(chunkUrl).put(body).build()
            val chunkResult = connection.uploadClient.newCall(request).execute().use { response ->
                val text = response.body.string()
                if (!response.isSuccessful) {
                    val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail(text)
                    throw HttpStatusException(
                        method = "PUT",
                        path = chunkUrl.encodedPath,
                        host = connection.activeHost,
                        code = response.code,
                        serverDetail = detail,
                        bodySnippet = snippet,
                    )
                }
                Serializer.kotlinxSerializationJson.decodeFromString(SyncUploadChunkResponse.serializer(), text)
            }

            if (chunkResult.completed && chunkResult.committed != null) {
                return chunkResult.committed
            }
            if (chunkResult.receivedBytes <= offset) {
                throw IOException("分片上传进度未前进（${chunkResult.receivedBytes} <= $offset）：${item.fileName}")
            }
            offset = chunkResult.receivedBytes
        }
    } finally {
        try { input.close() } catch (_: Throwable) {}
    }

    throw IOException("分片上传未完成提交：${item.fileName}")
}

/**
 * Downloads a file from PC. For files >= 8 MiB, stages into a deterministic `.part` file in cache
 * and uses HTTP `Range` to resume cleanly after Wi-Fi drops or background interruptions.
 */
internal suspend fun downloadSyncFile(
    context: Context,
    connection: ServerConnection,
    category: SyncCategory,
    remote: RemoteSyncItem,
    replaceExisting: LocalSyncItem?,
): DownloadedLocalFile = withContext(Dispatchers.IO) {
    if (remote.size >= SYNC_RESUMABLE_THRESHOLD_BYTES) {
        downloadSyncFileResumable(context, connection, category, remote, replaceExisting)
    } else {
        downloadSyncFileDirect(context, connection, category, remote, replaceExisting)
    }
}

private suspend fun downloadSyncFileDirect(
    context: Context,
    connection: ServerConnection,
    category: SyncCategory,
    remote: RemoteSyncItem,
    replaceExisting: LocalSyncItem?,
): DownloadedLocalFile {
    val url = "${ServerConnection.BASE_URL}api/v1/sync/download".toHttpUrl().newBuilder()
        .addQueryParameter("category", category.value)
        .addQueryParameter("fileName", remote.fileName)
        .build()

    val request = Request.Builder().url(url).get().build()
    connection.uploadClient.newCall(request).execute().use { response ->
        if (!response.isSuccessful) {
            val raw = runCatching { response.body.string() }.getOrNull()
            val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail(raw)
            throw HttpStatusException(
                method = "GET",
                path = url.encodedPath,
                host = connection.activeHost,
                code = response.code,
                serverDetail = detail,
                bodySnippet = snippet,
            )
        }
        val remoteMtimeMs = response.header("X-JeekPhoto-LastModifiedMs")?.toLongOrNull() ?: remote.lastModifiedMs
        val expectedBytes = response.body.contentLength().takeIf { it > 0L } ?: remote.size
        return commitDownloadedStream(context, category, remote.fileName, response.body.byteStream(), expectedBytes, remoteMtimeMs, replaceExisting)
    }
}

private suspend fun downloadSyncFileResumable(
    context: Context,
    connection: ServerConnection,
    category: SyncCategory,
    remote: RemoteSyncItem,
    replaceExisting: LocalSyncItem?,
): DownloadedLocalFile {
    val stagingDir = File(context.cacheDir, "sync-downloads").apply { mkdirs() }
    pruneStaleDownloadParts(stagingDir)

    val key = sha256Hex("${category.value}|${remote.fileName.lowercase(Locale.ROOT)}").take(24)
    val partFile = File(stagingDir, "$key.part")
    val metaFile = File(stagingDir, "$key.meta")
    val expectedMeta = "${remote.size}|${remote.lastModifiedMs}"

    var existingBytes = 0L
    if (partFile.isFile && metaFile.isFile && runCatching { metaFile.readText() }.getOrNull() == expectedMeta) {
        val len = partFile.length()
        if (len in 1 until remote.size) {
            existingBytes = len
        } else if (len != remote.size) {
            partFile.delete()
        } else {
            existingBytes = len
        }
    } else {
        partFile.delete()
        metaFile.delete()
    }

    var remoteMtimeMs = remote.lastModifiedMs
    if (existingBytes < remote.size) {
        val url = "${ServerConnection.BASE_URL}api/v1/sync/download".toHttpUrl().newBuilder()
            .addQueryParameter("category", category.value)
            .addQueryParameter("fileName", remote.fileName)
            .build()

        val reqBuilder = Request.Builder().url(url).get()
        if (existingBytes > 0L) {
            reqBuilder.header("Range", "bytes=$existingBytes-")
        }

        connection.uploadClient.newCall(reqBuilder.build()).execute().use { response ->
            if (!response.isSuccessful) {
                if (response.code == 416) {
                    partFile.delete()
                    metaFile.delete()
                }
                val raw = runCatching { response.body.string() }.getOrNull()
                val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail(raw)
                throw HttpStatusException(
                    method = "GET",
                    path = url.encodedPath,
                    host = connection.activeHost,
                    code = response.code,
                    serverDetail = detail,
                    bodySnippet = snippet,
                )
            }

            remoteMtimeMs = response.header("X-JeekPhoto-LastModifiedMs")?.toLongOrNull() ?: remote.lastModifiedMs
            val append = response.code == 206 && existingBytes > 0L
            if (!append) {
                existingBytes = 0L
                partFile.delete()
            }
            metaFile.writeText("${remote.size}|$remoteMtimeMs")

            RandomAccessFile(partFile, "rw").use { raf ->
                if (append) {
                    raf.seek(existingBytes)
                } else {
                    raf.setLength(0L)
                }
                val buffer = ByteArray(64 * 1024)
                val input = response.body.byteStream()
                var total = existingBytes
                while (true) {
                    currentCoroutineContext().ensureActive()
                    val read = input.read(buffer)
                    if (read < 0) break
                    raf.write(buffer, 0, read)
                    total += read
                }
                raf.fd.sync()
                if (total != remote.size) {
                    throw IOException("下载中断（已缓存 $total/${remote.size} 字节），下次将断点续传：${remote.fileName}")
                }
            }
        }
    }

    val committed = FileInputStream(partFile).use { input ->
        commitDownloadedStream(context, category, remote.fileName, input, remote.size, remoteMtimeMs, replaceExisting)
    }
    partFile.delete()
    metaFile.delete()
    return committed
}

private fun pruneStaleDownloadParts(stagingDir: File) {
    val cutoff = System.currentTimeMillis() - SYNC_PART_RETENTION_MS
    stagingDir.listFiles()?.forEach { file ->
        if (file.lastModified() < cutoff) {
            try { file.delete() } catch (_: Throwable) {}
        }
    }
}

/**
 * Renames a local phone file in-place when PC renamed a synced file (matched by fingerprint).
 * Returns the updated [LocalSyncItem] on success, or null if OS permissions prevent in-place rename
 * (caller cleanly falls back to download + delete).
 */
internal suspend fun renameLocalSyncFile(
    context: Context,
    fromLocal: LocalSyncItem,
    newFileName: String,
    remoteMtimeMs: Long,
): LocalSyncItem? = withContext(Dispatchers.IO) {
    val canDirectWrite = canManageMedia() || (
        Build.VERSION.SDK_INT <= 28 && ContextCompat.checkSelfPermission(
            context,
            Manifest.permission.WRITE_EXTERNAL_STORAGE,
        ) == PackageManager.PERMISSION_GRANTED
    )

    if (canDirectWrite && !fromLocal.filePath.isNullOrBlank()) {
        val src = File(fromLocal.filePath)
        val parent = src.parentFile
        if (src.isFile && parent != null) {
            val dst = File(parent, newFileName)
            if (!dst.exists() && src.renameTo(dst)) {
                dst.setLastModified(remoteMtimeMs)
                val newUri = scanFileIntoMediaStore(context, dst)
                // Remove stale old MediaStore row only when a distinct new URI was indexed.
                if (newUri != null && newUri.toString() != fromLocal.uri) {
                    try { context.contentResolver.delete(Uri.parse(fromLocal.uri), null, null) } catch (_: Throwable) {}
                }
                val actualMtime = dst.lastModified().takeIf { it > 0L } ?: remoteMtimeMs
                return@withContext LocalSyncItem(
                    uri = newUri?.toString() ?: fromLocal.uri,
                    fileName = newFileName,
                    size = dst.length(),
                    lastModifiedMs = actualMtime,
                    isVideo = isVideoFileName(newFileName),
                    filePath = dst.absolutePath,
                )
            }
        }
    }

    // Fallback: try MediaStore DISPLAY_NAME update for app-owned items on Android 10+.
    if (Build.VERSION.SDK_INT >= 29) {
        val uri = Uri.parse(fromLocal.uri)
        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, newFileName)
        }
        val updated = runCatching { context.contentResolver.update(uri, values, null, null) }.getOrDefault(0)
        if (updated > 0) {
            val meta = readLocalFileSyncMeta(context, uri, newFileName)
            return@withContext fromLocal.copy(
                fileName = newFileName,
                size = meta?.size ?: fromLocal.size,
                lastModifiedMs = meta?.lastModifiedMs ?: fromLocal.lastModifiedMs,
                isVideo = isVideoFileName(newFileName),
            )
        }
    }

    null
}

private suspend fun commitDownloadedStream(
    context: Context,
    category: SyncCategory,
    fileName: String,
    stream: InputStream,
    expectedBytes: Long,
    remoteMtimeMs: Long,
    replaceExisting: LocalSyncItem?,
): DownloadedLocalFile {
    val canDirectWrite = canManageMedia() || (
        Build.VERSION.SDK_INT <= 28 && ContextCompat.checkSelfPermission(
            context,
            Manifest.permission.WRITE_EXTERNAL_STORAGE,
        ) == PackageManager.PERMISSION_GRANTED
    )
    return if (canDirectWrite) {
        writeDirectlyToStorage(context, category, fileName, stream, expectedBytes, remoteMtimeMs, replaceExisting)
    } else {
        writeViaMediaStore(context, category, fileName, stream, expectedBytes, remoteMtimeMs, replaceExisting)
    }
}

private suspend fun writeDirectlyToStorage(
    context: Context,
    category: SyncCategory,
    fileName: String,
    input: InputStream,
    expectedBytes: Long,
    remoteMtimeMs: Long,
    replaceExisting: LocalSyncItem?,
): DownloadedLocalFile {
    val isVideo = isVideoFileName(fileName)
    val existingFile = replaceExisting?.filePath?.let { File(it) }?.takeIf { it.parentFile != null }
    val targetDir = existingFile?.parentFile ?: run {
        @Suppress("DEPRECATION")
        val externalRoot = Environment.getExternalStorageDirectory()
        val relDir = when (category) {
            SyncCategory.PHOTOS -> "DCIM/Camera"
            SyncCategory.SCREENSHOTS -> if (isVideo) "Movies/ScreenRecordings" else "Pictures/Screenshots"
        }
        File(externalRoot, relDir)
    }
    if (!targetDir.exists() && !targetDir.mkdirs()) {
        throw IOException("无法创建手机目录：${targetDir.absolutePath}")
    }

    val targetFile = File(targetDir, fileName)
    val tempFile = File(targetDir, ".jeekphoto-sync-${UUID.randomUUID()}.tmp")
    try {
        var written = 0L
        FileOutputStream(tempFile).use { output ->
            val buffer = ByteArray(64 * 1024)
            while (true) {
                currentCoroutineContext().ensureActive()
                val read = input.read(buffer)
                if (read < 0) break
                output.write(buffer, 0, read)
                written += read
            }
            output.flush()
            output.fd.sync()
        }
        if (written <= 0L || (expectedBytes > 0L && written != expectedBytes)) {
            throw IOException("下载文件不完整：$fileName（预期 $expectedBytes 字节，实际 $written 字节）")
        }
        tempFile.setLastModified(remoteMtimeMs)
        if (targetFile.exists() && !targetFile.delete()) {
            throw IOException("无法替换手机旧文件：$fileName")
        }
        if (!tempFile.renameTo(targetFile)) {
            tempFile.copyTo(targetFile, overwrite = true)
            tempFile.delete()
        }
        targetFile.setLastModified(remoteMtimeMs)

        val scannedUri = scanFileIntoMediaStore(context, targetFile)
        val actualMtime = targetFile.lastModified().takeIf { it > 0L } ?: remoteMtimeMs
        return DownloadedLocalFile(
            uri = scannedUri?.toString() ?: replaceExisting?.uri.orEmpty(),
            size = targetFile.length(),
            actualLocalMtimeMs = actualMtime,
            remoteMtimeMs = remoteMtimeMs,
        )
    } finally {
        if (tempFile.exists()) tempFile.delete()
    }
}

private suspend fun writeViaMediaStore(
    context: Context,
    category: SyncCategory,
    fileName: String,
    input: InputStream,
    expectedBytes: Long,
    remoteMtimeMs: Long,
    replaceExisting: LocalSyncItem?,
): DownloadedLocalFile {
    val resolver = context.contentResolver
    val isVideo = isVideoFileName(fileName)
    val collection = if (isVideo) {
        if (Build.VERSION.SDK_INT >= 29) MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
        else MediaStore.Video.Media.EXTERNAL_CONTENT_URI
    } else {
        if (Build.VERSION.SDK_INT >= 29) MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
        else MediaStore.Images.Media.EXTERNAL_CONTENT_URI
    }

    if (replaceExisting != null) {
        val existingUri = Uri.parse(replaceExisting.uri)
        val deleted = canDeleteSilently(context, mediaStore = true, albumId = "") &&
            deleteLocalPhotoSilent(context, existingUri, mediaStore = true) == SilentDeleteOutcome.DELETED
        if (!deleted) {
            // Avoid inserting a duplicate "name (1).ext": try in-place overwrite (works for app-owned items),
            // and fail clearly when MediaStore forbids modifying another app's file without MANAGE_MEDIA/all-files.
            val stream = try {
                resolver.openOutputStream(existingUri, "wt")
            } catch (e: SecurityException) {
                throw IOException("无法覆盖已有文件 $fileName：请授予“所有文件访问”或“管理媒体”权限后再同步", e)
            } ?: throw IOException("无法覆盖已有文件 $fileName：无法打开写入流")

            var written = 0L
            stream.use { output ->
                val buffer = ByteArray(64 * 1024)
                while (true) {
                    currentCoroutineContext().ensureActive()
                    val read = input.read(buffer)
                    if (read < 0) break
                    output.write(buffer, 0, read)
                    written += read
                }
                output.flush()
            }
            if (written <= 0L || (expectedBytes > 0L && written != expectedBytes)) {
                throw IOException("下载文件不完整：$fileName")
            }
            if (Build.VERSION.SDK_INT >= 29) {
                val doneValues = ContentValues().apply {
                    put(MediaStore.MediaColumns.DATE_MODIFIED, remoteMtimeMs / 1000L)
                }
                try { resolver.update(existingUri, doneValues, null, null) } catch (_: Throwable) {}
            }
            val actualMeta = readLocalFileSyncMeta(context, existingUri, fileName)
            return DownloadedLocalFile(
                uri = existingUri.toString(),
                size = actualMeta?.size ?: written,
                actualLocalMtimeMs = actualMeta?.lastModifiedMs ?: System.currentTimeMillis(),
                remoteMtimeMs = remoteMtimeMs,
            )
        }
    }

    val relPath = when (category) {
        SyncCategory.PHOTOS -> "DCIM/Camera"
        SyncCategory.SCREENSHOTS -> if (isVideo) "Movies/ScreenRecordings" else "Pictures/Screenshots"
    }
    val values = ContentValues().apply {
        put(MediaStore.MediaColumns.DISPLAY_NAME, fileName)
        put(MediaStore.MediaColumns.MIME_TYPE, mimeTypeForFileName(fileName))
        if (Build.VERSION.SDK_INT >= 29) {
            put(MediaStore.MediaColumns.RELATIVE_PATH, relPath)
            put(MediaStore.MediaColumns.IS_PENDING, 1)
        }
    }

    val insertedUri = resolver.insert(collection, values) ?: throw IOException("无法写入手机相册：$fileName")
    try {
        var written = 0L
        resolver.openOutputStream(insertedUri, "w")?.use { output ->
            val buffer = ByteArray(64 * 1024)
            while (true) {
                currentCoroutineContext().ensureActive()
                val read = input.read(buffer)
                if (read < 0) break
                output.write(buffer, 0, read)
                written += read
            }
            output.flush()
        } ?: throw IOException("无法打开写入流：$fileName")

        if (written <= 0L || (expectedBytes > 0L && written != expectedBytes)) {
            throw IOException("下载文件不完整：$fileName")
        }

        if (Build.VERSION.SDK_INT >= 29) {
            val doneValues = ContentValues().apply {
                put(MediaStore.MediaColumns.IS_PENDING, 0)
                put(MediaStore.MediaColumns.DATE_MODIFIED, remoteMtimeMs / 1000L)
            }
            try { resolver.update(insertedUri, doneValues, null, null) } catch (_: Throwable) {}
        }

        val actualMeta = readLocalFileSyncMeta(context, insertedUri, fileName)
        return DownloadedLocalFile(
            uri = insertedUri.toString(),
            size = actualMeta?.size ?: written,
            actualLocalMtimeMs = actualMeta?.lastModifiedMs ?: System.currentTimeMillis(),
            remoteMtimeMs = remoteMtimeMs,
        )
    } catch (e: Exception) {
        try { resolver.delete(insertedUri, null, null) } catch (_: Throwable) {}
        throw e
    }
}

private suspend fun scanFileIntoMediaStore(context: Context, file: File): Uri? = withTimeoutOrNull(5_000L) {
    suspendCancellableCoroutine { cont ->
        MediaScannerConnection.scanFile(
            context,
            arrayOf(file.absolutePath),
            arrayOf(mimeTypeForFileName(file.name)),
        ) { _, uri ->
            if (cont.isActive) cont.resume(uri)
        }
    }
}

private fun sha256Hex(value: String): String {
    val bytes = MessageDigest.getInstance("SHA-256").digest(value.toByteArray(Charsets.UTF_8))
    return bytes.joinToString("") { "%02x".format(it) }
}
