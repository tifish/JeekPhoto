package com.tinyfish.jeekphoto.offline

import coil3.intercept.Interceptor
import coil3.request.ImageResult

/**
 * Serves thumbnails, previews and originals of downloaded items from local files, so they show
 * without a network. Coil does not write file loads to its disk cache, so a downloaded item is
 * never cached a second time. The memory cache key stays the URL, so placeholders behave as online.
 */
class OfflineInterceptor(private val store: OfflineStore) : Interceptor {
    private val pattern = Regex("""/api/v1/media/(\d+)/(thumb|preview|original)\?v=(\d+)(&hdr=(?:1|true))?(?:&r=(\d+))?$""")

    override suspend fun intercept(chain: Interceptor.Chain): ImageResult {
        val url = chain.request.data as? String ?: return chain.proceed()
        val match = pattern.find(url) ?: return chain.proceed()
        val id = match.groupValues[1].toLong()
        val version = match.groupValues[3].toLong()
        val hdr = match.groupValues[4].isNotEmpty()
        val rev = match.groupValues[5].toIntOrNull() ?: 0
        val file = when {
            match.groupValues[2] == "preview" -> store.previewFile(id, version, hdr, rev)
            match.groupValues[2] == "original" -> store.originalFile(id, version)
            // Sets kept before HDR thumbnails existed only have the SDR one until it is fetched.
            hdr -> store.hdrThumbFile(id, version, rev).takeIf { it.exists() } ?: store.thumbFile(id, version, rev)
            else -> store.thumbFile(id, version, rev)
        }
        if (!file.exists()) return chain.proceed()
        val request = chain.request.newBuilder()
            .data(file)
            .memoryCacheKey(chain.request.memoryCacheKey ?: url)
            .build()
        return chain.withRequest(request).proceed()
    }
}
