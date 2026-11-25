package com.tinyfish.jeekphoto.data

import android.Manifest
import android.app.Activity
import android.app.RecoverableSecurityException
import android.content.ClipData
import android.content.Context
import android.content.Intent
import android.content.IntentSender
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.DocumentsContract
import android.provider.MediaStore
import android.provider.Settings
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext

internal data class SettingsIntentSpec(val action: String, val dataUri: String? = null)

internal fun supportsSilentMediaDelete(): Boolean = Build.VERSION.SDK_INT >= Build.VERSION_CODES.R

internal fun canManageMedia(): Boolean =
    Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && Environment.isExternalStorageManager()

internal fun manageAllFilesSettingsSpecs(
    packageName: String,
    sdkInt: Int = Build.VERSION.SDK_INT,
): List<SettingsIntentSpec> = buildList {
    val packageUri = "package:$packageName"
    if (sdkInt >= Build.VERSION_CODES.R) {
        add(SettingsIntentSpec(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION, packageUri))
        add(SettingsIntentSpec(Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION))
    }
    add(SettingsIntentSpec(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, packageUri))
}

/**
 * Jumps directly to this app's "All files access" toggle page on Android 11+, falling back to the
 * general all-files list or App Info on OEM ROMs that omit the per-app settings intent.
 */
internal fun openManageAllFilesSettings(context: Context): Boolean {
    for (spec in manageAllFilesSettingsSpecs(context.packageName)) {
        val intent = Intent(spec.action).apply {
            spec.dataUri?.let { data = Uri.parse(it) }
            if (context !is Activity) addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        val launched = runCatching { context.startActivity(intent) }.isSuccess
        if (launched) return true
    }
    return false
}

/** Whether photos in this album can be deleted in the background without an interactive system dialog. */
internal fun canDeleteSilently(context: Context, mediaStore: Boolean, albumId: String): Boolean = when {
    mediaStore && Build.VERSION.SDK_INT >= Build.VERSION_CODES.R -> canManageMedia()
    mediaStore && Build.VERSION.SDK_INT <= 28 -> ContextCompat.checkSelfPermission(
        context, Manifest.permission.WRITE_EXTERNAL_STORAGE,
    ) == PackageManager.PERMISSION_GRANTED
    !mediaStore -> context.contentResolver.persistedUriPermissions.any {
        it.uri.toString() == albumId && it.isWritePermission
    }
    else -> false
}

internal enum class SilentDeleteOutcome {
    DELETED,
    NEEDS_CONSENT,
    FAILED,
}

/** Deletes one local photo in the background when permission allows silent deletion. */
internal suspend fun deleteLocalPhotoSilent(
    context: Context,
    uri: Uri,
    mediaStore: Boolean,
): SilentDeleteOutcome = withContext(Dispatchers.IO) {
    val resolver = context.contentResolver
    try {
        if (mediaStore) {
            if (Build.VERSION.SDK_INT >= 30 && !canManageMedia()) {
                return@withContext SilentDeleteOutcome.NEEDS_CONSENT
            }
            val removed = resolver.delete(uri, null, null) > 0
            if (removed || !mediaUriExists(resolver, uri)) SilentDeleteOutcome.DELETED
            else SilentDeleteOutcome.FAILED
        } else {
            val removed = DocumentsContract.deleteDocument(resolver, uri)
            if (removed || !documentUriExists(resolver, uri)) SilentDeleteOutcome.DELETED
            else SilentDeleteOutcome.FAILED
        }
    } catch (e: SecurityException) {
        android.util.Log.w("JeekPhotoMove", "Silent delete SecurityException (allFilesAccess=${canManageMedia()}): ${e.message}")
        SilentDeleteOutcome.NEEDS_CONSENT
    } catch (e: CancellationException) {
        throw e
    } catch (e: Exception) {
        android.util.Log.w("JeekPhotoMove", "Silent delete error: ${e.message}")
        if (mediaStore && !mediaUriExists(resolver, uri)) SilentDeleteOutcome.DELETED
        else SilentDeleteOutcome.FAILED
    }
}

private fun mediaUriExists(resolver: android.content.ContentResolver, uri: Uri): Boolean = try {
    resolver.query(uri, arrayOf(MediaStore.MediaColumns._ID), null, null, null)?.use { it.moveToFirst() } == true
} catch (_: Exception) {
    true
}

private fun documentUriExists(resolver: android.content.ContentResolver, uri: Uri): Boolean = try {
    resolver.query(uri, arrayOf(DocumentsContract.Document.COLUMN_DOCUMENT_ID), null, null, null)?.use { it.moveToFirst() } == true
} catch (_: Exception) {
    false
}

internal fun shareLocalPhotos(context: Context, photos: Set<Uri>) {
    require(photos.isNotEmpty())
    val mimes = photos.mapNotNull { runCatching { context.contentResolver.getType(it) }.getOrNull() }
    val shareType = when {
        mimes.isNotEmpty() && mimes.all { it.startsWith("video/") } -> "video/*"
        mimes.isNotEmpty() && mimes.all { it.startsWith("image/") } -> "image/*"
        mimes.any { it.startsWith("video/") } -> "*/*"
        else -> "image/*"
    }
    val intent = Intent(if (photos.size == 1) Intent.ACTION_SEND else Intent.ACTION_SEND_MULTIPLE).apply {
        type = shareType
        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        val first = photos.first()
        clipData = ClipData.newRawUri(null, first).apply {
            photos.drop(1).forEach { addItem(ClipData.Item(it)) }
        }
        if (photos.size == 1) putExtra(Intent.EXTRA_STREAM, first)
        else putParcelableArrayListExtra(Intent.EXTRA_STREAM, ArrayList(photos))
    }
    context.startActivity(Intent.createChooser(intent, null))
}

internal data class LocalDeleteResult(val deleted: Set<Uri>, val failedCount: Int, val cancelled: Boolean = false)

/** Consent and progress are driven by the gallery. All provider calls run off the UI thread. */
internal suspend fun deleteLocalPhotos(
    context: Context,
    photos: Set<Uri>,
    mediaStore: Boolean,
    requestConsent: suspend (IntentSender) -> Boolean,
): LocalDeleteResult {
    val resolver = context.contentResolver
    val deleted = mutableSetOf<Uri>()
    var failed = 0
    if (mediaStore && Build.VERSION.SDK_INT >= 30) {
        if (canManageMedia()) {
            val needsConsent = mutableListOf<Uri>()
            for (uri in photos) {
                currentCoroutineContext().ensureActive()
                when (deleteLocalPhotoSilent(context, uri, mediaStore = true)) {
                    SilentDeleteOutcome.DELETED -> deleted += uri
                    SilentDeleteOutcome.NEEDS_CONSENT -> needsConsent += uri
                    SilentDeleteOutcome.FAILED -> failed++
                }
            }
            if (needsConsent.isEmpty()) return LocalDeleteResult(deleted, failed)
            for (batch in needsConsent.chunked(1000)) {
                val request = try {
                    withContext(Dispatchers.IO) { MediaStore.createDeleteRequest(resolver, batch) }
                } catch (e: CancellationException) {
                    throw e
                } catch (_: Exception) {
                    failed += batch.size
                    continue
                }
                if (!requestConsent(request.intentSender)) return LocalDeleteResult(deleted, failed, cancelled = true)
                deleted += batch
            }
            return LocalDeleteResult(deleted, failed)
        }
        // Keep requests within the platform's URI limit even for a large selection.
        for (batch in photos.chunked(1000)) {
            val request = try {
                withContext(Dispatchers.IO) { MediaStore.createDeleteRequest(resolver, batch) }
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                failed += batch.size
                continue
            }
            if (!requestConsent(request.intentSender)) return LocalDeleteResult(deleted, failed, cancelled = true)
            // The system completes the MediaStore operation before returning RESULT_OK.
            deleted += batch
        }
        return LocalDeleteResult(deleted, failed)
    }
    for (uri in photos) {
        currentCoroutineContext().ensureActive()
        suspend fun delete() = withContext(Dispatchers.IO) {
            if (mediaStore) resolver.delete(uri, null, null) > 0
            else DocumentsContract.deleteDocument(resolver, uri)
        }
        try {
            val success = try {
                delete()
            } catch (e: SecurityException) {
                if (!mediaStore || Build.VERSION.SDK_INT != 29 || e !is RecoverableSecurityException) throw e
                if (!requestConsent(e.userAction.actionIntent.intentSender)) {
                    return LocalDeleteResult(deleted, failed, cancelled = true)
                }
                delete()
            }
            if (success) deleted += uri else failed++
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            failed++
        }
    }
    return LocalDeleteResult(deleted, failed)
}
