package com.tinyfish.jeekphoto.data

import com.tinyfish.jeekphoto.api.models.SyncCategory
import java.io.File
import java.nio.file.Files
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test

class PhotoSyncStoreTest {
    private class FakeTimerScheduler {
        data class Entry(val delayMs: Long, val action: () -> Unit, var cancelled: Boolean = false)

        val scheduled = mutableListOf<Entry>()

        fun schedule(delayMs: Long, action: () -> Unit): () -> Unit {
            val entry = Entry(delayMs, action)
            scheduled += entry
            return { entry.cancelled = true }
        }

        fun fireLatest() {
            val entry = scheduled.lastOrNull() ?: return
            if (!entry.cancelled) entry.action()
        }

        fun fireAllIncludingStale() {
            for (entry in scheduled.toList()) {
                entry.action()
            }
        }
    }

    private fun createStore(
        dir: File,
        timeoutMs: Long = PhotoSyncStore.DEFAULT_COMPLETION_BANNER_TIMEOUT_MS,
        scheduler: FakeTimerScheduler? = null,
    ): PhotoSyncStore {
        val file = File(dir, "state.json")
        return if (scheduler != null) {
            PhotoSyncStore(
                storageFile = file,
                scheduleOneTime = { _, _, _, _ -> },
                scheduleWatch = { _, _ -> },
                cancelWork = {},
                completionBannerTimeoutMs = timeoutMs,
                scheduleAutoDismiss = scheduler::schedule,
            )
        } else {
            PhotoSyncStore(
                storageFile = file,
                scheduleOneTime = { _, _, _, _ -> },
                scheduleWatch = { _, _ -> },
                cancelWork = {},
                completionBannerTimeoutMs = timeoutMs,
            )
        }
    }

    @Test
    fun completionBannerAutoDismissesAfterTimeoutAndPreservesSummary() {
        val dir = Files.createTempDirectory("photo-sync-store-").toFile()
        try {
            val timer = FakeTimerScheduler()
            val store = createStore(dir, timeoutMs = 4_000L, scheduler = timer)

            store.beginRun(SyncCategory.PHOTOS, "同步中")
            store.finishRun(
                uploaded = 3,
                downloaded = 1,
                deletedRemote = 0,
                deletedLocal = 0,
                error = null,
                showBannerIfIdle = false,
            )

            assertTrue(store.status.value.showCompletionBanner)
            assertTrue(store.status.value.hasBanner)
            assertEquals(1, timer.scheduled.size)
            assertEquals(4_000L, timer.scheduled.single().delayMs)

            timer.fireLatest()

            assertFalse(store.status.value.showCompletionBanner)
            assertFalse(store.status.value.hasBanner)
            assertEquals(SyncRunState.IDLE, store.status.value.state)
            assertNotNull(store.status.value.lastSyncAt)
            assertEquals("上传 3，下载 1", store.status.value.lastSummary)
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun errorBannerRemainsVisibleAndNeverAutoDismisses() {
        val dir = Files.createTempDirectory("photo-sync-store-").toFile()
        try {
            val timer = FakeTimerScheduler()
            val store = createStore(dir, timeoutMs = 4_000L, scheduler = timer)

            store.beginRun(SyncCategory.PHOTOS, "同步中")
            store.finishRun(
                uploaded = 0,
                downloaded = 0,
                deletedRemote = 0,
                deletedLocal = 0,
                error = "网络中断",
                showBannerIfIdle = true,
            )

            assertEquals(SyncRunState.ERROR, store.status.value.state)
            assertEquals("网络中断", store.status.value.error)
            assertFalse(store.status.value.showCompletionBanner)
            assertTrue(store.status.value.hasBanner)
            assertTrue(timer.scheduled.isEmpty())
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun pendingLocalDeleteBannerRemainsVisibleAndNeverAutoDismisses() {
        val dir = Files.createTempDirectory("photo-sync-store-").toFile()
        try {
            val timer = FakeTimerScheduler()
            val store = createStore(dir, timeoutMs = 4_000L, scheduler = timer)

            store.addPendingLocalDelete(
                PendingLocalDelete(
                    category = SyncCategory.PHOTOS,
                    fileName = "IMG_001.jpg",
                    uri = "content://media/external/images/media/1",
                    size = 1024L,
                    localMtimeMs = 1_700_000_000_000L,
                ),
            )
            store.beginRun(SyncCategory.PHOTOS, "同步中")
            store.finishRun(
                uploaded = 1,
                downloaded = 0,
                deletedRemote = 0,
                deletedLocal = 0,
                error = null,
                showBannerIfIdle = true,
            )

            assertEquals(SyncRunState.AWAITING_DELETE, store.status.value.state)
            assertFalse(store.status.value.showCompletionBanner)
            assertTrue(store.status.value.hasBanner)
            assertTrue(timer.scheduled.isEmpty())
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun waitingWifiBannerRemainsVisibleAndCancelsCompletionTimer() {
        val dir = Files.createTempDirectory("photo-sync-store-").toFile()
        try {
            val timer = FakeTimerScheduler()
            val store = createStore(dir, timeoutMs = 4_000L, scheduler = timer)

            store.finishRun(1, 0, 0, 0, error = null, showBannerIfIdle = true)
            assertTrue(store.status.value.showCompletionBanner)
            assertEquals(1, timer.scheduled.size)

            store.markWaitingWifi()

            assertTrue(timer.scheduled[0].cancelled)
            assertEquals(SyncRunState.WAITING_WIFI, store.status.value.state)
            assertFalse(store.status.value.showCompletionBanner)
            assertTrue(store.status.value.hasBanner)

            // Even if an old timer callback ran concurrently, waiting-wifi state stays intact.
            timer.fireAllIncludingStale()
            assertEquals(SyncRunState.WAITING_WIFI, store.status.value.state)
            assertTrue(store.status.value.hasBanner)
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun staleTimerFromPreviousRunDoesNotDismissNewCompletionBanner() {
        val dir = Files.createTempDirectory("photo-sync-store-").toFile()
        try {
            val timer = FakeTimerScheduler()
            val store = createStore(dir, timeoutMs = 4_000L, scheduler = timer)

            store.finishRun(1, 0, 0, 0, error = null, showBannerIfIdle = false)
            val firstTimer = timer.scheduled[0]

            store.beginRun(SyncCategory.PHOTOS, "第二轮")
            assertTrue(firstTimer.cancelled)

            store.finishRun(2, 0, 0, 0, error = null, showBannerIfIdle = false)
            assertTrue(store.status.value.showCompletionBanner)

            // Invoking the stale action directly must not dismiss the second banner.
            firstTimer.action()
            assertTrue(store.status.value.showCompletionBanner)

            // Only the second timer dismisses the second banner.
            timer.fireLatest()
            assertFalse(store.status.value.showCompletionBanner)
            assertFalse(store.status.value.hasBanner)
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun realTimerAutoDismissesCompletionBanner() {
        val dir = Files.createTempDirectory("photo-sync-store-").toFile()
        try {
            val store = createStore(dir, timeoutMs = 60L, scheduler = null)
            store.finishRun(0, 0, 0, 0, error = null, showBannerIfIdle = true)
            assertTrue(store.status.value.showCompletionBanner)

            val deadline = System.currentTimeMillis() + 2_000L
            while (store.status.value.showCompletionBanner && System.currentTimeMillis() < deadline) {
                Thread.sleep(20L)
            }
            assertFalse(store.status.value.showCompletionBanner)
            assertFalse(store.status.value.hasBanner)
        } finally {
            dir.deleteRecursively()
        }
    }
}
