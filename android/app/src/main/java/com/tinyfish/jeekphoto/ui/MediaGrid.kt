package com.tinyfish.jeekphoto.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.calculateZoom
import androidx.compose.foundation.gestures.detectVerticalDragGestures
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyGridScope
import androidx.compose.foundation.lazy.grid.LazyGridState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.dp
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.MediaItem
import kotlin.math.roundToInt
import kotlinx.coroutines.launch

/** Photo columns of every grid; pinching any grid changes it for all of them, and it is remembered. */
object GridColumns {
    val steps = listOf(3, 4, 5, 7)

    var count by mutableIntStateOf(4)

    fun set(columns: Int) {
        count = columns
        JeekPhotoApp.instance.scope.launch { JeekPhotoApp.instance.settings.setGridColumns(columns) }
    }

    /** Width the chosen count is for (a phone held upright); wider screens get proportionally more. */
    private val BaseWidth = 420.dp

    fun forWidth(width: Dp): Int = (count * (width / BaseWidth)).roundToInt().coerceAtLeast(count)
}

/** Two-finger pinch switches between 3, 4, 5 and 7 columns; single-finger scrolling is untouched. */
fun Modifier.pinchToChangeColumns(): Modifier = pointerInput(Unit) {
    val steps = GridColumns.steps
    awaitEachGesture {
        awaitFirstDown(requireUnconsumed = false)
        var zoom = 1f
        do {
            val event = awaitPointerEvent()
            if (event.changes.count { it.pressed } >= 2) {
                zoom *= event.calculateZoom()
                val current = steps.indexOf(GridColumns.count).let { if (it < 0) 1 else it }
                when {
                    zoom > 1.25f && current > 0 -> {
                        GridColumns.set(steps[current - 1]); return@awaitEachGesture
                    }
                    zoom < 0.8f && current < steps.lastIndex -> {
                        GridColumns.set(steps[current + 1]); return@awaitEachGesture
                    }
                }
                event.changes.forEach { it.consume() }
            }
        } while (event.changes.any { it.pressed })
    }
}

/** [items] split into runs taken on the same day, for grids that put the date over each day. */
class DaySections(val items: List<MediaItem>) {
    val days: List<String>

    /** Index in [items] of each day's first item, then the end. */
    private val starts: IntArray

    init {
        val days = mutableListOf<String>()
        val starts = mutableListOf<Int>()
        items.forEachIndexed { index, item ->
            val day = item.takenAt.take(10)
            if (days.lastOrNull() != day) {
                days += day
                starts += index
            }
        }
        starts += items.size
        this.days = days
        this.starts = starts.toIntArray()
    }

    fun start(section: Int) = starts[section]

    fun count(section: Int) = starts[section + 1] - starts[section]

    /** The day shown [offset] grid items after the first header (each day is a header and its cells). */
    fun dayAt(offset: Int): String? {
        if (offset < 0 || offset >= days.size + items.size) return null
        var low = 0
        var high = days.size - 1
        while (low < high) {
            val mid = (low + high + 1) / 2
            if (starts[mid] + mid <= offset) low = mid else high = mid - 1
        }
        return days[low]
    }

    /** The index in [items] for a grid item [offset] after the first header, or null for a day header. */
    fun itemIndexAt(offset: Int): Int? {
        if (offset < 0 || offset >= days.size + items.size) return null
        var low = 0
        var high = days.size - 1
        while (low < high) {
            val mid = (low + high + 1) / 2
            if (starts[mid] + mid <= offset) low = mid else high = mid - 1
        }
        val headerOffset = starts[low] + low
        return if (offset == headerOffset) null else offset - low - 1
    }
}

/** A header with the date and count over each day's cells; [cell] gets the index in the items. */
fun LazyGridScope.daySections(sections: DaySections, keyPrefix: String, span: Int = 1, cell: @Composable (index: Int) -> Unit) {
    sections.days.forEachIndexed { section, day ->
        val start = sections.start(section)
        val count = sections.count(section)
        item(key = "${keyPrefix}h$section$day", span = { GridItemSpan(maxLineSpan) }) {
            SectionHeader("${formatDay(day)}  $count 项")
        }
        items(count, key = { "$keyPrefix${sections.items[start + it].id}" }, span = { GridItemSpan(span) }) { cell(start + it) }
    }
}

/**
 * The fast scroller on the right edge of a grid, shown once the grid is longer than the screen.
 * [labelAt] names the place of a grid item index, shown next to the thumb while dragging.
 */
@Composable
fun BoxScope.GridScrollbar(state: LazyGridState, bottomPadding: Dp = 0.dp, labelAt: (Int) -> String? = { null }) {
    val scrollable by remember(state) { derivedStateOf { state.canScrollForward || state.canScrollBackward } }
    if (!scrollable) return
    val scope = rememberCoroutineScope()
    // The first visible item runs from 0 to the total less a screenful.
    fun range(): Int = with(state.layoutInfo) { (totalItemsCount - visibleItemsInfo.size).coerceAtLeast(1) }
    fun target(fraction: Float) = (fraction * range()).roundToInt().coerceIn(0, (state.layoutInfo.totalItemsCount - 1).coerceAtLeast(0))
    FastScroller(
        scrollFraction = { state.firstVisibleItemIndex.toFloat() / range() },
        labelAt = { labelAt(target(it)) },
        onScrollTo = { scope.launch { state.scrollToItem(target(it)) } },
        modifier = Modifier.align(Alignment.CenterEnd).padding(bottom = bottomPadding),
    )
}

/** Width of the fast scroller's draggable strip along the right edge. */
val FastScrollerStripWidth = 28.dp

/** A draggable thumb on the right edge; while dragging it shows where it is (the day or month). */
@Composable
fun FastScroller(
    scrollFraction: () -> Float,
    labelAt: (Float) -> String?,
    onScrollTo: (Float) -> Unit,
    modifier: Modifier = Modifier,
) {
    var dragging by remember { mutableStateOf(false) }
    var dragFraction by remember { mutableStateOf(0f) }
    val currentScrollFraction by rememberUpdatedState(scrollFraction)
    val position by remember { derivedStateOf { currentScrollFraction().coerceIn(0f, 1f) } }
    val density = LocalDensity.current
    BoxWithConstraints(modifier.fillMaxHeight().width(160.dp).testTag("fastScroller")) {
        val trackHeight = constraints.maxHeight.toFloat()
        val thumbHeight = with(density) { 48.dp.toPx() }
        val fraction = if (dragging) dragFraction else position
        val thumbY = (fraction * (trackHeight - thumbHeight)).coerceIn(0f, trackHeight - thumbHeight)
        Box(
            Modifier
                .fillMaxHeight()
                .width(FastScrollerStripWidth)
                .align(Alignment.CenterEnd)
                .pointerInput(Unit) {
                    detectVerticalDragGestures(
                        onDragStart = { offset ->
                            dragging = true
                            dragFraction = (offset.y / trackHeight).coerceIn(0f, 1f)
                            onScrollTo(dragFraction)
                        },
                        onDragEnd = { dragging = false },
                        onDragCancel = { dragging = false },
                    ) { change, _ ->
                        dragFraction = (change.position.y / trackHeight).coerceIn(0f, 1f)
                        onScrollTo(dragFraction)
                    }
                }
        ) {
            Box(
                Modifier
                    .offset { IntOffset(0, thumbY.roundToInt()) }
                    .align(Alignment.TopEnd)
                    .padding(end = 2.dp)
                    .width(6.dp)
                    .height(48.dp)
                    .background(MaterialTheme.colorScheme.primary.copy(alpha = if (dragging) 0.9f else 0.5f), RoundedCornerShape(3.dp))
            )
        }
        val label = if (dragging) labelAt(dragFraction) else null
        if (label != null) {
            Text(
                label,
                color = MaterialTheme.colorScheme.onPrimary,
                style = MaterialTheme.typography.labelLarge,
                modifier = Modifier
                    .offset { IntOffset(-with(density) { 24.dp.roundToPx() }, thumbY.roundToInt()) }
                    .align(Alignment.TopEnd)
                    .background(MaterialTheme.colorScheme.primary, RoundedCornerShape(8.dp))
                    .padding(horizontal = 10.dp, vertical = 6.dp),
            )
        }
    }
}
