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
import com.tinyfish.jeekphoto.api.models.MonthBucket
import com.tinyfish.jeekphoto.net.ServerConnection
import kotlin.math.roundToInt
import kotlinx.coroutines.launch

/**
 * The whole library by month. Only the month list is fetched up front; each month's items
 * are fetched when one of its cells (or a viewer page) first needs them.
 */
class TimelineViewModel(private val connection: ServerConnection) : ViewModel(), MediaSource {
    var months by mutableStateOf<List<MonthBucket>>(emptyList())
        private set
    var error by mutableStateOf<String?>(null)
        private set
    var loading by mutableStateOf(false)
        private set

    private val loaded = mutableStateMapOf<String, List<MediaItem>>()

    /** Items picked with a long press, to keep offline together. */
    val selection = mutableStateMapOf<Long, MediaItem>()

    fun toggle(item: MediaItem) {
        if (selection.remove(item.id) == null) selection[item.id] = item
    }

    /** All items of a month, fetched if needed. */
    suspend fun fetchMonth(month: String): List<MediaItem> =
        loaded[month] ?: (runCatching { connection.timeline.getMonthMedia(month).body()?.items }.getOrNull() ?: emptyList())
    private val requested = mutableSetOf<String>()

    /** Index of the first item of each month in the flattened timeline. */
    private var starts = IntArray(0)

    override val count: Int get() = months.sumOf { it.count }

    init {
        refresh()
    }

    fun refresh() {
        viewModelScope.launch {
            loading = true
            try {
                val response = connection.timeline.getMonths()
                if (response.isSuccessful) {
                    val newMonths = response.body()?.months ?: emptyList()
                    starts = IntArray(newMonths.size).also { array ->
                        var total = 0
                        newMonths.forEachIndexed { index, month -> array[index] = total; total += month.count }
                    }
                    loaded.clear()
                    requested.clear()
                    months = newMonths
                    error = null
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

    fun itemsOf(month: String): List<MediaItem>? {
        val items = loaded[month]
        if (items == null) request(month)
        return items
    }

    override fun itemAt(index: Int): MediaItem? {
        if (months.isEmpty() || index < 0) return null
        var monthIndex = starts.binarySearch(index)
        if (monthIndex < 0) monthIndex = -monthIndex - 2
        val month = months.getOrNull(monthIndex) ?: return null
        return itemsOf(month.month)?.getOrNull(index - starts[monthIndex])
    }

    /** Position of a month's first item in the flattened timeline. */
    fun startOf(month: String): Int = months.indexOfFirst { it.month == month }.let { if (it < 0) 0 else starts[it] }

    private fun request(month: String) {
        if (!requested.add(month)) return
        viewModelScope.launch {
            try {
                val response = connection.timeline.getMonthMedia(month)
                if (response.isSuccessful) loaded[month] = response.body()?.items ?: emptyList()
                else requested.remove(month)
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
    val months = model.months

    // Grid index of each month's header: one header item followed by the month's cells.
    val headerIndexes = remember(months) {
        var index = 0
        months.map { month -> index.also { index += 1 + month.count } }
    }
    val totalItems = headerIndexes.lastOrNull()?.let { it + 1 + months.last().count } ?: 0

    PullToRefreshBox(isRefreshing = model.loading && months.isNotEmpty(), onRefresh = model::refresh, modifier = modifier.fillMaxSize()) {
        when {
            months.isEmpty() && model.error != null -> CenterMessage(model.error!!)
            months.isEmpty() && model.loading -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
            months.isEmpty() -> CenterMessage("还没有照片。")
            else -> Box(Modifier.fillMaxSize()) {
                LazyVerticalGrid(
                    columns = GridCells.Fixed(columns),
                    state = gridState,
                    modifier = Modifier
                        .fillMaxSize()
                        .testTag("timelineGrid")
                        .pinchToChangeColumns(columns) { scope.launch { app.settings.setTimelineColumns(it) } },
                ) {
                    months.forEach { month ->
                        item(key = "h${month.month}", span = { GridItemSpan(maxLineSpan) }) {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                SectionHeader("${formatMonth(month.month)}  ${month.count} 项", Modifier.weight(1f))
                                IconButton(onClick = {
                                    scope.launch {
                                        keepOffline(context, OfflineKind.MONTH, formatMonth(month.month), "", model.fetchMonth(month.month))
                                    }
                                }, modifier = Modifier.testTag("keepMonth_${month.month}")) {
                                    Icon(Icons.Default.DownloadForOffline, contentDescription = "离线保存这个月", tint = MaterialTheme.colorScheme.onSurfaceVariant)
                                }
                            }
                        }
                        items(month.count, key = { "${month.month}/$it" }) { index ->
                            val item = model.itemsOf(month.month)?.getOrNull(index)
                            MediaCell(
                                item,
                                selected = item != null && model.selection.containsKey(item.id),
                                onClick = {
                                    if (model.selection.isNotEmpty()) {
                                        item?.let(model::toggle)
                                    } else {
                                        ViewerSession.source = model
                                        ViewerSession.startIndex = model.startOf(month.month) + index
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
                        val monthIndex = headerIndexes.indexOfLast { it <= target }.coerceAtLeast(0)
                        formatMonth(months[monthIndex].month)
                    },
                    onScrollTo = { fraction ->
                        val target = (fraction * totalItems).toInt()
                        val monthIndex = headerIndexes.indexOfLast { it <= target }.coerceAtLeast(0)
                        scope.launch { gridState.scrollToItem(headerIndexes[monthIndex]) }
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
                .width(28.dp)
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
