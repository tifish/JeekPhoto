package com.tinyfish.jeekphoto.data

import com.tinyfish.jeekphoto.api.models.SyncCategory
import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class PhotoSyncPlannerTest {
    @Test
    fun matchesSizeAndTimestampWithinTwoSecondTolerance() {
        assertTrue(sameSyncFileMeta(1000L, 1_700_000_000_000L, 1000L, 1_700_000_000_456L))
        assertTrue(sameSyncFileMeta(1000L, 1_700_000_000_000L, 1000L, 1_700_000_002_000L))
        assertFalse(sameSyncFileMeta(1000L, 1_700_000_000_000L, 1000L, 1_700_000_002_001L))
        assertFalse(sameSyncFileMeta(1000L, 1_700_000_000_000L, 1001L, 1_700_000_000_000L))
    }

    @Test
    fun plansNewFilesIdenticalFilesAndDeletionsUsingBaseline() {
        val t = 1_733_300_000_000L
        val local = listOf(
            LocalSyncItem("uri://new-phone", "new_phone.jpg", 500, t, false),
            LocalSyncItem("uri://same", "same.jpg", 1000, t, false),
            LocalSyncItem("uri://pc-deleted", "pc_deleted.jpg", 2000, t, false),
            LocalSyncItem("uri://pc-del-phone-edit", "pc_del_phone_edit.jpg", 2500, t + 10_000, false),
            LocalSyncItem("uri://moving", "moving.jpg", 3000, t, false),
        )
        val remote = listOf(
            RemoteSyncItem("new_pc.jpg", 600, t),
            RemoteSyncItem("same.jpg", 1000, t + 450),
            RemoteSyncItem("phone_deleted.jpg", 1500, t),
            RemoteSyncItem("phone_del_pc_edit.jpg", 1800, t + 10_000),
            RemoteSyncItem("moving.jpg", 3000, t),
        )
        val baseline = mapOf(
            "pc_deleted.jpg" to SyncBaselineEntry("pc_deleted.jpg", 2000, t, t, t),
            "pc_del_phone_edit.jpg" to SyncBaselineEntry("pc_del_phone_edit.jpg", 2000, t, t, t),
            "phone_deleted.jpg" to SyncBaselineEntry("phone_deleted.jpg", 1500, t, t, t),
            "phone_del_pc_edit.jpg" to SyncBaselineEntry("phone_del_pc_edit.jpg", 1500, t, t, t),
            "both_deleted.jpg" to SyncBaselineEntry("both_deleted.jpg", 999, t, t, t),
        )

        val actions = planCategorySync(
            localFiles = local,
            remoteFiles = remote,
            baseline = baseline,
            skippedLocalUris = setOf("uri://moving"),
        )
        val byName = actions.associateBy { it.fileName }

        assertTrue(byName["new_phone.jpg"] is SyncAction.Upload)
        assertFalse((byName["new_phone.jpg"] as SyncAction.Upload).overwrite)

        assertTrue(byName["new_pc.jpg"] is SyncAction.Download)
        assertTrue(byName["same.jpg"] is SyncAction.RecordBaselineOnly)
        assertTrue(byName["pc_deleted.jpg"] is SyncAction.DeleteLocal)
        assertTrue(byName["pc_del_phone_edit.jpg"] is SyncAction.Upload)
        assertTrue(byName["phone_deleted.jpg"] is SyncAction.DeleteRemote)
        assertTrue(byName["phone_del_pc_edit.jpg"] is SyncAction.Download)
        assertTrue(byName["both_deleted.jpg"] is SyncAction.PruneBaseline)
        assertFalse("moving.jpg" in byName)
    }

    @Test
    fun handlesClampedLocalTimestampWithoutReuploadLoopAndDetectsConflicts() {
        val pcTime = 1_700_000_000_000L
        val clampedPhoneTime = 1_733_300_000_000L
        val local = listOf(
            // Phone MediaStore clamped mtime to clampedPhoneTime after download; matches baseline localMtimeMs.
            LocalSyncItem("uri://clamped", "clamped.jpg", 1000, clampedPhoneTime, false),
            // Phone modified file while PC stayed unchanged.
            LocalSyncItem("uri://phone-mod", "phone_mod.jpg", 1200, pcTime + 50_000, false),
            // PC modified file while phone stayed unchanged.
            LocalSyncItem("uri://pc-mod", "pc_mod.jpg", 1000, pcTime, false),
            // Both modified -> conflict.
            LocalSyncItem("uri://both-mod", "both_mod.jpg", 1300, pcTime + 30_000, false),
            // Both new with different sizes -> conflict.
            LocalSyncItem("uri://both-new", "both_new.jpg", 1111, pcTime, false),
        )
        val remote = listOf(
            RemoteSyncItem("clamped.jpg", 1000, pcTime),
            RemoteSyncItem("phone_mod.jpg", 1000, pcTime),
            RemoteSyncItem("pc_mod.jpg", 1500, pcTime + 60_000),
            RemoteSyncItem("both_mod.jpg", 1400, pcTime + 40_000),
            RemoteSyncItem("both_new.jpg", 2222, pcTime + 5_000),
        )
        val baseline = mapOf(
            "clamped.jpg" to SyncBaselineEntry("clamped.jpg", 1000, clampedPhoneTime, pcTime, clampedPhoneTime),
            "phone_mod.jpg" to SyncBaselineEntry("phone_mod.jpg", 1000, pcTime, pcTime, pcTime),
            "pc_mod.jpg" to SyncBaselineEntry("pc_mod.jpg", 1000, pcTime, pcTime, pcTime),
            "both_mod.jpg" to SyncBaselineEntry("both_mod.jpg", 1000, pcTime, pcTime, pcTime),
        )

        val actions = planCategorySync(local, remote, baseline)
        val byName = actions.associateBy { it.fileName }

        assertFalse("clamped.jpg" in byName)
        assertTrue(byName["phone_mod.jpg"] is SyncAction.Upload)
        assertTrue((byName["phone_mod.jpg"] as SyncAction.Upload).overwrite)
        assertTrue(byName["pc_mod.jpg"] is SyncAction.Download)
        assertTrue((byName["pc_mod.jpg"] as SyncAction.Download).replaceExisting != null)
        assertTrue(byName["both_mod.jpg"] is SyncAction.ResolveConflict)
        assertTrue(byName["both_new.jpg"] is SyncAction.ResolveConflict)
    }

    @Test
    fun storeResetsBaselineWhenPcDirectoryKeyChanges() {
        val file = File.createTempFile("sync-store-test", ".json")
        file.delete()
        try {
            val store = PhotoSyncStore(
                storageFile = file,
                scheduleOneTime = { _, _, _, _ -> },
                scheduleWatch = { _, _ -> },
                cancelWork = {},
            )
            store.ensureDirectoryKey("dev1", SyncCategory.PHOTOS, "KEY_A")
            store.putBaselineEntry("dev1", SyncCategory.PHOTOS, "KEY_A", SyncBaselineEntry("a.jpg", 100, 1000, 1000, 1000))
            assertEquals(1, store.baselineCount("dev1", SyncCategory.PHOTOS))

            // Same key keeps baseline.
            assertFalse(store.ensureDirectoryKey("dev1", SyncCategory.PHOTOS, "KEY_A"))
            assertEquals(1, store.baselineCount("dev1", SyncCategory.PHOTOS))

            // Switching PC sync directory to a new folder resets baseline so existing phone photos aren't deleted.
            assertTrue(store.ensureDirectoryKey("dev1", SyncCategory.PHOTOS, "KEY_B"))
            assertEquals(0, store.baselineCount("dev1", SyncCategory.PHOTOS))
        } finally {
            file.delete()
        }
    }

    @Test
    fun storePersistsRevisionAndMediaTokenCheckpointsAndResetsOnDirectoryChange() {
        val file = File.createTempFile("sync-store-checkpoints", ".json")
        file.delete()
        try {
            val store1 = PhotoSyncStore(
                storageFile = file,
                scheduleOneTime = { _, _, _, _ -> },
                scheduleWatch = { _, _ -> },
                cancelWork = {},
            )
            store1.updateCategoryCheckpoints(
                deviceId = "dev1",
                category = SyncCategory.PHOTOS,
                directoryKey = "KEY_1",
                remoteRevision = 42L,
                localMediaToken = "vol1:1005",
                localFiles = listOf(LocalSyncItem("uri://1", "a.jpg", 123, 1000L, false)),
                remoteFiles = listOf(RemoteSyncItem("a.jpg", 123, 1000L)),
            )

            val store2 = PhotoSyncStore(
                storageFile = file,
                scheduleOneTime = { _, _, _, _ -> },
                scheduleWatch = { _, _ -> },
                cancelWork = {},
            )
            val base = store2.getBaseline("dev1", SyncCategory.PHOTOS)
            assertEquals(42L, base.lastRemoteRevision)
            assertEquals("vol1:1005", base.lastLocalMediaToken)
            assertEquals(1, base.cachedLocalFiles?.size)
            assertEquals(1, base.cachedRemoteFiles?.size)

            // Changing directoryKey resets cached snapshots and revision checkpoints cleanly.
            assertTrue(store2.ensureDirectoryKey("dev1", SyncCategory.PHOTOS, "KEY_2"))
            val reset = store2.getBaseline("dev1", SyncCategory.PHOTOS)
            assertEquals(0L, reset.lastRemoteRevision)
            assertEquals("", reset.lastLocalMediaToken)
        } finally {
            file.delete()
        }
    }

    @Test
    fun comparesLocalSnapshotsAndAppliesIncrementalRemoteDeltas() {
        val a = listOf(
            LocalSyncItem("uri://1", "IMG_1.jpg", 1000, 1_700_000_000_000L, false),
            LocalSyncItem("uri://2", "IMG_2.jpg", 2000, 1_700_000_010_000L, false),
        )
        val aSame = listOf(
            LocalSyncItem("uri://2b", "img_2.jpg", 2000, 1_700_000_010_500L, false),
            LocalSyncItem("uri://1b", "IMG_1.jpg", 1000, 1_700_000_000_900L, false),
        )
        val aDifferent = listOf(
            LocalSyncItem("uri://1", "IMG_1.jpg", 1000, 1_700_000_000_000L, false),
            LocalSyncItem("uri://2", "IMG_2.jpg", 2000, 1_700_000_010_000L, false),
            LocalSyncItem("uri://3", "IMG_3.jpg", 3000, 1_700_000_020_000L, false),
        )
        assertTrue(localSnapshotsEqual(a, aSame))
        assertFalse(localSnapshotsEqual(a, aDifferent))

        val prevRemote = listOf(
            RemoteSyncItem("a.jpg", 100, 1000L),
            RemoteSyncItem("b.jpg", 200, 2000L),
        )
        val applied = applyRemoteManifestDelta(
            previous = prevRemote,
            upserted = listOf(RemoteSyncItem("b.jpg", 250, 2500L), RemoteSyncItem("c.jpg", 300, 3000L)),
            deleted = listOf("a.jpg"),
        )
        assertEquals(listOf("b.jpg", "c.jpg"), applied.map { it.fileName })
        assertEquals(250L, applied.first { it.fileName == "b.jpg" }.size)
    }
}
