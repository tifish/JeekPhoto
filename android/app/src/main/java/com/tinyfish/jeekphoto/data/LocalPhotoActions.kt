package com.tinyfish.jeekphoto.data

import android.app.RecoverableSecurityException
import android.content.ClipData
import android.content.Context
import android.content.Intent
import android.content.IntentSender
import android.net.Uri
import android.os.Build
import android.provider.DocumentsContract
import android.provider.MediaStore
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext

internal fun shareLocalPhotos(context: Context, photos: Set<Uri>) {
    require(photos.isNotEmpty())
    val intent = Intent(if (photos.size == 1) Intent.ACTION_SEND else Intent.ACTION_SEND_MULTIPLE).apply {
        type = "image/*"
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
