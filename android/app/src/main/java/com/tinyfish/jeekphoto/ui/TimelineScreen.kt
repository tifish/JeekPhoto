package com.tinyfish.jeekphoto.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.calculateZoom
import androidx.compose.foundation.gestures.detectVerticalDragGestures
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Row
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.DownloadForOffline
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.ui.platform.LocalContext
import com.tinyfish.jeekphoto.offline.OfflineKind
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.pulltorefresh.PullToRefreshBox
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.dp
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.api.models.DayBucket
import com.tinyfish.jeekphoto.net.ServerConnection
import kotlin.math.roundToInt
import kotlinx.coroutines.launch

/**
 * The whole library by day. The day list (with counts) is fetched up front so the grid can be
 * laid out at once; items are fetched a month at a time when one of the month's cells (or a
 * viewer page) first needs them.
 */
class TimelineViewModel(private val connection: ServerConnection, val favoritesOnly: Boolean = false) : ViewModel(), MediaSource {
    var days by mutableStateOf<List<DayBucket>>(emptyList())
        private set
    var error by mutableStateOf<String?>(null)
        private set
    var loading by mutableStateOf(false)
        private set

    /** Items of each loaded month, split by day ("yyyy-MM-dd"). */
    private val loadedDays = mutableStateMapOf<String, List<MediaItem>>()
    // Snapshot state, so cells waiting for a month recompose when it arrives.
    private val loadedMonths = mutableStateMapOf<String, Boolean>()
    private val requested = mutableSetOf<String>()

    /** Items picked with a long press, to keep offline together. */
    val selection = mutableStateMapOf<Long, MediaItem>()

    fun toggle(item: MediaItem) {
        if (selection.remove(item.id) == null) selection[item.id] = item
    }

    /** Index of the first item of each day in the flattened timeline. */
    private var starts = IntArray(0)

    override val count: Int get() = days.sumOf { it.count }

    /** [Favorites.changes] when the list was loaded; a favorites-only list reloads after later changes. */
    var loadedChanges = -1
        private set

    /** Leaves the parameter out unless filtering, so the unfiltered URLs (and their offline copies) stay the same. */
    private val favoritesParam get() = if (favoritesOnly) true else null

    init {
        refresh()
    }

    fun refresh() {
        viewModelScope.launch {
            loading = true
            val changes = Favorites.changes
            try {
                val response = connection.timeline.getDays(favoritesParam)
                if (response.isSuccessful) {
                    val newDays = response.body()?.days ?: emptyList()
                    starts = IntArray(newDays.size).also { array ->
                        var total = 0
                        newDays.forEachIndexed { index, day -> array[index] = total; total += day.count }
                    }
                    loadedDays.clear()
                    loadedMonths.clear()
                    requested.clear()
                    days = newDays
                    error = null
                    loadedChanges = changes
                } else {
                    error = "加载失败（HTTP ${response.code()}）"
                }
            } catch (e: Exception) {
                error = "无法连接服务器 ${connection.config.serverName}，下拉可以重试。"
            } finally {
                loading = false
            }
        }
    }

    /** A day's items, or null while its month is loading. */
    fun itemsOf(day: String): List<MediaItem>? {
        val month = day.take(7)
        if (loadedMonths[month] != true) {
            request(month)
            return null
        }
        return loadedDays[day] ?: emptyList()
    }

    /** All items of a day, fetched if needed (for keeping it offline). */
    suspend fun fetchDay(day: String): List<MediaItem> =
        itemsOf(day) ?: (runCatching { connection.timeline.getMonthMedia(day.take(7), favoritesParam).body()?.items }.getOrNull()
            ?.filter { it.takenAt.startsWith(day) } ?: emptyList())

    override fun itemAt(index: Int): MediaItem? {
        if (days.isEmpty() || index < 0) return null
        var dayIndex = starts.binarySearch(index)
        if (dayIndex < 0) dayIndex = -dayIndex - 2
        val day = days.getOrNull(dayIndex) ?: return null
        return itemsOf(day.day)?.getOrNull(index - starts[dayIndex])
    }

    /** Position of a day's first item in the flattened timeline. */
    fun startOf(day: String): Int = days.indexOfFirst { it.day == day }.let { if (it < 0) 0 else starts[it] }

    private fun request(month: String) {
        if (!requested.add(month)) return
        viewModelScope.launch {
            try {
                val response = connection.timeline.getMonthMedia(month, favoritesParam)
                if (response.isSuccessful) {
                    // Newest first within the month, so each day's slice keeps the timeline order.
                    (response.body()?.items ?: emptyList()).groupBy { it.takenAt.take(10) }.forEach { (day, items) -> loadedDays[day] = items }
                    loadedMonths[month] = true
                } else {
                    requested.remove(month)
                }
            } catch (_: Exception) {
                requested.remove(month)
            }
        }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun TimelineContent(model: TimelineViewModel, onOpenViewer: () -> Unit, modifier: Modifier = Modifier) {
    val app = JeekPhotoApp.instance
    val context = LocalContext.current
    val columns by app.settings.timelineColumns.collectAsState(initial = 4)
    val scope = rememberCoroutineScope()
    val gridState = rememberLazyGridState()
    val days = model.days
    LaunchedEffect(model, Favorites.changes) { if (model.favoritesOnly && model.loadedChanges >= 0 && model.loadedChanges != Favorites.changes) model.refresh() }

    // Grid index of each day's header: one header item followed by the day's cells.
    val headerIndexes = remember(days) {
        var index = 0
        days.map { day -> index.also { index += 1 + day.count } }
    }
    val totalItems = headerIndexes.lastOrNull()?.let { it + 1 + days.last().count } ?: 0

    PullToRefreshBox(isRefreshing = model.loading && days.isNotEmpty(), onRefresh = model::refresh, modifier = modifier.fillMaxSize()) {
        when {
            days.isEmpty() && model.error != null -> CenterMessage(model.error!!)
            days.isEmpty() && model.loading -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
            days.isEmpty() -> CenterMessage(if (model.favoritesOnly) "还没有收藏。在大图里点星标收藏照片。" else "还没有照片。")
            else -> Box(Modifier.fillMaxSize()) {
                LazyVerticalGrid(
                    columns = GridCells.Fixed(columns),
                    state = gridState,
                    modifier = Modifier
                        .fillMaxSize()
                        .testTag("timelineGrid")
                        .pinchToChangeColumns(columns) { scope.launch { app.settings.setTimelineColumns(it) } },
                ) {
                    days.forEach { day ->
                        item(key = "h${day.day}", span = { GridItemSpan(maxLineSpan) }) {
                            // Keep the button clear of the fast scroller's strip, which takes taps on the right edge.
                            Row(Modifier.padding(end = FastScrollerStripWidth), verticalAlignment = Alignment.CenterVertically) {
                                SectionHeader("${formatDay(day.day)}  ${day.count} 项", Modifier.weight(1f))
                                IconButton(onClick = {
                                    scope.launch {
                                        keepOffline(context, OfflineKind.DAY, formatDay(day.day), "", model.fetchDay(day.day))
                                    }
                                }, modifier = Modifier.testTag("keepDay_${day.day}")) {
                                    Icon(Icons.Default.DownloadForOffline, contentDescription = "离线保存这一天", tint = MaterialTheme.colorScheme.onSurfaceVariant)
                                }
                            }
                        }
                        items(day.count, key = { "${day.day}/$it" }) { index ->
                            val item = model.itemsOf(day.day)?.getOrNull(index)
                            MediaCell(
                                item,
                                selected = item != null && model.selection.containsKey(item.id),
                                onClick = {
                                    if (model.selection.isNotEmpty()) {
                                        item?.let(model::toggle)
                                    } else {
                                        ViewerSession.source = model
                                        ViewerSession.startIndex = model.startOf(day.day) + index
                                        onOpenViewer()
                                    }
                                },
                                onLongClick = { item?.let(model::toggle) },
                            )
                        }
                    }
                }
                FastScroller(
                    totalItems = totalItems,
                    firstVisible = { gridState.firstVisibleItemIndex },
                    labelAt = { fraction ->
                        val target = (fraction * totalItems).toInt()
                        val dayIndex = headerIndexes.indexOfLast { it <= target }.coerceAtLeast(0)
                        formatMonth(days[dayIndex].day.take(7))
                    },
                    onScrollTo = { fraction ->
                        val target = (fraction * totalItems).toInt()
                        val dayIndex = headerIndexes.indexOfLast { it <= target }.coerceAtLeast(0)
                        scope.launch { gridState.scrollToItem(headerIndexes[dayIndex]) }
                    },
                    modifier = Modifier.align(Alignment.CenterEnd),
                )
            }
        }
    }
}

/** Two-finger pinch switches between 3, 4, 5 and 7 columns; single-finger scrolling is untouched. */
fun Modifier.pinchToChangeColumns(columns: Int, onChange: (Int) -> Unit): Modifier = pointerInput(columns) {
    val steps = listOf(3, 4, 5, 7)
    awaitEachGesture {
        awaitFirstDown(requireUnconsumed = false)
        var zoom = 1f
        do {
            val event = awaitPointerEvent()
            if (event.changes.count { it.pressed } >= 2) {
                zoom *= event.calculateZoom()
                val current = steps.indexOf(columns).let { if (it < 0) 1 else it }
                when {
                    zoom > 1.25f && current > 0 -> {
                        onChange(steps[current - 1]); return@awaitEachGesture
                    }
                    zoom < 0.8f && current < steps.lastIndex -> {
                        onChange(steps[current + 1]); return@awaitEachGesture
                    }
                }
                event.changes.forEach { it.consume() }
            }
        } while (event.changes.any { it.pressed })
    }
}

/** A draggable thumb on the right edge that jumps by month and shows the month while dragging. */
/** Width of the fast scroller's draggable strip along the right edge. */
val FastScrollerStripWidth = 28.dp

@Composable
fun FastScroller(
    totalItems: Int,
    firstVisible: () -> Int,
    labelAt: (Float) -> String,
    onScrollTo: (Float) -> Unit,
    modifier: Modifier = Modifier,
) {
    var dragging by remember { mutableStateOf(false) }
    var dragFraction by remember { mutableStateOf(0f) }
    val scrollFraction by remember { derivedStateOf { if (totalItems == 0) 0f else firstVisible().toFloat() / totalItems } }
    val density = LocalDensity.current
    BoxWithConstraints(modifier.fillMaxHeight().width(160.dp).testTag("fastScroller")) {
        val trackHeight = constraints.maxHeight.toFloat()
        val thumbHeight = with(density) { 48.dp.toPx() }
        val fraction = if (dragging) dragFraction else scrollFraction
        val thumbY = (fraction * (trackHeight - thumbHeight)).coerceIn(0f, trackHeight - thumbHeight)
        Box(
            Modifier
                .fillMaxHeight()
                .width(FastScrollerStripWidth)
                .align(Alignment.CenterEnd)
                .pointerInput(totalItems) {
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
        if (dragging) {
            Text(
                labelAt(dragFraction),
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
