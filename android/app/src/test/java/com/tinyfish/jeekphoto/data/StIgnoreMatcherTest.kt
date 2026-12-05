package com.tinyfish.jeekphoto.data

import java.io.File
import kotlin.io.path.createTempDirectory
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class StIgnoreMatcherTest {
    @Test
    fun matchesSyncthingPatternsNegationAndIncludes() {
        val dir = createTempDirectory("stignore-test").toFile()
        try {
            File(dir, ".stignore").writeText(
                """
                // Syncthing comment
                !keep.tmp
                *.tmp
                (?i)secret_*.jpg
                (?d)cache/
                /top.png
                #include extra.ignore
                """.trimIndent(),
            )
            File(dir, "extra.ignore").writeText(
                """
                **/*.bak
                raw/[0-9]?.dng
                """.trimIndent(),
            )

            val matcher = StIgnoreMatcher.loadFromDirectory(dir, defaultCaseInsensitive = true)

            assertTrue(matcher.isIgnored(".stfolder"))
            assertTrue(matcher.isIgnored(".stignore"))
            assertTrue(matcher.isIgnored(".stversions/a.jpg"))
            assertTrue(matcher.isIgnored("~syncthing~a.jpg.tmp"))
            assertTrue(matcher.isIgnored(".trashed-123-IMG.jpg"))
            assertTrue(matcher.isIgnored("Thumbs.db"))

            assertFalse(matcher.isIgnored("keep.tmp"))
            assertTrue(matcher.isIgnored("drop.tmp"))
            assertTrue(matcher.isIgnored("sub/drop.tmp"))

            assertTrue(matcher.isIgnored("SECRET_42.JPG"))
            assertTrue(matcher.isIgnored("cache", isDirectory = true))
            assertTrue(matcher.isIgnored("cache/x.jpg"))
            assertTrue(matcher.isIgnored("a/cache/x.jpg"))

            assertTrue(matcher.isIgnored("top.png"))
            assertFalse(matcher.isIgnored("sub/top.png"))

            assertTrue(matcher.isIgnored("a/b/foo.bak"))
            assertTrue(matcher.isIgnored("foo.bak"))
            assertTrue(matcher.isIgnored("raw/3a.dng"))
            assertFalse(matcher.isIgnored("raw/ab.dng"))
            assertFalse(matcher.isIgnored("IMG_001.jpg"))
        } finally {
            dir.deleteRecursively()
        }
    }
}
