package com.tinyfish.jeekphoto.net

import java.io.File
import java.io.IOException
import java.security.MessageDigest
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
    override fun intercept(chain: Interceptor.Chain): Response {
        val request = chain.request()
        val path = request.url.encodedPath
        if (request.method != "GET" || !path.startsWith("/api/v1/") || path.startsWith("/api/v1/media/") ||
            path == "/api/v1/status" || path.startsWith("/api/v1/app")
        ) return chain.proceed(request)

        val file = File(directory, sha1(request.url.toString()) + ".json")
        val response = try {
            chain.proceed(request)
        } catch (e: IOException) {
            if (chain.call().isCanceled()) throw e
            return cached(request, file) ?: throw e
        }
        if (!response.isSuccessful || response.body.contentType()?.subtype != "json") return response

        val bytes = response.body.bytes()
        runCatching {
            directory.mkdirs()
            val temp = File(directory, file.name + ".tmp")
            temp.writeBytes(bytes)
            temp.renameTo(file)
            trim()
        }
        return response.newBuilder().body(bytes.toResponseBody(response.body.contentType())).build()
    }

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
    }
}
