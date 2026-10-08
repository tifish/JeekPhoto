package com.tinyfish.jeekphoto.offline

import coil3.intercept.Interceptor
import coil3.request.ImageResult

/**
 * Serves thumbnails and previews of kept-offline items from local files, so they show without
 * a network. The memory cache key stays the URL, so placeholders and caching behave as online.
 */
class OfflineInterceptor(private val store: OfflineStore) : Interceptor {
    private val pattern = Regex("""/api/v1/media/(\d+)/(thumb|preview)\?v=(\d+)(&hdr=1)?$""")

    override suspend fun intercept(chain: Interceptor.Chain): ImageResult {
        val url = chain.request.data as? String ?: return chain.proceed()
        val match = pattern.find(url) ?: return chain.proceed()
        val id = match.groupValues[1].toLong()
        val version = match.groupValues[3].toLong()
        val hdr = match.groupValues[4].isNotEmpty()
        val file = if (match.groupValues[2] == "thumb") store.thumbFile(id, version) else store.previewFile(id, version, hdr)
        if (!file.exists()) return chain.proceed()
        val request = chain.request.newBuilder()
            .data(file)
            .memoryCacheKey(chain.request.memoryCacheKey ?: url)
            .build()
        return chain.withRequest(request).proceed()
    }
}
