package com.tinyfish.jeekphoto.data

import com.tinyfish.jeekphoto.api.models.SyncCategory
import java.io.File
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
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

    @Test
    fun respectsSendOnlyAndReceiveOnlyDirectionsAndFoldsRenames() = runBlocking {
        val t = 1_733_300_000_000L
        val baseline = mapOf(
            "a.jpg" to SyncBaselineEntry("a.jpg", 100, t, t, t),
            "b.jpg" to SyncBaselineEntry("b.jpg", 200, t, t, t),
        )

        // SEND_ONLY: never downloads PC-only files, never deletes PC when phone deletes a.jpg.
        val sendOnly = planCategorySync(
            localFiles = listOf(
                LocalSyncItem("uri://b", "b.jpg", 200, t, false),
                LocalSyncItem("uri://c", "c.jpg", 300, t, false),
            ),
            remoteFiles = listOf(
                RemoteSyncItem("a.jpg", 100, t),
                RemoteSyncItem("b.jpg", 200, t),
                RemoteSyncItem("pc_only.jpg", 400, t),
            ),
            baseline = baseline,
            direction = SyncDirection.SEND_ONLY,
        )
        assertTrue(sendOnly.none { it is SyncAction.DeleteRemote || it is SyncAction.Download })
        assertTrue(sendOnly.any { it is SyncAction.Upload && it.fileName == "c.jpg" })
        assertTrue(sendOnly.any { it is SyncAction.PruneBaseline && it.fileName == "a.jpg" })

        // RECEIVE_ONLY: downloads PC-only files and mirrors PC deletes, never uploads phone-only files.
        val recvOnly = planCategorySync(
            localFiles = listOf(
                LocalSyncItem("uri://a", "a.jpg", 100, t, false),
                LocalSyncItem("uri://b", "b.jpg", 200, t, false),
                LocalSyncItem("uri://phone_only", "phone_only.jpg", 300, t, false),
            ),
            remoteFiles = listOf(
                RemoteSyncItem("a.jpg", 100, t),
                RemoteSyncItem("pc_new.jpg", 400, t),
            ),
            baseline = baseline,
            direction = SyncDirection.RECEIVE_ONLY,
        )
        assertTrue(recvOnly.none { it is SyncAction.Upload || it is SyncAction.DeleteRemote })
        assertTrue(recvOnly.any { it is SyncAction.DeleteLocal && it.fileName == "b.jpg" })
        assertTrue(recvOnly.any { it is SyncAction.Download && it.fileName == "pc_new.jpg" })

        // Rename folding: same-size DeleteRemote + Upload with matching fingerprint -> RenameRemote!
        val rawRename = planCategorySync(
            localFiles = listOf(
                LocalSyncItem("uri://a2", "renamed.jpg", 100, t, false),
                LocalSyncItem("uri://b", "b.jpg", 200, t, false),
            ),
            remoteFiles = listOf(
                RemoteSyncItem("a.jpg", 100, t),
                RemoteSyncItem("b.jpg", 200, t),
            ),
            baseline = baseline,
            direction = SyncDirection.SEND_RECEIVE,
        )
        val folded = foldSyncRenames(
            actions = rawRename,
            localFingerprintOf = { if (it.fileName == "renamed.jpg") "100:deadbeef" else null },
            remoteFingerprintOf = { if (it.fileName == "a.jpg") "100:deadbeef" else null },
        )
        assertEquals(1, folded.size)
        val rr = folded[0] as SyncAction.RenameRemote
        assertEquals("a.jpg", rr.fromRemote.fileName)
        assertEquals("renamed.jpg", rr.toLocal.fileName)

        // Fingerprint determinism on large byte arrays (> 128 KiB).
        val large = ByteArray(200_000) { (it % 251).toByte() }
        val fp1 = SyncFingerprint.compute(large)
        assertTrue(fp1.startsWith("200000:"))
        assertEquals("200000:".length + 32, fp1.length)
        assertEquals(fp1, SyncFingerprint.compute(large))

        // Inline SSE delta staging: stages without advancing persisted revision until consumed.
        val file = File.createTempFile("sync-store-inline", ".json")
        file.delete()
        try {
            val store = PhotoSyncStore(file, { _, _, _, _ -> }, { _, _ -> }, {})
            store.updateCategoryCheckpoints(
                deviceId = "dev1",
                category = SyncCategory.PHOTOS,
                directoryKey = "KEY_1",
                remoteRevision = 5L,
                localMediaToken = "tok:1",
                localFiles = emptyList(),
                remoteFiles = listOf(RemoteSyncItem("old.jpg", 100, t)),
            )
            val staged = store.stageInlineRemoteDelta(
                "dev1",
                RemoteSyncChangeEvent(
                    category = SyncCategory.PHOTOS,
                    revision = 6L,
                    baseRevision = 5L,
                    hasInlineDelta = true,
                    upserted = listOf(RemoteSyncItem("new.jpg", 200, t)),
                    deleted = listOf("old.jpg"),
                ),
            )
            assertTrue(staged)
            // Persisted revision stays 5 until worker finishes!
            assertEquals(5L, store.lastRemoteRevision("dev1", SyncCategory.PHOTOS))
            val consumed = store.consumeStagedRemoteSnapshot(SyncCategory.PHOTOS, "KEY_1", 6L)
            assertNotNull(consumed)
            assertEquals(listOf("new.jpg"), consumed!!.map { it.fileName })
        } finally {
            file.delete()
        }
    }
}
