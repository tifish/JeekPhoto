package com.tinyfish.jeekphoto.data

import android.Manifest
import android.content.ContentResolver
import android.content.Context
import android.content.pm.PackageManager
import android.database.Cursor
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Build
import android.provider.DocumentsContract
import android.provider.MediaStore
import android.provider.MediaStore.Images.Media
import android.provider.OpenableColumns
import androidx.core.content.ContextCompat
import androidx.exifinterface.media.ExifInterface
import java.io.IOException
import java.math.BigDecimal
import java.math.RoundingMode
import java.time.Instant
import java.time.LocalDateTime
import java.time.ZoneId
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
)

/** Only the photo in the open information panel is inspected, using the existing URI grant. */
internal suspend fun readLocalPhotoInfo(context: Context, photo: LocalPhoto): LocalPhotoInfo = withContext(Dispatchers.IO) {
    val resolver = context.contentResolver
    val inMediaStore = photo.uri.authority == MediaStore.AUTHORITY
    val indexed = if (inMediaStore) readIndexedInfo(resolver, photo) else null
    val locationPermissionNeeded = inMediaStore && Build.VERSION.SDK_INT >= 29 &&
        ContextCompat.checkSelfPermission(context, Manifest.permission.ACCESS_MEDIA_LOCATION) != PackageManager.PERMISSION_GRANTED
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
    val size = indexed?.sizeBytes ?: readOrNull {
        resolver.query(photo.uri, arrayOf(OpenableColumns.SIZE), null, null, null)?.use { cursor ->
            if (cursor.moveToFirst()) cursor.number(OpenableColumns.SIZE)?.takeIf { it >= 0 } else null
        }
    }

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

private data class IndexedPhotoInfo(
    val takenAt: Long?,
    val modifiedAt: Long?,
    val addedAt: Long?,
    val width: Int?,
    val height: Int?,
    val sizeBytes: Long?,
    val path: String?,
)

private fun readIndexedInfo(resolver: ContentResolver, photo: LocalPhoto): IndexedPhotoInfo? = readOrNull {
    @Suppress("DEPRECATION")
    val pathColumn = if (Build.VERSION.SDK_INT >= 29) Media.RELATIVE_PATH else Media.DATA
    val projection = arrayOf(Media.DATE_TAKEN, Media.DATE_MODIFIED, Media.DATE_ADDED, Media.WIDTH, Media.HEIGHT, Media.SIZE, pathColumn)
    resolver.query(photo.uri, projection, null, null, null)?.use { cursor ->
        if (!cursor.moveToFirst()) return@use null
        val path = cursor.getString(cursor.getColumnIndexOrThrow(pathColumn))?.takeIf { it.isNotBlank() }
        IndexedPhotoInfo(
            cursor.number(Media.DATE_TAKEN)?.takeIf { it > 0 },
            cursor.number(Media.DATE_MODIFIED)?.takeIf { it > 0 }?.times(1000),
            cursor.number(Media.DATE_ADDED)?.takeIf { it > 0 }?.times(1000),
            cursor.number(Media.WIDTH)?.toInt()?.takeIf { it > 0 },
            cursor.number(Media.HEIGHT)?.toInt()?.takeIf { it > 0 },
            cursor.number(Media.SIZE)?.takeIf { it >= 0 },
            if (Build.VERSION.SDK_INT >= 29) path?.let { "${it.trimEnd('/')}/${photo.name}" } else path,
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
