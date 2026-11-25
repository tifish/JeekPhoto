package com.tinyfish.jeekphoto.data

import java.io.File
import java.nio.file.Files
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class LocalVideoThumbnailsTest {
    @Test
    fun cacheKeyIncludesUriStampAndSize() {
        val k1 = localVideoThumbCacheKey("content://media/external/video/media/10", 1000L, 480)
        val k2 = localVideoThumbCacheKey("content://media/external/video/media/10", 2000L, 480)
        val k3 = localVideoThumbCacheKey("content://media/external/video/media/10", 1000L, 1280)
        assertNotEquals(k1, k2)
        assertNotEquals(k1, k3)
        assertEquals(localVideoThumbFileName(k1), localVideoThumbFileName(k1))
        assertNotEquals(localVideoThumbFileName(k1), localVideoThumbFileName(k2))
        assertTrue(localVideoThumbFileName(k1).endsWith(".jpg"))
    }

    @Test
    fun diskCacheStoresReadsAndTrimsOldestEntries() {
        val dir = Files.createTempDirectory("jeek_video_thumb_cache").toFile()
        try {
            val cache = LocalVideoThumbDiskCache(dir, maxBytes = 25, trimTargetBytes = 15)
            assertNull(cache.readBytes("missing"))

            val payload1 = ByteArray(10) { 1 }
            val payload2 = ByteArray(10) { 2 }
            val payload3 = ByteArray(10) { 3 }

            cache.writeBytes("v1", payload1)
            cache.fileFor("v1").setLastModified(1_000L)
            cache.writeBytes("v2", payload2)
            cache.fileFor("v2").setLastModified(2_000L)
            cache.writeBytes("v3", payload3)
            cache.fileFor("v3").setLastModified(3_000L)

            assertArrayEquals(payload1, cache.readBytes("v1"))
            // Reading v1 touched its mtime, so v2 is now oldest when trimming.
            cache.fileFor("v1").setLastModified(4_000L)
            cache.trimIfNeeded()

            assertTrue(cache.fileFor("v1").exists())
            assertFalse(cache.fileFor("v2").exists())
            assertFalse(cache.fileFor("v3").exists())
        } finally {
            dir.deleteRecursively()
        }
    }
}
