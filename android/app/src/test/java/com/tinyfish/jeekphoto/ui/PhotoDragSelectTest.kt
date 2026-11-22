package com.tinyfish.jeekphoto.ui

import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.api.models.MediaKind
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class PhotoDragSelectTest {
    private val keys = listOf("a", "b", "c", "d", "e", "f")

    @Test
    fun dragSelectForwardBackwardAndPullBack() {
        val base = setOf("a")
        val forward = applyDragSelectionRange(base, anchorIndex = 2, currentIndex = 4, selectMode = true) { keys.getOrNull(it) }
        assertEquals(setOf("a", "c", "d", "e"), forward)

        val pulledBack = applyDragSelectionRange(base, anchorIndex = 2, currentIndex = 3, selectMode = true) { keys.getOrNull(it) }
        assertEquals(setOf("a", "c", "d"), pulledBack)

        val reversed = applyDragSelectionRange(base, anchorIndex = 2, currentIndex = 1, selectMode = true) { keys.getOrNull(it) }
        assertEquals(setOf("a", "b", "c"), reversed)
    }

    @Test
    fun dragDeselectRemovesRangeAndPullBackRestores() {
        val base = setOf("a", "b", "c", "d", "e")
        val removed = applyDragSelectionRange(base, anchorIndex = 1, currentIndex = 3, selectMode = false) { keys.getOrNull(it) }
        assertEquals(setOf("a", "e"), removed)

        val pulledBack = applyDragSelectionRange(base, anchorIndex = 1, currentIndex = 2, selectMode = false) { keys.getOrNull(it) }
        assertEquals(setOf("a", "d", "e"), pulledBack)
    }

    @Test
    fun hitTestPhotoIndexHandlesExactGapsPartialRowsAndEdges() {
        // Row 0 (day 1, partial row of 2 items): cells 0, 1
        // Header gap at y = 100..150
        // Row 1 (day 2, 3 items): cells 2, 3, 4
        val boxes = listOf(
            PhotoHitBox(0, 0f, 0f, 98f, 98f),
            PhotoHitBox(1, 100f, 0f, 198f, 98f),
            PhotoHitBox(2, 0f, 150f, 98f, 248f),
            PhotoHitBox(3, 100f, 150f, 198f, 248f),
            PhotoHitBox(4, 200f, 150f, 298f, 248f),
        )

        // Exact hits
        assertEquals(0, hitTestPhotoIndex(boxes, 50f, 50f, exactOnly = true))
        assertEquals(4, hitTestPhotoIndex(boxes, 250f, 200f, exactOnly = true))

        // Gaps / headers / partial row tail must NOT start a drag
        assertNull(hitTestPhotoIndex(boxes, 250f, 50f, exactOnly = true))
        assertNull(hitTestPhotoIndex(boxes, 50f, 125f, exactOnly = true))

        // While dragging (exactOnly = false):
        // Right of partial row -> last item in that row (1)
        assertEquals(1, hitTestPhotoIndex(boxes, 250f, 50f, exactOnly = false))
        // Upper half of header -> nearest row above (cell 0 at x=50)
        assertEquals(0, hitTestPhotoIndex(boxes, 50f, 110f, exactOnly = false))
        // Lower half of header -> nearest row below (cell 3 at x=150)
        assertEquals(3, hitTestPhotoIndex(boxes, 150f, 140f, exactOnly = false))
        // Above top -> first visible item
        assertEquals(0, hitTestPhotoIndex(boxes, 250f, -20f, exactOnly = false))
        // Below bottom -> last visible item
        assertEquals(4, hitTestPhotoIndex(boxes, 10f, 300f, exactOnly = false))
    }

    @Test
    fun daySectionsItemIndexAtMapsHeadersToNullAndItemsToFlatIndex() {
        fun item(id: Long, day: String) = MediaItem(
            id = id,
            kind = MediaKind.PHOTO,
            width = 100,
            height = 100,
            takenAt = "${day}T10:00:00",
            durationMs = 0,
            version = 1,
            hdr = false,
            propertySize = 1000,
            imageRev = 0,
            favorite = false,
        )

        val sections = DaySections(
            listOf(
                item(1, "2026-08-12"),
                item(2, "2026-08-12"),
                item(3, "2026-08-12"),
                item(4, "2026-08-11"),
                item(5, "2026-08-11"),
            )
        )

        assertNull(sections.itemIndexAt(-1))
        assertNull(sections.itemIndexAt(0)) // day 0 header
        assertEquals(0, sections.itemIndexAt(1))
        assertEquals(1, sections.itemIndexAt(2))
        assertEquals(2, sections.itemIndexAt(3))
        assertNull(sections.itemIndexAt(4)) // day 1 header
        assertEquals(3, sections.itemIndexAt(5))
        assertEquals(4, sections.itemIndexAt(6))
        assertNull(sections.itemIndexAt(7))
    }

    @Test
    fun syncSelectionMapDiffAppliesMinimalChanges() {
        val target = mutableMapOf(1L to "a", 2L to "b", 3L to "c")
        syncSelectionMap(target, mapOf(2L to "b", 3L to "c", 4L to "d"))
        assertEquals(mapOf(2L to "b", 3L to "c", 4L to "d"), target)
    }
}
