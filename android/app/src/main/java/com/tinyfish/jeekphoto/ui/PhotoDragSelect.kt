package com.tinyfish.jeekphoto.ui

import android.os.SystemClock
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.scrollBy
import androidx.compose.foundation.lazy.grid.LazyGridItemInfo
import androidx.compose.foundation.lazy.grid.LazyGridState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Modifier
import androidx.compose.ui.composed
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.unit.dp
import kotlin.math.abs
import kotlin.math.hypot
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.launch

/** Screen-space bounds of one visible selectable photo cell in a LazyVerticalGrid. */
internal data class PhotoHitBox(
    val photoIndex: Int,
    val left: Float,
    val top: Float,
    val right: Float,
    val bottom: Float,
)

/**
 * Pure range drag-selection helper: starting on an unselected item adds the dragged range on top
 * of [baseSelection]; starting on a selected item removes the range. Pulling back restores items
 * outside the active range to [baseSelection].
 */
internal fun <K> applyDragSelectionRange(
    baseSelection: Set<K>,
    anchorIndex: Int,
    currentIndex: Int,
    selectMode: Boolean,
    keyAt: (Int) -> K?,
): Set<K> {
    val result = LinkedHashSet(baseSelection)
    val from = minOf(anchorIndex, currentIndex)
    val to = maxOf(anchorIndex, currentIndex)
    for (i in from..to) {
        val key = keyAt(i) ?: continue
        if (selectMode) result.add(key) else result.remove(key)
    }
    return result
}

/**
 * Finds the photo index at ([x], [y]) among visible [boxes].
 * When [exactOnly] is true (starting a gesture), only an exact hit inside a photo cell matches.
 * While dragging ([exactOnly] = false), gaps, headers, partial row tails and out-of-bounds
 * positions map smoothly to the nearest photo cell in reading order.
 */
internal fun hitTestPhotoIndex(boxes: List<PhotoHitBox>, x: Float, y: Float, exactOnly: Boolean): Int? {
    if (boxes.isEmpty()) return null
    for (box in boxes) {
        if (x in box.left..box.right && y in box.top..box.bottom) return box.photoIndex
    }
    if (exactOnly) return null

    var minTop = Float.POSITIVE_INFINITY
    var maxBottom = Float.NEGATIVE_INFINITY
    var firstBox = boxes.first()
    var lastBox = boxes.first()
    for (box in boxes) {
        if (box.photoIndex < firstBox.photoIndex) firstBox = box
        if (box.photoIndex > lastBox.photoIndex) lastBox = box
        if (box.top < minTop) minTop = box.top
        if (box.bottom > maxBottom) maxBottom = box.bottom
    }
    if (y < minTop) return firstBox.photoIndex
    if (y > maxBottom) return lastBox.photoIndex

    var bestBox = boxes.first()
    var bestDy = Float.POSITIVE_INFINITY
    var bestDx = Float.POSITIVE_INFINITY
    for (box in boxes) {
        val dy = when {
            y < box.top -> box.top - y
            y > box.bottom -> y - box.bottom
            else -> 0f
        }
        val dx = when {
            x < box.left -> box.left - x
            x > box.right -> x - box.right
            else -> 0f
        }
        if (dy < bestDy || (dy == bestDy && dx < bestDx)) {
            bestDy = dy
            bestDx = dx
            bestBox = box
        }
    }
    return bestBox.photoIndex
}

private fun hitTestVisiblePhotos(
    gridState: LazyGridState,
    position: Offset,
    exactOnly: Boolean,
    photoIndexOf: (LazyGridItemInfo) -> Int?,
): Int? {
    val layout = gridState.layoutInfo
    val startOffset = layout.viewportStartOffset
    val boxes = ArrayList<PhotoHitBox>(layout.visibleItemsInfo.size)
    for (info in layout.visibleItemsInfo) {
        val photoIndex = photoIndexOf(info) ?: continue
        val left = info.offset.x.toFloat()
        val top = (info.offset.y - startOffset).toFloat()
        boxes.add(PhotoHitBox(photoIndex, left, top, left + info.size.width, top + info.size.height))
    }
    return hitTestPhotoIndex(boxes, position.x, position.y, exactOnly)
}

/**
 * Adds drag-to-multi-select (with top/bottom edge auto-scroll) to a [LazyVerticalGrid]:
 * - When [selecting] is true: either a horizontal drag (|dx| > |dy| past touch slop) or a
 *   long-press + drag starts range selection immediately; vertical drag continues to scroll.
 * - When [selecting] is false and [startOnLongPressWhenNotSelecting] is true: long-pressing a photo
 *   enters selection mode and keeps tracking if the user drags without lifting their finger.
 */
fun Modifier.photoDragSelect(
    gridState: LazyGridState,
    enabled: Boolean,
    selecting: Boolean,
    startOnLongPressWhenNotSelecting: Boolean,
    photoIndexOf: (LazyGridItemInfo) -> Int?,
    isSelected: (Int) -> Boolean,
    onDragStart: (anchorIndex: Int, selectMode: Boolean) -> Unit,
    onDragRangeChanged: (anchorIndex: Int, currentIndex: Int, selectMode: Boolean) -> Unit,
    onDragEnd: () -> Unit = {},
): Modifier = composed {
    val currentEnabled by rememberUpdatedState(enabled)
    val currentSelecting by rememberUpdatedState(selecting)
    val currentStartOnLongPress by rememberUpdatedState(startOnLongPressWhenNotSelecting)
    val currentPhotoIndexOf by rememberUpdatedState(photoIndexOf)
    val currentIsSelected by rememberUpdatedState(isSelected)
    val currentOnDragStart by rememberUpdatedState(onDragStart)
    val currentOnDragRangeChanged by rememberUpdatedState(onDragRangeChanged)
    val currentOnDragEnd by rememberUpdatedState(onDragEnd)
    val haptic = LocalHapticFeedback.current
    val density = LocalDensity.current
    val edgeZonePx = with(density) { 72.dp.toPx() }
    val maxScrollSpeedPx = with(density) { 1200.dp.toPx() }

    pointerInput(gridState) {
        coroutineScope {
            awaitEachGesture {
                val down = awaitFirstDown(requireUnconsumed = true, pass = PointerEventPass.Initial)
                if (!currentEnabled) return@awaitEachGesture
                val activeSelecting = currentSelecting
                if (!activeSelecting && !currentStartOnLongPress) return@awaitEachGesture

                val anchorIndex = hitTestVisiblePhotos(gridState, down.position, exactOnly = true, currentPhotoIndexOf)
                    ?: return@awaitEachGesture

                val touchSlop = viewConfiguration.touchSlop
                val deadline = SystemClock.uptimeMillis() + viewConfiguration.longPressTimeoutMillis
                var activated = false
                var activatedByLongPress = false
                var lastPosition = down.position

                while (true) {
                    val remaining = deadline - SystemClock.uptimeMillis()
                    if (remaining <= 0L) {
                        activated = true
                        activatedByLongPress = true
                        break
                    }
                    val event = withTimeoutOrNull(remaining) { awaitPointerEvent(PointerEventPass.Initial) }
                    if (event == null) {
                        activated = true
                        activatedByLongPress = true
                        break
                    }
                    if (event.changes.count { it.pressed } >= 2) return@awaitEachGesture
                    val change = event.changes.firstOrNull { it.id == down.id } ?: return@awaitEachGesture
                    if (!change.pressed || change.isConsumed) return@awaitEachGesture

                    val dx = abs(change.position.x - down.position.x)
                    val dy = abs(change.position.y - down.position.y)
                    if (hypot(dx, dy) > touchSlop) {
                        if (activeSelecting && dx > dy) {
                            change.consume()
                            lastPosition = change.position
                            activated = true
                            break
                        } else {
                            return@awaitEachGesture
                        }
                    }
                }

                if (!activated) return@awaitEachGesture

                val selectMode = !currentIsSelected(anchorIndex)
                haptic.performHapticFeedback(
                    if (activatedByLongPress) HapticFeedbackType.LongPress else HapticFeedbackType.TextHandleMove,
                )
                currentOnDragStart(anchorIndex, selectMode)

                var lastTarget = anchorIndex
                fun updateAt(position: Offset) {
                    val target = hitTestVisiblePhotos(gridState, position, exactOnly = false, currentPhotoIndexOf) ?: return
                    if (target != lastTarget) {
                        lastTarget = target
                        currentOnDragRangeChanged(anchorIndex, target, selectMode)
                    }
                }

                if (!activatedByLongPress) {
                    updateAt(lastPosition)
                }

                val autoScrollJob = launch {
                    var lastFrameNanos = 0L
                    while (true) {
                        val frameNanos = withFrameNanos { it }
                        val dt = if (lastFrameNanos == 0L) 0f else ((frameNanos - lastFrameNanos) / 1_000_000_000f).coerceIn(0f, 0.1f)
                        lastFrameNanos = frameNanos
                        if (dt <= 0f) continue

                        val viewportHeight = size.height.toFloat()
                        if (viewportHeight <= 0f) continue
                        val y = lastPosition.y
                        val velocity = when {
                            y < edgeZonePx -> {
                                val fraction = ((edgeZonePx - y) / edgeZonePx).coerceIn(0f, 1.5f)
                                -maxScrollSpeedPx * (0.2f + 0.8f * fraction)
                            }
                            y > viewportHeight - edgeZonePx -> {
                                val fraction = ((y - (viewportHeight - edgeZonePx)) / edgeZonePx).coerceIn(0f, 1.5f)
                                maxScrollSpeedPx * (0.2f + 0.8f * fraction)
                            }
                            else -> 0f
                        }
                        if (abs(velocity) > 1f) {
                            val scrolled = gridState.scrollBy(velocity * dt)
                            if (abs(scrolled) > 0.5f) {
                                updateAt(lastPosition)
                            }
                        }
                    }
                }

                try {
                    while (true) {
                        val event = awaitPointerEvent(PointerEventPass.Initial)
                        val change = event.changes.firstOrNull { it.id == down.id } ?: break
                        change.consume()
                        if (!change.pressed) break
                        lastPosition = change.position
                        updateAt(lastPosition)
                    }
                } finally {
                    autoScrollJob.cancel()
                    currentOnDragEnd()
                }
            }
        }
    }
}

/** Diff-applies [desired] into a Compose [MutableMap] without clearing untouched entries. */
internal fun <K, V> syncSelectionMap(target: MutableMap<K, V>, desired: Map<K, V>) {
    val toRemove = target.keys.filter { it !in desired }
    toRemove.forEach { target.remove(it) }
    for ((k, v) in desired) {
        if (target[k] != v) target[k] = v
    }
}
