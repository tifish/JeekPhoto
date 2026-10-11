package com.tinyfish.jeekphoto.ui

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Row
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.DownloadForOffline
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.ui.platform.LocalContext
import com.tinyfish.jeekphoto.offline.OfflineKind
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.pulltorefresh.PullToRefreshBox
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.api.models.DayBucket
import com.tinyfish.jeekphoto.net.ServerConnection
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
    val scope = rememberCoroutineScope()
    val gridState = rememberLazyGridState()
    val days = model.days
    LaunchedEffect(model, Favorites.changes) { if (model.favoritesOnly && model.loadedChanges >= 0 && model.loadedChanges != Favorites.changes) model.refresh() }

    // Grid index of each day's header: one header item followed by the day's cells.
    val headerIndexes = remember(days) {
        var index = 0
        days.map { day -> index.also { index += 1 + day.count } }
    }

    PullToRefreshBox(isRefreshing = model.loading && days.isNotEmpty(), onRefresh = model::refresh, modifier = modifier.fillMaxSize()) {
        when {
            days.isEmpty() && model.error != null -> CenterMessage(model.error!!)
            days.isEmpty() && model.loading -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
            days.isEmpty() -> CenterMessage(if (model.favoritesOnly) "还没有收藏。在大图里点星标收藏照片。" else "还没有照片。")
            else -> BoxWithConstraints(Modifier.fillMaxSize()) {
                LazyVerticalGrid(
                    columns = GridCells.Fixed(GridColumns.forWidth(maxWidth)),
                    state = gridState,
                    modifier = Modifier
                        .fillMaxSize()
                        .testTag("timelineGrid")
                        .pinchToChangeColumns(),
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
                GridScrollbar(gridState) { index ->
                    val dayIndex = headerIndexes.indexOfLast { it <= index }.coerceAtLeast(0)
                    formatMonth(days[dayIndex].day.take(7))
                }
            }
        }
    }
}
