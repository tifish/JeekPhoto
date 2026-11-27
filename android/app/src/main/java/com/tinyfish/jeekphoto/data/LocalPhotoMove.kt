package com.tinyfish.jeekphoto.data

import android.Manifest
import android.content.ContentResolver
import android.content.Context
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.MediaStore
import androidx.core.content.ContextCompat
import androidx.exifinterface.media.ExifInterface
import com.tinyfish.jeekphoto.api.infrastructure.Serializer
import com.tinyfish.jeekphoto.api.models.ImportFinishRequest
import com.tinyfish.jeekphoto.api.models.ImportPhotoResponse
import com.tinyfish.jeekphoto.api.models.ImportPhotoStatus
import com.tinyfish.jeekphoto.net.ServerConnection
import java.io.IOException
import java.io.InputStream
import java.security.MessageDigest
import java.time.LocalDate
import java.util.Locale
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.MediaType
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.Request
import okhttp3.RequestBody
import okio.BufferedSink

internal data class MoveFolderDefaults(
    val year: String,
    val datePrefix: String,
    val daySummary: String,
)

internal data class PhotoLocationSample(
    val coordinates: PhotoCoordinates?,
    val permissionNeeded: Boolean,
)

internal data class MoveUploadFailure(val photo: LocalPhoto, val reason: String)

internal data class MoveUploadResult(
    val uploaded: List<LocalPhoto>,
    val savedCount: Int,
    val duplicateCount: Int,
    val renamedCount: Int,
    val failed: List<MoveUploadFailure>,
    val targetPath: String,
)

private val invalidPathChars = setOf('/', '\\', ':', '*', '?', '"', '<', '>', '|')
private val reservedWindowsNames = setOf(
    "CON", "PRN", "AUX", "NUL",
    "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
    "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
)
private val supportedPhotoExtensions = setOf(
    "jpg", "jpeg", "png", "gif", "bmp", "webp", "heic", "heif", "pef", "arw", "cr2", "dng", "nef",
    "mp4", "m4v", "mov", "avi", "m2ts", "mts", "mpg", "mpeg", "mkv", "webm", "3gp",
)

/** Derives the default PC Year directory and MMDD date prefix from the photos being moved. */
internal fun defaultsForMove(photos: List<LocalPhoto>, today: LocalDate = LocalDate.now()): MoveFolderDefaults =
    defaultsForDays(photos.map { it.day }, today)

internal fun defaultsForDays(days: List<String>, today: LocalDate = LocalDate.now()): MoveFolderDefaults {
    val dates = days.mapNotNull { runCatching { LocalDate.parse(it) }.getOrNull() }.distinct().sorted()
    if (dates.isEmpty()) {
        return MoveFolderDefaults(
            year = "%04d".format(Locale.ROOT, today.year),
            datePrefix = "",
            daySummary = "日期未知",
        )
    }
    val first = dates.first()
    val last = dates.last()
    val year = "%04d".format(Locale.ROOT, last.year)
    if (first == last) {
        val mmdd = "%02d%02d".format(Locale.ROOT, first.monthValue, first.dayOfMonth)
        return MoveFolderDefaults(year, mmdd, "${first.year}年${first.monthValue}月${first.dayOfMonth}日")
    }
    if (first.year == last.year) {
        val prefix = "%02d%02d~%02d%02d".format(
            Locale.ROOT,
            first.monthValue, first.dayOfMonth,
            last.monthValue, last.dayOfMonth,
        )
        val summary = "${first.year}年${first.monthValue}月${first.dayOfMonth}日 ~ ${last.monthValue}月${last.dayOfMonth}日"
        return MoveFolderDefaults(year, prefix, summary)
    }
    val mmdd = "%02d%02d".format(Locale.ROOT, last.monthValue, last.dayOfMonth)
    val summary = "${first.year}年${first.monthValue}月${first.dayOfMonth}日 ~ ${last.year}年${last.monthValue}月${last.dayOfMonth}日"
    return MoveFolderDefaults(year, mmdd, summary)
}

internal fun sanitizeFolderPart(raw: String): String =
    raw.trim()
        .map { if (it in invalidPathChars || it.code < 0x20) ' ' else it }
        .joinToString("")
        .replace(Regex("\\s+"), " ")
        .trim(' ', '.')

/** Builds the PC folder name following `MMDD.地点.说明`. */
internal fun buildMoveFolderName(datePrefix: String, location: String, note: String): String =
    listOf(sanitizeFolderPart(datePrefix), sanitizeFolderPart(location), sanitizeFolderPart(note))
        .filter { it.isNotEmpty() }
        .joinToString(".")

/**
 * Picks the existing PC folder to auto-select when moving photos for [datePrefix].
 * - Unknown / empty date prefix: never auto-select.
 * - Multi-day range (`MMDD~MMDD`): auto-select only an existing folder starting with that exact range.
 * - Single-day (`MMDD`): prefer a non-range folder over a range folder (`MMDD~...`).
 */
internal fun selectAutoExistingFolder(datePrefix: String, existingFolders: List<String>): String? {
    val trimmedPrefix = datePrefix.trim()
    if (trimmedPrefix.length < 4 || !trimmedPrefix.take(4).all(Char::isDigit) || existingFolders.isEmpty()) {
        return null
    }
    if ('~' in trimmedPrefix) {
        return existingFolders.firstOrNull { folder ->
            folder.startsWith(trimmedPrefix, ignoreCase = true) &&
                (folder.length == trimmedPrefix.length || !folder[trimmedPrefix.length].isDigit())
        }
    }
    val rangeStart = "$trimmedPrefix~"
    return existingFolders.firstOrNull { !it.startsWith(rangeStart, ignoreCase = true) }
        ?: existingFolders.firstOrNull()
}

/** Pure form state for the Move-to-PC dialog so auto-selection and manual edits stay deterministic. */
internal data class MoveFolderFormState(
    val datePrefix: String,
    val year: String,
    val location: String = "",
    val note: String = "",
    val folderName: String = buildMoveFolderName(datePrefix, "", ""),
    val locationEdited: Boolean = false,
    val noteEdited: Boolean = false,
    val folderEdited: Boolean = false,
    val existingFolders: List<String> = emptyList(),
    val autoSelectedFolder: String? = null,
) {
    val trimmedYear: String get() = year.trim()
    val trimmedFolder: String get() = folderName.trim()
    val matchesExisting: Boolean
        get() = existingFolders.any { it.equals(trimmedFolder, ignoreCase = true) }

    fun onDetectedPlace(shortPlace: String): MoveFolderFormState {
        if (locationEdited) return this
        val nextFolder = if (!folderEdited && autoSelectedFolder == null) {
            buildMoveFolderName(datePrefix, shortPlace, note)
        } else {
            folderName
        }
        return copy(location = shortPlace, folderName = nextFolder)
    }

    fun onExistingFoldersLoaded(folders: List<String>): MoveFolderFormState {
        if (!locationEdited && !noteEdited && !folderEdited) {
            val preferred = selectAutoExistingFolder(datePrefix, folders)
            return copy(
                existingFolders = folders,
                autoSelectedFolder = preferred,
                folderName = preferred ?: buildMoveFolderName(datePrefix, location, note),
            )
        }
        val keptAuto = autoSelectedFolder?.takeIf { auto ->
            folders.any { it.equals(auto, ignoreCase = true) }
        }
        return copy(existingFolders = folders, autoSelectedFolder = keptAuto)
    }

    fun onLocationChanged(value: String): MoveFolderFormState = copy(
        location = value,
        locationEdited = true,
        autoSelectedFolder = null,
        folderName = buildMoveFolderName(datePrefix, value, note),
    )

    fun onNoteChanged(value: String): MoveFolderFormState = copy(
        note = value,
        noteEdited = true,
        autoSelectedFolder = null,
        folderName = buildMoveFolderName(datePrefix, location, value),
    )

    fun onYearChanged(value: String): MoveFolderFormState =
        if (value.length <= 4) copy(year = value) else this

    fun onFolderNameChanged(value: String): MoveFolderFormState = copy(
        folderName = value,
        folderEdited = true,
        autoSelectedFolder = null,
    )

    fun onExistingFolderClicked(existing: String): MoveFolderFormState = copy(
        folderName = existing,
        folderEdited = true,
        autoSelectedFolder = autoSelectedFolder?.takeIf { it.equals(existing, ignoreCase = true) },
    )
}

internal fun validateMoveYear(year: String): String? {
    val trimmed = year.trim()
    val parsed = trimmed.toIntOrNull()
    if (trimmed.length != 4 || parsed == null || parsed !in 1900..2100) {
        return "年份需为 1900–2100 的四位数字"
    }
    return null
}

internal fun validateMoveFolderName(folderName: String): String? {
    val trimmed = folderName.trim()
    if (trimmed.isEmpty()) return "请输入目录名"
    if (trimmed.length > 120) return "目录名不能超过 120 个字符"
    if (trimmed == "." || trimmed == "..") return "目录名无效"
    if (trimmed.startsWith('.') || trimmed.startsWith('$') || trimmed.startsWith('@') ||
        trimmed.equals("System Volume Information", ignoreCase = true)
    ) {
        return "目录名不能以 .、\$、@ 开头"
    }
    if (trimmed.endsWith('.') || trimmed.endsWith(' ')) return "目录名不能以点或空格结尾"
    if (trimmed.any { it in invalidPathChars || it.code < 0x20 }) return "目录名不能包含 / \\ : * ? \" < > |"
    val base = trimmed.substringBefore('.').uppercase(Locale.ROOT)
    if (base in reservedWindowsNames) return "目录名不能使用系统保留名称"
    return null
}

internal fun normalizeUploadFileName(rawName: String, mimeType: String?): String {
    val cleaned = rawName.trim()
        .map { if (it in invalidPathChars || it.code < 0x20) '_' else it }
        .joinToString("")
        .trimStart('.')
        .trimEnd(' ', '.')
    val dot = cleaned.lastIndexOf('.')
    val ext = if (dot > 0) cleaned.substring(dot + 1).lowercase(Locale.ROOT) else ""
    if (cleaned.isNotEmpty() && ext in supportedPhotoExtensions &&
        !cleaned.startsWith("~syncthing~", ignoreCase = true)
    ) {
        return cleaned
    }
    val inferredExt = when (mimeType?.lowercase(Locale.ROOT)) {
        "image/png" -> "png"
        "image/webp" -> "webp"
        "image/gif" -> "gif"
        "image/bmp" -> "bmp"
        "image/heic" -> "heic"
        "image/heif" -> "heif"
        "image/x-adobe-dng" -> "dng"
        "video/mp4" -> "mp4"
        "video/quicktime" -> "mov"
        "video/3gpp" -> "3gp"
        "video/x-matroska" -> "mkv"
        "video/webm" -> "webm"
        "video/x-msvideo" -> "avi"
        "video/mpeg" -> "mpg"
        "video/mp2t" -> "mts"
        else -> if (mimeType?.startsWith("video/", ignoreCase = true) == true) "mp4" else "jpg"
    }
    val stem = (if (dot > 0) cleaned.substring(0, dot) else cleaned)
        .removePrefix("~syncthing~")
        .trim(' ', '.')
        .ifEmpty { if (mimeType?.startsWith("video/", ignoreCase = true) == true) "video" else "photo" }
    return "$stem.$inferredExt"
}

internal fun needsMediaLocationPermission(context: Context, photos: List<LocalPhoto>): Boolean {
    if (Build.VERSION.SDK_INT < 29) return false
    if (photos.none { it.uri.authority == MediaStore.AUTHORITY }) return false
    return ContextCompat.checkSelfPermission(context, Manifest.permission.ACCESS_MEDIA_LOCATION) != PackageManager.PERMISSION_GRANTED
}

/** Samples photos across the batch to find GPS coordinates for auto-filling the folder location. */
internal suspend fun samplePhotoCoordinates(context: Context, photos: List<LocalPhoto>): PhotoLocationSample = withContext(Dispatchers.IO) {
    val permissionNeeded = needsMediaLocationPermission(context, photos)
    val resolver = context.contentResolver
    val candidates = selectSampleIndices(photos.size, maxSamples = 16).map { photos[it] }
    for (photo in candidates) {
        currentCoroutineContext().ensureActive()
        val coords = if (photo.isVideo) {
            readVideoMetadata(context, photo.uri, useOriginal = !permissionNeeded)?.coordinates
        } else {
            readPhotoCoordinates(resolver, photo.uri, useOriginal = !permissionNeeded)
        }
        if (coords != null) {
            return@withContext PhotoLocationSample(coords, permissionNeeded = false)
        }
    }
    PhotoLocationSample(coordinates = null, permissionNeeded = permissionNeeded)
}

private fun selectSampleIndices(total: Int, maxSamples: Int): List<Int> {
    if (total <= maxSamples) return (0 until total).toList()
    return (0 until maxSamples).map { i -> ((i.toLong() * (total - 1)) / (maxSamples - 1)).toInt() }.distinct()
}

private fun readPhotoCoordinates(resolver: ContentResolver, uri: Uri, useOriginal: Boolean): PhotoCoordinates? = try {
    val exif = openOriginalInputStream(resolver, uri, useOriginal)?.use(::ExifInterface)
    exif?.latLong?.let { PhotoCoordinates.from(it.getOrNull(0), it.getOrNull(1)) }
} catch (_: Exception) {
    null
}

private fun openOriginalInputStream(resolver: ContentResolver, uri: Uri, useOriginal: Boolean): InputStream? {
    if (useOriginal && Build.VERSION.SDK_INT >= 29 && uri.authority == MediaStore.AUTHORITY) {
        try {
            resolver.openInputStream(MediaStore.setRequireOriginal(uri))?.let { return it }
        } catch (_: SecurityException) {
            // Fall back to regular MediaStore stream when original access is unavailable.
        } catch (_: UnsupportedOperationException) {
            // Some providers do not support requireOriginal.
        }
    }
    return resolver.openInputStream(uri)
}

/**
 * Streams each selected photo to the PC server with SHA-256 verification and reconciles the
 * destination folder once at the end. Does not delete any local files; the caller deletes only
 * after verifying the batch succeeded.
 */
internal suspend fun uploadPhotosToPc(
    context: Context,
    connection: ServerConnection,
    photos: List<LocalPhoto>,
    year: String,
    folderName: String,
    onProgress: (done: Int, total: Int, currentName: String) -> Unit,
): MoveUploadResult {
    val validYear = year.trim()
    val validFolder = folderName.trim()
    val targetPath = "$validYear/$validFolder"
    val resolver = context.contentResolver
    val useOriginal = !needsMediaLocationPermission(context, photos)
    val uploaded = mutableListOf<LocalPhoto>()
    val failed = mutableListOf<MoveUploadFailure>()
    var savedCount = 0
    var duplicateCount = 0
    var renamedCount = 0

    for ((index, photo) in photos.withIndex()) {
        currentCoroutineContext().ensureActive()
        onProgress(index, photos.size, photo.name)
        try {
            val response = withContext(Dispatchers.IO) {
                uploadSinglePhoto(resolver, connection, photo, validYear, validFolder, useOriginal)
            }
            uploaded += photo
            when (response.status) {
                ImportPhotoStatus.SAVED -> savedCount++
                ImportPhotoStatus.DUPLICATE -> duplicateCount++
                ImportPhotoStatus.RENAMED -> renamedCount++
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            failed += MoveUploadFailure(photo, e.message?.takeIf { it.isNotBlank() } ?: "上传失败")
        }
    }
    onProgress(photos.size, photos.size, "")

    if (uploaded.isNotEmpty()) {
        runCatching {
            connection.imports.finishImport(ImportFinishRequest(year = validYear, folderName = validFolder))
        }
    }

    return MoveUploadResult(uploaded, savedCount, duplicateCount, renamedCount, failed, targetPath)
}

internal fun uploadSinglePhoto(
    resolver: ContentResolver,
    connection: ServerConnection,
    photo: LocalPhoto,
    year: String,
    folderName: String,
    useOriginal: Boolean,
): ImportPhotoResponse {
    val mimeType = runCatching { resolver.getType(photo.uri) }.getOrNull()
    val fileName = normalizeUploadFileName(photo.name, mimeType)

    // Pass 1: stream once to compute exact byte length and SHA-256 without buffering in memory.
    val digest = MessageDigest.getInstance("SHA-256")
    var byteLength = 0L
    openOriginalInputStream(resolver, photo.uri, useOriginal)?.use { input ->
        val buffer = ByteArray(64 * 1024)
        while (true) {
            val read = input.read(buffer)
            if (read < 0) break
            digest.update(buffer, 0, read)
            byteLength += read
        }
    } ?: throw IOException("无法读取本地文件")
    if (byteLength <= 0L) throw IOException("本地文件为空")
    val sha256 = digest.digest().joinToString("") { "%02X".format(it) }

    // Pass 2: stream the same content directly into OkHttp.
    val urlBuilder = "${ServerConnection.BASE_URL}api/v1/imports/photo".toHttpUrl().newBuilder()
        .addQueryParameter("year", year)
        .addQueryParameter("folderName", folderName)
        .addQueryParameter("fileName", fileName)
        .addQueryParameter("sha256", sha256)
    if (photo.takenAt > 0L) {
        urlBuilder.addQueryParameter("lastModifiedMs", photo.takenAt.toString())
    }

    val mediaType = (mimeType?.takeIf { it.isNotBlank() } ?: "application/octet-stream").toMediaType()
    val body = object : RequestBody() {
        override fun contentType(): MediaType = mediaType
        override fun contentLength(): Long = byteLength
        override fun writeTo(sink: BufferedSink) {
            openOriginalInputStream(resolver, photo.uri, useOriginal)?.use { input ->
                val buffer = ByteArray(64 * 1024)
                while (true) {
                    val read = input.read(buffer)
                    if (read < 0) break
                    sink.write(buffer, 0, read)
                }
            } ?: throw IOException("无法读取本地文件")
        }
    }

    val request = Request.Builder()
        .url(urlBuilder.build())
        .post(body)
        .build()

    connection.uploadClient.newCall(request).execute().use { response ->
        val text = response.body.string()
        if (!response.isSuccessful) {
            val detail = extractProblemDetail(text)
            throw IOException(detail ?: "服务器返回 HTTP ${response.code}")
        }
        val parsed = Serializer.kotlinxSerializationJson.decodeFromString(ImportPhotoResponse.serializer(), text)
        if (!parsed.sha256.equals(sha256, ignoreCase = true)) {
            throw IOException("服务器返回的校验值不匹配")
        }
        return parsed
    }
}

private fun extractProblemDetail(body: String): String? {
    if (body.isBlank()) return null
    return runCatching {
        val json = Serializer.kotlinxSerializationJson.parseToJsonElement(body) as? kotlinx.serialization.json.JsonObject
        json?.get("detail")?.let { (it as? kotlinx.serialization.json.JsonPrimitive)?.content }
            ?.takeIf { it.isNotBlank() }
    }.getOrNull()
}
