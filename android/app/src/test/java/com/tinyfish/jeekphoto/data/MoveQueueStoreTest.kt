package com.tinyfish.jeekphoto.data

import java.io.File
import java.nio.file.Files
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class MoveQueueStoreTest {
    private fun newStore(file: File): Pair<MoveQueueStore, MutableList<Pair<Boolean, Boolean>>> {
        val scheduled = mutableListOf<Pair<Boolean, Boolean>>()
        val store = MoveQueueStore(file, scheduler = { immediate, wifi -> scheduled += immediate to wifi })
        return store to scheduled
    }

    private fun entry(name: String) = MovePhotoEntry("content://test/$name", name, 1_786_084_200_000L)

    @Test
    fun persistsQueueAndRecoversRunningJobAfterRestart() {
        val dir = Files.createTempDirectory("move-queue-test").toFile()
        val file = File(dir, "jobs.json")
        try {
            val (store1, scheduled1) = newStore(file)
            // Persist a job directly through enqueue + markRunning + partial progress
            val job1 = MoveJob(
                id = "job-1",
                year = "2026",
                folderName = "0807.成都",
                albumId = "photos",
                mediaStore = true,
                wifiOnly = false,
                createdAt = 1000L,
                status = MoveJobStatus.QUEUED,
                entries = listOf(entry("a.jpg"), entry("b.jpg")),
            )
            // Write snapshot with RUNNING status to simulate sudden process kill mid-transfer
            file.writeText(
                kotlinx.serialization.json.Json.encodeToString(
                    MoveQueueSnapshot.serializer(),
                    MoveQueueSnapshot(
                        listOf(
                            job1.copy(
                                status = MoveJobStatus.RUNNING,
                                entries = listOf(
                                    entry("a.jpg").copy(state = MovePhotoState.UPLOADED, serverStatus = "SAVED"),
                                    entry("b.jpg"),
                                ),
                            ),
                            job1.copy(
                                id = "job-2",
                                folderName = "0808.川西",
                                wifiOnly = true,
                                status = MoveJobStatus.RUNNING,
                                entries = listOf(entry("c.jpg")),
                            ),
                        ),
                    ),
                ),
            )
            assertTrue(scheduled1.isEmpty())

            // Reloading in a fresh store recovers RUNNING -> QUEUED / WAITING_WIFI and keeps uploaded progress.
            val (store2, scheduled2) = newStore(file)
            val jobs = store2.jobs.value
            assertEquals(2, jobs.size)
            assertEquals(MoveJobStatus.QUEUED, jobs[0].status)
            assertEquals(1, jobs[0].uploadedCount)
            assertEquals(MoveJobStatus.WAITING_WIFI, jobs[1].status)

            // Hidden URIs include both active jobs' non-deleted photos.
            assertEquals(setOf("content://test/a.jpg", "content://test/b.jpg", "content://test/c.jpg"), hiddenUrisOf(jobs))

            // On cellular (isUnmetered = false), only non-wifiOnly job is runnable.
            assertEquals("job-1", store2.nextRunnableJob(isUnmetered = false) { false }?.id)

            // Once job-1 finishes, job-2 is NOT runnable on cellular, but IS runnable on Wi-Fi.
            store2.markPhotosDeleted("job-1", setOf("content://test/a.jpg", "content://test/b.jpg"))
            assertEquals(MoveJobStatus.COMPLETED, store2.findJob("job-1")?.status)
            assertNull(store2.nextRunnableJob(isUnmetered = false) { false })
            assertEquals("job-2", store2.nextRunnableJob(isUnmetered = true) { false }?.id)

            // Promoting job-2 via startNow makes it runnable even on cellular and schedules immediate work.
            store2.startNow("job-2")
            assertEquals("job-2", store2.nextRunnableJob(isUnmetered = false) { false }?.id)
            assertTrue(scheduled2.any { it.first })

            // Cancelling job-2 un-hides its photos immediately.
            store2.cancelJob("job-2")
            assertFalse("content://test/c.jpg" in hiddenUrisOf(store2.jobs.value))
            assertNotNull(store2.findJob("job-1"))
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun pausePersistsAcrossRestartAndResumesOnDemand() {
        val dir = Files.createTempDirectory("move-queue-pause-test").toFile()
        val file = File(dir, "jobs.json")
        try {
            val scheduled = mutableListOf<Pair<Boolean, Boolean>>()
            var cancelledCount = 0
            val job = MoveJob(
                id = "job-p1",
                year = "2026",
                folderName = "0810.川西",
                albumId = "photos",
                mediaStore = true,
                wifiOnly = false,
                createdAt = 1000L,
                status = MoveJobStatus.RUNNING,
                entries = listOf(entry("a.jpg"), entry("b.jpg")),
            )
            file.writeText(
                kotlinx.serialization.json.Json.encodeToString(
                    MoveQueueSnapshot.serializer(),
                    MoveQueueSnapshot(listOf(job), paused = false),
                ),
            )
            val store1 = MoveQueueStore(file, { i, w -> scheduled += i to w }, { cancelledCount++ })
            store1.pause()
            assertTrue(store1.paused.value)
            assertEquals(1, cancelledCount)
            assertNull(store1.nextRunnableJob(isUnmetered = true) { true })
            assertEquals(setOf("content://test/a.jpg", "content://test/b.jpg"), hiddenUrisOf(store1.jobs.value))
            store1.schedulePendingWork()
            assertTrue(scheduled.isEmpty())

            // Reloading keeps paused=true until user explicitly resumes.
            val reloadedScheduled = mutableListOf<Pair<Boolean, Boolean>>()
            val store2 = MoveQueueStore(file, scheduler = { i, w -> reloadedScheduled += i to w })
            assertTrue(store2.paused.value)
            store2.schedulePendingWork()
            assertTrue(reloadedScheduled.isEmpty())

            store2.resume()
            assertFalse(store2.paused.value)
            assertEquals("job-p1", store2.nextRunnableJob(isUnmetered = true) { true }?.id)
            assertTrue(reloadedScheduled.any { it.first })

            // Cancelling the last active job clears paused so future moves start normally.
            store2.pause()
            assertTrue(store2.paused.value)
            store2.cancelJob("job-p1")
            assertFalse(store2.paused.value)
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun tracksFromSyncCountAcrossPersistence() {
        val dir = Files.createTempDirectory("move-queue-from-sync-test").toFile()
        val file = File(dir, "jobs.json")
        try {
            val job = MoveJob(
                id = "job-s1",
                year = "2026",
                folderName = "1204.杭州",
                albumId = "photos",
                mediaStore = true,
                wifiOnly = false,
                createdAt = 1000L,
                status = MoveJobStatus.QUEUED,
                entries = listOf(entry("synced.jpg"), entry("fresh.jpg")),
            )
            file.writeText(
                kotlinx.serialization.json.Json.encodeToString(
                    MoveQueueSnapshot.serializer(),
                    MoveQueueSnapshot(listOf(job)),
                ),
            )
            val (store1, _) = newStore(file)
            store1.markPhotoUploaded("job-s1", "content://test/synced.jpg", "SAVED", fromSync = true)
            store1.markPhotoUploaded("job-s1", "content://test/fresh.jpg", "SAVED", fromSync = false)
            assertEquals(2, store1.findJob("job-s1")?.uploadedCount)
            assertEquals(1, store1.findJob("job-s1")?.fromSyncCount)

            val (store2, _) = newStore(file)
            assertEquals(1, store2.findJob("job-s1")?.fromSyncCount)
        } finally {
            dir.deleteRecursively()
        }
    }
}
