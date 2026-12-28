package com.tinyfish.jeekphoto.net

import java.io.File
import java.io.IOException
import java.security.MessageDigest
import java.util.concurrent.atomic.AtomicInteger
import okhttp3.Interceptor
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.Protocol
import okhttp3.Response
import okhttp3.ResponseBody.Companion.toResponseBody

/**
 * Keeps the last answer of every list request (folders, timeline, search) so what was seen
 * before can still be browsed without a network; the images themselves come from Coil's disk
 * cache. Runs before the host is chosen, so the key is the placeholder URL and stays the same
 * whichever address answered.
 */
class OfflineApiCache(private val directory: File) : Interceptor {
    private val writesSinceTrim = AtomicInteger(0)
    /**
     * Answers from the offline copies only (504 when there is none), so a screen can show what
     * it showed last time at once while the server is still being reached.
     */
    val cacheOnly = Interceptor { chain ->
        val request = chain.request()
        (if (cacheable(request)) cached(request, fileOf(request)) else null)
            ?: Response.Builder()
                .request(request)
                .protocol(Protocol.HTTP_1_1)
                .code(504)
                .message("No offline copy")
                .body(ByteArray(0).toResponseBody(null))
                .build()
    }

    override fun intercept(chain: Interceptor.Chain): Response {
        val request = chain.request()
        if (!cacheable(request)) return chain.proceed(request)

        val file = fileOf(request)
        val response = try {
            chain.proceed(request)
        } catch (e: IOException) {
            if (chain.call().isCanceled()) throw e
            return cached(request, file) ?: throw e
        }
        if (!response.isSuccessful || response.body.contentType()?.subtype != "json") return response

        val bytes = response.body.bytes()
        try {
            directory.mkdirs()
            val temp = File(directory, file.name + ".tmp")
            temp.writeBytes(bytes)
            temp.renameTo(file)
            if (writesSinceTrim.incrementAndGet() >= TRIM_EVERY_WRITES) {
                writesSinceTrim.set(0)
                trim()
            }
        } catch (_: Throwable) {}
        return response.newBuilder().body(bytes.toResponseBody(response.body.contentType())).build()
    }

    private fun cacheable(request: okhttp3.Request): Boolean {
        val path = request.url.encodedPath
        return request.method == "GET" && path.startsWith("/api/v1/") && !path.startsWith("/api/v1/media/") &&
            path != "/api/v1/status" && !path.startsWith("/api/v1/app") && !path.startsWith("/api/v1/imports") &&
            !path.startsWith("/api/v1/sync")
    }

    private fun fileOf(request: okhttp3.Request) = File(directory, sha1(request.url.toString()) + ".json")

    private fun cached(request: okhttp3.Request, file: File): Response? {
        if (!file.exists()) return null
        file.setLastModified(System.currentTimeMillis())
        return Response.Builder()
            .request(request)
            .protocol(Protocol.HTTP_1_1)
            .code(200)
            .message("OK (offline copy)")
            .header(OFFLINE_HEADER, "1")
            .body(file.readBytes().toResponseBody("application/json".toMediaType()))
            .build()
    }

    /** Keeps the most recently used copies within [MAX_BYTES]. */
    private fun trim() {
        val files = directory.listFiles { f -> f.extension == "json" }?.sortedByDescending { it.lastModified() } ?: return
        var total = 0L
        for (f in files) {
            total += f.length()
            if (total > MAX_BYTES) f.delete()
        }
    }

    fun clear() {
        directory.deleteRecursively()
    }

    private fun sha1(text: String): String =
        MessageDigest.getInstance("SHA-1").digest(text.toByteArray()).joinToString("") { "%02x".format(it) }

    companion object {
        const val OFFLINE_HEADER = "X-JeekPhoto-Offline"
        private const val MAX_BYTES = 64L * 1024 * 1024
        private const val TRIM_EVERY_WRITES = 50
    }
}

/** The answer is the offline copy, not the server's. */
val retrofit2.Response<*>.isOfflineCopy get() = raw().header(OfflineApiCache.OFFLINE_HEADER) != null
