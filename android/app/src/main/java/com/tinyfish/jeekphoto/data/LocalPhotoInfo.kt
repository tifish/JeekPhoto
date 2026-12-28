package com.tinyfish.jeekphoto.data

import android.Manifest
import android.content.ContentResolver
import android.content.Context
import android.content.pm.PackageManager
import android.database.Cursor
import android.graphics.BitmapFactory
import android.media.MediaMetadataRetriever
import android.net.Uri
import android.os.Build
import android.provider.DocumentsContract
import android.provider.MediaStore
import android.provider.OpenableColumns
import androidx.core.content.ContextCompat
import androidx.exifinterface.media.ExifInterface
import java.io.IOException
import java.math.BigDecimal
import java.math.RoundingMode
import java.time.Instant
import java.time.LocalDateTime
import java.time.ZoneId
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.time.format.DateTimeParseException
import java.time.format.ResolverStyle
import java.util.Locale
import kotlin.math.abs
import kotlin.math.roundToLong
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

internal data class LocalPhotoInfo(
    val date: LocalDateTime?,
    val dateLabel: String,
    val width: Int?,
    val height: Int?,
    val sizeBytes: Long?,
    val path: String?,
    val camera: String?,
    val lens: String?,
    val exposure: String?,
    val coordinates: PhotoCoordinates?,
    val locationPermissionNeeded: Boolean,
    val durationMs: Long? = null,
)

/** Only the photo or video in the open information panel is inspected, using the existing URI grant. */
internal suspend fun readLocalPhotoInfo(context: Context, photo: LocalPhoto): LocalPhotoInfo = withContext(Dispatchers.IO) {
    val resolver = context.contentResolver
    val inMediaStore = photo.uri.authority == MediaStore.AUTHORITY
    val indexed = if (inMediaStore) readIndexedInfo(resolver, photo) else null
    val locationPermissionNeeded = inMediaStore && Build.VERSION.SDK_INT >= 29 &&
        ContextCompat.checkSelfPermission(context, Manifest.permission.ACCESS_MEDIA_LOCATION) != PackageManager.PERMISSION_GRANTED
    val size = indexed?.sizeBytes ?: readOrNull {
        resolver.query(photo.uri, arrayOf(OpenableColumns.SIZE), null, null, null)?.use { cursor ->
            if (cursor.moveToFirst()) cursor.number(OpenableColumns.SIZE)?.takeIf { it >= 0 } else null
        }
    }

    if (photo.isVideo) {
        val videoMeta = readVideoMetadata(context, photo.uri, useOriginal = !locationPermissionNeeded)
        val taken = videoMeta?.date ?: indexed?.takenAt?.toLocalTime()
        val (dateLabel, date) = when {
            taken != null -> "拍摄时间" to taken
            indexed?.modifiedAt != null -> "修改时间" to indexed.modifiedAt.toLocalTime()
            indexed?.addedAt != null -> "添加时间" to indexed.addedAt.toLocalTime()
            !inMediaStore -> "修改时间" to photo.takenAt.toLocalTime()
            else -> "视频时间" to photo.takenAt.toLocalTime()
        }
        val duration = indexed?.durationMs?.takeIf { it > 0 }
            ?: videoMeta?.durationMs?.takeIf { it > 0 }
            ?: photo.durationMs.takeIf { it > 0 }
        val coordinates = videoMeta?.coordinates
        return@withContext LocalPhotoInfo(
            date = date,
            dateLabel = dateLabel,
            width = videoMeta?.width ?: indexed?.width,
            height = videoMeta?.height ?: indexed?.height,
            sizeBytes = size,
            path = indexed?.path ?: storageDocumentPath(photo.uri),
            camera = null,
            lens = null,
            exposure = null,
            coordinates = coordinates,
            locationPermissionNeeded = locationPermissionNeeded && coordinates == null,
            durationMs = duration,
        )
    }

    val originalExif = if (inMediaStore && Build.VERSION.SDK_INT >= 29 && !locationPermissionNeeded) {
        readOrNull { resolver.openInputStream(MediaStore.setRequireOriginal(photo.uri))?.use(::ExifInterface) }
    } else null
    val exif = originalExif ?: readOrNull { resolver.openInputStream(photo.uri)?.use(::ExifInterface) }
    val bounds = if (indexed?.width == null || indexed.height == null) {
        readOrNull {
            resolver.openInputStream(photo.uri)?.use { input ->
                BitmapFactory.Options().apply {
                    inJustDecodeBounds = true
                    BitmapFactory.decodeStream(input, null, this)
                }
            }
        }
    } else null

    val original = parseExifDate(exif.text(ExifInterface.TAG_DATETIME_ORIGINAL))
    val taken = original ?: indexed?.takenAt?.toLocalTime()
    val (dateLabel, date) = when {
        taken != null -> "拍摄时间" to taken
        indexed?.modifiedAt != null -> "修改时间" to indexed.modifiedAt.toLocalTime()
        indexed?.addedAt != null -> "添加时间" to indexed.addedAt.toLocalTime()
        !inMediaStore -> "修改时间" to photo.takenAt.toLocalTime()
        else -> "照片时间" to photo.takenAt.toLocalTime()
    }
    val make = exif.text(ExifInterface.TAG_MAKE)
    val model = exif.text(ExifInterface.TAG_MODEL)
    val camera = if (make != null && model?.startsWith(make, ignoreCase = true) == true) model
        else listOfNotNull(make, model).joinToString(" ").ifBlank { null }
    val exposure = listOfNotNull(
        exif.positive(ExifInterface.TAG_FOCAL_LENGTH)?.let { "${it.compact()} mm" },
        exif.positive(ExifInterface.TAG_F_NUMBER)?.let { "f/${it.compact()}" },
        exif.positive(ExifInterface.TAG_EXPOSURE_TIME)?.let(::shutterSpeed),
        exif.positive(ExifInterface.TAG_PHOTOGRAPHIC_SENSITIVITY)?.let { "ISO ${it.compact()}" },
    ).joinToString("  ").ifBlank { null }
    val coordinates = readOrNull { exif?.latLong }?.let { PhotoCoordinates.from(it.getOrNull(0), it.getOrNull(1)) }

    LocalPhotoInfo(
        date, dateLabel,
        indexed?.width ?: bounds?.outWidth?.takeIf { it > 0 },
        indexed?.height ?: bounds?.outHeight?.takeIf { it > 0 },
        size, indexed?.path ?: storageDocumentPath(photo.uri),
        camera, exif.text(ExifInterface.TAG_LENS_MODEL), exposure,
        coordinates, locationPermissionNeeded && coordinates == null,
    )
}

internal data class LocalVideoMetadata(
    val width: Int?,
    val height: Int?,
    val durationMs: Long?,
    val date: LocalDateTime?,
    val coordinates: PhotoCoordinates?,
)

internal fun readVideoMetadata(context: Context, uri: Uri, useOriginal: Boolean): LocalVideoMetadata? {
    val retriever = MediaMetadataRetriever()
    return try {
        val targetUri = if (useOriginal && Build.VERSION.SDK_INT >= 29 && uri.authority == MediaStore.AUTHORITY) {
            runCatching { MediaStore.setRequireOriginal(uri) }.getOrDefault(uri)
        } else uri
        try {
            retriever.setDataSource(context, targetUri)
        } catch (_: Exception) {
            if (targetUri != uri) retriever.setDataSource(context, uri) else throw IOException("Cannot open video")
        }
        val rawW = retriever.extractMetadata(MediaMetadataRetriever.METADATA_KEY_VIDEO_WIDTH)?.toIntOrNull()?.takeIf { it > 0 }
        val rawH = retriever.extractMetadata(MediaMetadataRetriever.METADATA_KEY_VIDEO_HEIGHT)?.toIntOrNull()?.takeIf { it > 0 }
        val rot = retriever.extractMetadata(MediaMetadataRetriever.METADATA_KEY_VIDEO_ROTATION)?.toIntOrNull() ?: 0
        val swapped = rot == 90 || rot == 270
        val width = if (swapped) rawH else rawW
        val height = if (swapped) rawW else rawH
        val durationMs = retriever.extractMetadata(MediaMetadataRetriever.METADATA_KEY_DURATION)?.toLongOrNull()?.takeIf { it > 0 }
        val date = parseVideoDate(retriever.extractMetadata(MediaMetadataRetriever.METADATA_KEY_DATE))
        val coordinates = parseIso6709Coordinates(retriever.extractMetadata(MediaMetadataRetriever.METADATA_KEY_LOCATION))
        LocalVideoMetadata(width, height, durationMs, date, coordinates)
    } catch (_: Exception) {
        null
    } finally {
        try { retriever.release() } catch (_: Throwable) {}
    }
}

private val iso6709Regex = Regex("""^([+-]\d+(?:\.\d+)?)([+-]\d+(?:\.\d+)?)""")

/** Parses ISO 6709 coordinates stored in MP4/MOV metadata (e.g. "+30.6586+104.0648/"). */
internal fun parseIso6709Coordinates(raw: String?): PhotoCoordinates? {
    val trimmed = raw?.trim() ?: return null
    val match = iso6709Regex.find(trimmed) ?: return null
    val lat = match.groupValues[1].toDoubleOrNull()
    val lon = match.groupValues[2].toDoubleOrNull()
    return PhotoCoordinates.from(lat, lon)
}

private val videoDateFormat = DateTimeFormatter.ofPattern("uuuuMMdd'T'HHmmss", Locale.ROOT)

private fun parseVideoDate(raw: String?): LocalDateTime? {
    val cleaned = raw?.trim()?.substringBefore('.')?.removeSuffix("Z") ?: return null
    if (cleaned.length < 15) return null
    return try {
        val utc = LocalDateTime.parse(cleaned.substring(0, 15), videoDateFormat)
        if (utc.year < 1970) return null
        utc.atOffset(ZoneOffset.UTC).atZoneSameInstant(ZoneId.systemDefault()).toLocalDateTime()
    } catch (_: DateTimeParseException) {
        null
    }
}

private data class IndexedPhotoInfo(
    val takenAt: Long?,
    val modifiedAt: Long?,
    val addedAt: Long?,
    val width: Int?,
    val height: Int?,
    val sizeBytes: Long?,
    val path: String?,
    val durationMs: Long?,
)

private fun readIndexedInfo(resolver: ContentResolver, photo: LocalPhoto): IndexedPhotoInfo? = readOrNull {
    @Suppress("DEPRECATION")
    val pathColumn = if (Build.VERSION.SDK_INT >= 29) MediaStore.MediaColumns.RELATIVE_PATH else MediaStore.MediaColumns.DATA
    val projection = buildList {
        add(MediaStore.MediaColumns.DATE_TAKEN)
        add(MediaStore.MediaColumns.DATE_MODIFIED)
        add(MediaStore.MediaColumns.DATE_ADDED)
        add(MediaStore.MediaColumns.WIDTH)
        add(MediaStore.MediaColumns.HEIGHT)
        add(MediaStore.MediaColumns.SIZE)
        add(pathColumn)
        if (photo.isVideo) add(MediaStore.Video.Media.DURATION)
    }.toTypedArray()
    resolver.query(photo.uri, projection, null, null, null)?.use { cursor ->
        if (!cursor.moveToFirst()) return@use null
        val path = cursor.getString(cursor.getColumnIndexOrThrow(pathColumn))?.takeIf { it.isNotBlank() }
        IndexedPhotoInfo(
            cursor.number(MediaStore.MediaColumns.DATE_TAKEN)?.takeIf { it > 0 },
            cursor.number(MediaStore.MediaColumns.DATE_MODIFIED)?.takeIf { it > 0 }?.times(1000),
            cursor.number(MediaStore.MediaColumns.DATE_ADDED)?.takeIf { it > 0 }?.times(1000),
            cursor.number(MediaStore.MediaColumns.WIDTH)?.toInt()?.takeIf { it > 0 },
            cursor.number(MediaStore.MediaColumns.HEIGHT)?.toInt()?.takeIf { it > 0 },
            cursor.number(MediaStore.MediaColumns.SIZE)?.takeIf { it >= 0 },
            if (Build.VERSION.SDK_INT >= 29) path?.let { "${it.trimEnd('/')}/${photo.name}" } else path,
            if (photo.isVideo) cursor.number(MediaStore.Video.Media.DURATION)?.takeIf { it > 0 } else null,
        )
    }
}

private fun storageDocumentPath(uri: Uri): String? {
    if (uri.authority != "com.android.externalstorage.documents") return null
    val parts = readOrNull { DocumentsContract.getDocumentId(uri) }?.split(':', limit = 2) ?: return null
    if (parts.size != 2 || parts[1].isBlank()) return null
    val volume = if (parts[0] == "primary") "内部存储" else parts[0]
    return "$volume/${parts[1]}"
}

private fun Cursor.number(column: String): Long? {
    val index = getColumnIndex(column)
    return if (index < 0 || isNull(index)) null else getLong(index)
}

private inline fun <T> readOrNull(read: () -> T): T? = try {
    read()
} catch (_: IOException) {
    null
} catch (_: SecurityException) {
    null
} catch (_: IllegalArgumentException) {
    null
} catch (_: IllegalStateException) {
    null
}

private val exifDateFormat = DateTimeFormatter.ofPattern("uuuu-MM-dd HH:mm:ss", Locale.ROOT)
    .withResolverStyle(ResolverStyle.STRICT)

private fun parseExifDate(value: String?): LocalDateTime? {
    if (value == null || value.length != 19) return null
    return try {
        val normalized = value.substring(0, 10).replace(':', '-') + value.substring(10)
        LocalDateTime.parse(normalized, exifDateFormat).takeIf { it.year > 0 }
    } catch (_: DateTimeParseException) { null }
}

private fun Long.toLocalTime(): LocalDateTime? = takeIf { it > 0 }?.let {
    LocalDateTime.ofInstant(Instant.ofEpochMilli(it), ZoneId.systemDefault())
}

private fun ExifInterface?.text(tag: String) = this?.getAttribute(tag)?.trim()?.takeIf { it.isNotEmpty() }
private fun ExifInterface?.positive(tag: String) = this?.getAttributeDouble(tag, 0.0)?.takeIf { it.isFinite() && it > 0 }
private fun Double.compact(): String = BigDecimal.valueOf(this).setScale(6, RoundingMode.HALF_UP).stripTrailingZeros().toPlainString()

private fun shutterSpeed(seconds: Double): String {
    val denominator = (1 / seconds).roundToLong()
    if (denominator > 1 && abs(seconds * denominator - 1) <= 0.01) return "1/$denominator 秒"
    return "${seconds.compact()} 秒"
}
