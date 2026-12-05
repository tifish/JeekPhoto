package com.tinyfish.jeekphoto.data

import android.content.Context
import android.net.Uri
import java.io.File
import java.io.FileInputStream
import java.io.RandomAccessFile
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.MessageDigest

/**
 * Fast, low-I/O content fingerprint matching `JeekTools.Sync.SyncFingerprint`:
 * `{size}:{first-16-bytes-of-SHA256(first64KB || last64KB || int64LE(size))}` (or full bytes if <= 128 KiB).
 * Used on-demand only when a sync plan has same-size delete + add candidates to turn renames into
 * zero-transfer local/remote rename operations.
 */
internal object SyncFingerprint {
    const val SAMPLE_BYTES = 64 * 1024

    fun compute(file: File): String? {
        if (!file.isFile || !file.canRead()) return null
        val length = file.length()
        if (length <= 0L) return null
        return runCatching {
            RandomAccessFile(file, "r").use { raf ->
                computeFromReadAt(length) { offset, buf, count ->
                    raf.seek(offset)
                    var readTotal = 0
                    while (readTotal < count) {
                        val n = raf.read(buf, readTotal, count - readTotal)
                        if (n <= 0) break
                        readTotal += n
                    }
                    readTotal
                }
            }
        }.getOrNull()
    }

    fun compute(bytes: ByteArray): String {
        val length = bytes.size.toLong()
        return computeFromReadAt(length) { offset, buf, count ->
            val off = offset.toInt()
            val len = count.coerceAtMost(bytes.size - off).coerceAtLeast(0)
            System.arraycopy(bytes, off, buf, 0, len)
            len
        }
    }

    fun computeForLocalItem(context: Context, item: LocalSyncItem): String? {
        if (!item.filePath.isNullOrBlank()) {
            val file = File(item.filePath)
            if (file.isFile && file.canRead() && file.length() > 0L) {
                compute(file)?.let { return it }
            }
        }
        return runCatching {
            val uri = Uri.parse(item.uri)
            context.contentResolver.openFileDescriptor(uri, "r")?.use { pfd ->
                FileInputStream(pfd.fileDescriptor).use { fis ->
                    val channel = fis.channel
                    val length = channel.size()
                    if (length <= 0L) return@use null
                    computeFromReadAt(length) { offset, buf, count ->
                        val bb = ByteBuffer.wrap(buf, 0, count)
                        var pos = offset
                        var readTotal = 0
                        while (readTotal < count) {
                            val n = channel.read(bb, pos)
                            if (n <= 0) break
                            pos += n
                            readTotal += n
                        }
                        readTotal
                    }
                }
            }
        }.getOrNull()
    }

    private inline fun computeFromReadAt(
        length: Long,
        readAt: (offset: Long, buffer: ByteArray, count: Int) -> Int,
    ): String {
        val digest = MessageDigest.getInstance("SHA-256")
        if (length <= SAMPLE_BYTES * 2L) {
            val buf = ByteArray(length.toInt().coerceAtMost(SAMPLE_BYTES))
            var offset = 0L
            while (offset < length) {
                val want = (length - offset).toInt().coerceAtMost(buf.size)
                val n = readAt(offset, buf, want)
                if (n <= 0) break
                digest.update(buf, 0, n)
                offset += n
            }
        } else {
            val buf = ByteArray(SAMPLE_BYTES)
            val headRead = readAt(0L, buf, SAMPLE_BYTES)
            if (headRead != SAMPLE_BYTES) error("Short head read")
            digest.update(buf, 0, SAMPLE_BYTES)

            val tailRead = readAt(length - SAMPLE_BYTES, buf, SAMPLE_BYTES)
            if (tailRead != SAMPLE_BYTES) error("Short tail read")
            digest.update(buf, 0, SAMPLE_BYTES)
        }

        val lenBytes = ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN).putLong(length).array()
        digest.update(lenBytes)
        val raw = digest.digest()
        val hex = buildString(32) {
            for (i in 0 until 16) {
                append(String.format("%02x", raw[i].toInt() and 0xFF))
            }
        }
        return "$length:$hex"
    }
}
