package com.tinyfish.jeekphoto.data

import android.Manifest
import android.content.ContentUris
import android.content.Context
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.DocumentsContract
import android.provider.MediaStore
import androidx.core.content.ContextCompat
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import java.io.File
import java.io.IOException
import java.time.Instant
import java.time.ZoneId

data class LocalPhoto(
    val uri: Uri,
    val name: String,
    val takenAt: Long,
    val isVideo: Boolean = false,
    val durationMs: Long = 0L,
) {
    val day: String get() = if (takenAt > 0) Instant.ofEpochMilli(takenAt)
        .atZone(ZoneId.systemDefault()).toLocalDate().toString() else UNKNOWN_DAY

    companion object {
        const val UNKNOWN_DAY = "日期未知"
    }
}

internal const val BUSY_DAY_MIN_PHOTOS = 10

/** Keeps only photos belonging to dated days that have at least [threshold] items. */
internal fun filterBusyDays(photos: List<LocalPhoto>, threshold: Int = BUSY_DAY_MIN_PHOTOS): List<LocalPhoto> {
    val eligible = busyDaysOf(photos.map { it.day }, threshold)
    return photos.filter { it.day in eligible }
}

internal fun busyDaysOf(days: List<String>, threshold: Int = BUSY_DAY_MIN_PHOTOS): Set<String> =
    days.groupingBy { it }
        .eachCount()
        .filter { (day, count) -> day != LocalPhoto.UNKNOWN_DAY && count >= threshold }
        .keys

data class LocalAlbum(val id: String, val name: String)

/** Device-only image and video sources accessed through MediaStore or a user-selected document tree. */
object LocalPhotos {
    private const val CAMERA_DIRECTORY = "DCIM/Camera"

    val defaults = listOf(LocalAlbum("photos", "照片"), LocalAlbum("screenshots", "截图"))

    fun permissions(): Array<String> = when {
        Build.VERSION.SDK_INT >= 34 -> arrayOf(
            Manifest.permission.READ_MEDIA_IMAGES,
            Manifest.permission.READ_MEDIA_VIDEO,
            Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED,
        )
        Build.VERSION.SDK_INT >= 33 -> arrayOf(
            Manifest.permission.READ_MEDIA_IMAGES,
            Manifest.permission.READ_MEDIA_VIDEO,
        )
        else -> arrayOf(Manifest.permission.READ_EXTERNAL_STORAGE)
    }

    fun hasImageAccess(context: Context): Boolean = when {
        Build.VERSION.SDK_INT >= 34 -> granted(context, Manifest.permission.READ_MEDIA_IMAGES) ||
            granted(context, Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED)
        Build.VERSION.SDK_INT >= 33 -> granted(context, Manifest.permission.READ_MEDIA_IMAGES)
        else -> granted(context, Manifest.permission.READ_EXTERNAL_STORAGE)
    }

    fun hasVideoAccess(context: Context): Boolean = when {
        Build.VERSION.SDK_INT >= 34 -> granted(context, Manifest.permission.READ_MEDIA_VIDEO) ||
            granted(context, Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED)
        Build.VERSION.SDK_INT >= 33 -> granted(context, Manifest.permission.READ_MEDIA_VIDEO)
        else -> granted(context, Manifest.permission.READ_EXTERNAL_STORAGE)
    }

    fun fullAccess(context: Context): Boolean = if (Build.VERSION.SDK_INT >= 33) {
        granted(context, Manifest.permission.READ_MEDIA_IMAGES) &&
            granted(context, Manifest.permission.READ_MEDIA_VIDEO)
    } else {
        granted(context, Manifest.permission.READ_EXTERNAL_STORAGE)
    }

    fun hasAccess(context: Context): Boolean = hasImageAccess(context) || hasVideoAccess(context)

    private fun granted(context: Context, permission: String) =
        ContextCompat.checkSelfPermission(context, permission) == PackageManager.PERMISSION_GRANTED

    suspend fun album(context: Context, uri: Uri): LocalAlbum = withContext(Dispatchers.IO) {
        val document = DocumentsContract.buildDocumentUriUsingTree(uri, DocumentsContract.getTreeDocumentId(uri))
        val name = context.contentResolver.query(document, arrayOf(DocumentsContract.Document.COLUMN_DISPLAY_NAME), null, null, null)
            ?.use { if (it.moveToFirst()) it.getString(0) else null } ?: "自定义目录"
        LocalAlbum(uri.toString(), name)
    }

    suspend fun load(context: Context, id: String): List<LocalPhoto> = withContext(Dispatchers.IO) {
        val photos = if (id == "photos" || id == "screenshots") mediaStore(context, id == "screenshots")
            else documents(context, Uri.parse(id))
        photos.sortedWith(compareByDescending<LocalPhoto> { it.takenAt }.thenBy { it.uri.toString() })
    }

    private suspend fun mediaStore(context: Context, screenshots: Boolean): List<LocalPhoto> {
        if (!hasAccess(context)) return emptyList()
        val result = ArrayList<LocalPhoto>()
        val relativePaths = Build.VERSION.SDK_INT >= 29
        val legacyCameraDirs = if (!relativePaths && !screenshots) legacyCameraDirectories(context) else emptyList()

        if (hasImageAccess(context)) {
            queryMediaStoreCollection(
                context = context,
                collection = MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                isVideo = false,
                screenshots = screenshots,
                relativePaths = relativePaths,
                legacyCameraDirs = legacyCameraDirs,
                out = result,
            )
        }
        if (hasVideoAccess(context)) {
            queryMediaStoreCollection(
                context = context,
                collection = MediaStore.Video.Media.EXTERNAL_CONTENT_URI,
                isVideo = true,
                screenshots = screenshots,
                relativePaths = relativePaths,
                legacyCameraDirs = legacyCameraDirs,
                out = result,
            )
        }
        return result
    }

    private suspend fun queryMediaStoreCollection(
        context: Context,
        collection: Uri,
        isVideo: Boolean,
        screenshots: Boolean,
        relativePaths: Boolean,
        legacyCameraDirs: List<String>,
        out: MutableList<LocalPhoto>,
    ) {
        @Suppress("DEPRECATION")
        val pathColumn = if (relativePaths) MediaStore.MediaColumns.RELATIVE_PATH else MediaStore.MediaColumns.DATA
        val projection = mutableListOf(
            MediaStore.MediaColumns._ID,
            MediaStore.MediaColumns.DISPLAY_NAME,
            MediaStore.MediaColumns.DATE_TAKEN,
            MediaStore.MediaColumns.DATE_ADDED,
            MediaStore.MediaColumns.DATE_MODIFIED,
            MediaStore.MediaColumns.BUCKET_DISPLAY_NAME,
            pathColumn,
        )
        val volumeIndex = if (Build.VERSION.SDK_INT >= 29) {
            projection += MediaStore.MediaColumns.VOLUME_NAME
            projection.lastIndex
        } else -1
        val durationIndex = if (isVideo) {
            projection += MediaStore.Video.Media.DURATION
            projection.lastIndex
        } else -1

        val (selection, selectionArgs) = if (relativePaths) {
            if (!screenshots) {
                "${MediaStore.MediaColumns.IS_PENDING}=0 AND (${MediaStore.MediaColumns.RELATIVE_PATH}=? OR ${MediaStore.MediaColumns.RELATIVE_PATH}=?)" to
                    arrayOf("$CAMERA_DIRECTORY/", CAMERA_DIRECTORY)
            } else {
                "${MediaStore.MediaColumns.IS_PENDING}=0 AND (" +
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
            null to null
        }

        context.contentResolver.query(collection, projection.toTypedArray(), selection, selectionArgs, null)?.use { cursor ->
            while (cursor.moveToNext()) {
                currentCoroutineContext().ensureActive()
                val path = cursor.getString(6).orEmpty().replace('\\', '/')
                val bucket = cursor.getString(5).orEmpty()
                val matchesAlbum = when {
                    screenshots -> (path.split('/') + bucket).any {
                        it.equals("Screenshots", true) || it.equals("Screenshot", true) ||
                            it == "截图" || it == "截屏" || it == "录屏" ||
                            it.equals("ScreenRecordings", true) || it.equals("ScreenRecorder", true)
                    }
                    relativePaths -> path.trimEnd('/').equals(CAMERA_DIRECTORY, ignoreCase = true)
                    else -> isLegacyCameraFile(path, legacyCameraDirs)
                }
                if (!matchesAlbum) continue
                val time = cursor.getLong(2).takeIf { it > 0 }
                    ?: (cursor.getLong(4).takeIf { it > 0 } ?: cursor.getLong(3)) * 1000
                val volume = if (volumeIndex >= 0) cursor.getString(volumeIndex) else null
                val source = if (volume.isNullOrBlank()) {
                    collection
                } else if (isVideo) {
                    MediaStore.Video.Media.getContentUri(volume)
                } else {
                    MediaStore.Images.Media.getContentUri(volume)
                }
                val duration = if (durationIndex >= 0 && !cursor.isNull(durationIndex)) cursor.getLong(durationIndex).coerceAtLeast(0L) else 0L
                out += LocalPhoto(
                    uri = ContentUris.withAppendedId(source, cursor.getLong(0)),
                    name = cursor.getString(1).orEmpty(),
                    takenAt = time,
                    isVideo = isVideo,
                    durationMs = duration,
                )
            }
        }
    }

    private fun legacyCameraDirectories(context: Context): List<String> {
        // Android 8–9 expose absolute MediaStore paths. Use the roots of the actual storage volumes.
        val appDirectorySuffix = "/Android/data/${context.packageName}/files"
        return context.getExternalFilesDirs(null).mapNotNull { directory ->
            val path = directory?.path ?: return@mapNotNull null
            if (!path.endsWith(appDirectorySuffix)) return@mapNotNull null
            val cameraDirectory = "${path.removeSuffix(appDirectorySuffix)}/$CAMERA_DIRECTORY"
            canonicalPath(cameraDirectory) ?: cameraDirectory
        }
    }

    private fun isLegacyCameraFile(path: String, cameraDirs: List<String>): Boolean {
        val parent = path.substringBeforeLast('/', "")
        if (!parent.endsWith("/$CAMERA_DIRECTORY", ignoreCase = true)) return false
        if (cameraDirs.any { it.equals(parent, ignoreCase = true) }) return true
        val resolved = canonicalPath(parent) ?: return false // An alias such as /sdcard may point to a volume root.
        return cameraDirs.any { it.equals(resolved, ignoreCase = true) }
    }

    private fun canonicalPath(path: String): String? = try {
        File(path).canonicalPath
    } catch (_: IOException) {
        null
    }

    private suspend fun documents(context: Context, tree: Uri): List<LocalPhoto> {
        val result = ArrayList<LocalPhoto>()
        val pending = ArrayDeque<String>()
        val visited = HashSet<String>()
        pending.add(DocumentsContract.getTreeDocumentId(tree))
        while (pending.isNotEmpty()) {
            currentCoroutineContext().ensureActive()
            val parent = pending.removeFirst()
            if (!visited.add(parent)) continue
            val children = DocumentsContract.buildChildDocumentsUriUsingTree(tree, parent)
            context.contentResolver.query(children, arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                DocumentsContract.Document.COLUMN_DISPLAY_NAME, DocumentsContract.Document.COLUMN_MIME_TYPE,
                DocumentsContract.Document.COLUMN_LAST_MODIFIED), null, null, null)?.use { cursor ->
                while (cursor.moveToNext()) {
                    currentCoroutineContext().ensureActive()
                    val id = cursor.getString(0)
                    val mime = cursor.getString(2).orEmpty()
                    if (mime == DocumentsContract.Document.MIME_TYPE_DIR) pending.add(id)
                    else if (mime.startsWith("image/") || mime.startsWith("video/")) {
                        result += LocalPhoto(
                            uri = DocumentsContract.buildDocumentUriUsingTree(tree, id),
                            name = cursor.getString(1).orEmpty(),
                            takenAt = cursor.getLong(3),
                            isVideo = mime.startsWith("video/"),
                        )
                    }
                }
            } ?: error("目录无法读取，请重新添加目录以授权。")
        }
        return result
    }
}
