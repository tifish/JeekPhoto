package com.tinyfish.jeekphoto.ui

import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.api.models.SyncCategoryConfig
import com.tinyfish.jeekphoto.data.LiveRemoteCategory
import com.tinyfish.jeekphoto.data.PhotoSyncStore
import java.io.File
import java.nio.file.Files
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class SyncCategoryStateTest {
    @Test
    fun inspectPcCategory_distinguishes_unconfigured_error_and_ready() {
        val unconfigured = inspectPcCategory(
            SyncCategoryConfig(
                category = SyncCategory.PHOTOS,
                configured = false,
                directoryKey = "",
                directoryExists = false,
                revision = 0L,
                markerValid = false,
            ),
        )
        assertEquals(PcCategoryStateKind.UNCONFIGURED, unconfigured.kind)
        assertTrue(unconfigured.message.contains("未设置"))

        val missingDir = inspectPcCategory(
            SyncCategoryConfig(
                category = SyncCategory.PHOTOS,
                configured = true,
                directoryKey = "k1",
                directoryExists = false,
                revision = 0L,
                markerValid = false,
            ),
        )
        assertEquals(PcCategoryStateKind.ERROR, missingDir.kind)

        val missingMarker = inspectPcCategory(
            SyncCategoryConfig(
                category = SyncCategory.SCREENSHOTS,
                configured = true,
                directoryKey = "k2",
                directoryExists = true,
                revision = 1L,
                markerValid = false,
            ),
        )
        assertEquals(PcCategoryStateKind.ERROR, missingMarker.kind)

        val ready = inspectPcCategory(
            SyncCategoryConfig(
                category = SyncCategory.PHOTOS,
                configured = true,
                directoryKey = "k1",
                directoryExists = true,
                revision = 3L,
                markerValid = true,
            ),
        )
        assertEquals(PcCategoryStateKind.READY, ready.kind)
    }

    @Test
    fun setLiveRemoteCategories_increments_liveConfigVersion() {
        val dir = Files.createTempDirectory("jeekphoto-sync-cfg").toFile()
        try {
            val store = PhotoSyncStore(
                storageFile = File(dir, "state.json"),
                scheduleOneTime = { _, _, _, _ -> },
                scheduleWatch = { _, _ -> },
                cancelWork = {},
            )
            assertEquals(0L, store.liveConfigVersion.value)
            store.setLiveRemoteCategories(
                listOf(
                    LiveRemoteCategory(SyncCategory.PHOTOS, configured = false, directoryExists = false, directoryKey = "", revision = 0L),
                ),
                phoneSyncEnabled = true,
            )
            assertEquals(1L, store.liveConfigVersion.value)
        } finally {
            dir.deleteRecursively()
        }
    }
}
