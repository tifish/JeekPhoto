package com.tinyfish.jeekphoto.ui

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.size
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.DownloadForOffline
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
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
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.snapshotFlow
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.api.models.DayBucket
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.net.isOfflineCopy
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.flow.first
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

    /** Months shown from their offline copy, fetched again by [revalidate]. */
    private val staleMonths = mutableSetOf<String>()

    /** Bumped when months should be fetched again; cells read it, so the visible ones ask for theirs. */
    private var generation by mutableIntStateOf(0)

    /** The day list is the offline copy; once the server is reachable [revalidate] replaces it. */
    private var staleDays = false
    val stale get() = staleDays || staleMonths.isNotEmpty()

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

    /** The last silent load; [revalidate] does not start another while it runs. */
    private var loadJob: kotlinx.coroutines.Job? = null

    init {
        loadJob = viewModelScope.launch {
            // While the server is still being reached, show last time's copy at once.
            if (!connection.isConnected) try {
                val response = connection.cached.timeline.getDays(favoritesParam)
                if (response.isSuccessful) {
                    showDays(response.body()?.days ?: emptyList())
                    staleDays = true
                }
            } catch (_: Throwable) {}
            load(silent = true)
        }
    }

    fun refresh() {
        viewModelScope.launch { load(silent = false) }
    }

    /** Reloads without the pull-to-refresh indicator; equal answers change nothing on screen. */
    fun revalidate() {
        if (loadJob?.isActive == true) return
        loadJob = viewModelScope.launch { load(silent = true) }
    }

    private suspend fun load(silent: Boolean) {
        loading = !silent || days.isEmpty()
        val changes = Favorites.changes
        try {
            val response = connection.timeline.getDays(favoritesParam)
            if (response.isSuccessful) {
                val newDays = response.body()?.days ?: emptyList()
                // Loaded months stay on screen and are replaced in place as they come again, so
                // nothing blanks. Unchanged days only need what came from the offline copy.
                if (silent && newDays == days) requested.removeAll(staleMonths) else requested.clear()
                staleMonths.clear()
                showDays(newDays)
                generation++
                staleDays = response.isOfflineCopy
                error = null
                loadedChanges = changes
            } else {
                val raw = runCatching { response.errorBody()?.string() }.getOrNull()
                error = ErrorDiagnostics.formatHttpFailure(
                    connection = connection,
                    operation = "加载时间线",
                    method = "GET",
                    path = "/api/v1/timeline/days",
                    code = response.code(),
                    rawErrorBody = raw,
                ).toCopyText()
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            error = ErrorDiagnostics.formatConnectionError(
                connection = connection,
                operation = "加载时间线",
                error = e,
                extra = listOf("提示" to "下拉可以重试"),
            ).toCopyText()
        } finally {
            loading = false
        }
    }

    private fun showDays(newDays: List<DayBucket>) {
        if (newDays == days) return
        starts = IntArray(newDays.size).also { array ->
            var total = 0
            newDays.forEachIndexed { index, day -> array[index] = total; total += day.count }
        }
        days = newDays
    }

    /** A day's items, or null while its month is loading. */
    fun itemsOf(day: String): List<MediaItem>? {
        val month = day.take(7)
        generation // Read, so cells ask again after a reload.
        request(month)
        if (loadedMonths[month] != true) return null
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
            if (loadedMonths[month] != true && !connection.isConnected) try {
                val response = connection.cached.timeline.getMonthMedia(month, favoritesParam)
                if (response.isSuccessful) showMonth(month, response.body()?.items ?: emptyList())
            } catch (_: Throwable) {}
            try {
                val response = connection.timeline.getMonthMedia(month, favoritesParam)
                if (response.isSuccessful) {
                    showMonth(month, response.body()?.items ?: emptyList())
                    if (response.isOfflineCopy) staleMonths.add(month)
                } else {
                    requested.remove(month)
                }
            } catch (e: CancellationException) {
                requested.remove(month)
                throw e
            } catch (_: Exception) {
                requested.remove(month)
            }
        }
    }

    /** Replaces only the days that changed, so cells of unchanged days keep their images. */
    private fun showMonth(month: String, items: List<MediaItem>) {
        // Newest first within the month, so each day's slice keeps the timeline order.
        val byDay = items.groupBy { it.takenAt.take(10) }
        loadedDays.keys.filter { it.startsWith(month) && it !in byDay }.forEach { loadedDays.remove(it) }
        byDay.forEach { (day, dayItems) -> if (loadedDays[day] != dayItems) loadedDays[day] = dayItems }
        loadedMonths[month] = true
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun TimelineContent(model: TimelineViewModel, onOpenViewer: () -> Unit, modifier: Modifier = Modifier, bottomPadding: Dp = 0.dp) {
    val connection = LocalConnection.current
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val gridState = rememberLazyGridState()
    val compactLandscape = isCompactLandscape()
    val days = model.days
    var renameMedia by remember { mutableStateOf<Pair<MediaItem, String>?>(null) }
    var moveMedia by remember { mutableStateOf<MediaItem?>(null) }
    var deleteMedia by remember { mutableStateOf<MediaItem?>(null) }
    LaunchedEffect(model, Favorites.changes) { if (model.favoritesOnly && model.loadedChanges >= 0 && model.loadedChanges != Favorites.changes) model.refresh() }

    // Grid index of each day's header: one header item followed by the day's cells.
    val headerIndexes = remember(days) {
        var index = 0
        days.map { day -> index.also { index += 1 + day.count } }
    }

    // A photo jumped to from another grid: go to its day, then to it once the month is loaded.
    val jumpTo = PhotoJump.pendingFor(JumpTarget.TIMELINE)
    LaunchedEffect(jumpTo, days) {
        val item = jumpTo ?: return@LaunchedEffect
        val day = item.takenAt.take(10)
        val dayIndex = days.indexOfFirst { it.day == day }
        if (dayIndex < 0) return@LaunchedEffect
        gridState.scrollToItem(headerIndexes[dayIndex])
        val items = snapshotFlow { model.itemsOf(day) }.filterNotNull().first()
        val index = items.indexOfFirst { it.id == item.id }
        if (index >= 0) gridState.scrollToItem(headerIndexes[dayIndex] + 1 + index, -gridState.layoutInfo.viewportSize.height / 3)
        PhotoJump.take(item)
    }

    PullToRefreshBox(isRefreshing = model.loading && days.isNotEmpty(), onRefresh = model::refresh, modifier = modifier.fillMaxSize()) {
        when {
            days.isEmpty() && model.error != null -> CenterMessage(model.error!!)
            days.isEmpty() && model.loading -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
            days.isEmpty() -> CenterMessage(if (model.favoritesOnly) "还没有收藏。在大图里点星标收藏照片。" else "还没有照片。")
            else -> BoxWithConstraints(Modifier.fillMaxSize()) {
                val selecting = model.selection.isNotEmpty()
                var dragBaseSelection by remember { mutableStateOf<Map<Long, MediaItem>>(emptyMap()) }
                fun photoIndexAt(gridIndex: Int): Int? {
                    if (headerIndexes.isEmpty() || gridIndex < 0) return null
                    var low = 0
                    var high = headerIndexes.lastIndex
                    while (low < high) {
                        val mid = (low + high + 1) / 2
                        if (headerIndexes[mid] <= gridIndex) low = mid else high = mid - 1
                    }
                    val offsetInDay = gridIndex - headerIndexes[low] - 1
                    return if (offsetInDay < 0 || offsetInDay >= days[low].count) null else gridIndex - low - 1
                }
                fun applyDragRange(anchor: Int, current: Int, selectMode: Boolean) {
                    val desired = LinkedHashMap(dragBaseSelection)
                    val from = minOf(anchor, current)
                    val to = maxOf(anchor, current)
                    for (i in from..to) {
                        val media = model.itemAt(i) ?: continue
                        if (selectMode) desired[media.id] = media else desired.remove(media.id)
                    }
                    syncSelectionMap(model.selection, desired)
                }
                LazyVerticalGrid(
                    columns = GridCells.Fixed(GridColumns.forWidth(maxWidth)),
                    state = gridState,
                    contentPadding = PaddingValues(bottom = bottomPadding),
                    modifier = Modifier
                        .fillMaxSize()
                        .testTag("timelineGrid")
                        .pinchToChangeColumns()
                        .photoDragSelect(
                            gridState = gridState,
                            enabled = true,
                            selecting = selecting,
                            startOnLongPressWhenNotSelecting = false,
                            photoIndexOf = { info -> photoIndexAt(info.index) },
                            isSelected = { idx -> model.itemAt(idx)?.let { it.id in model.selection } == true },
                            onDragStart = { anchor, selectMode ->
                                dragBaseSelection = model.selection.toMap()
                                applyDragRange(anchor, anchor, selectMode)
                            },
                            onDragRangeChanged = { anchor, current, selectMode ->
                                applyDragRange(anchor, current, selectMode)
                            },
                        ),
                ) {
                    days.forEach { day ->
                        item(key = "h${day.day}", span = { GridItemSpan(maxLineSpan) }) {
                            // Keep the button clear of the fast scroller's strip, which takes taps on the right edge.
                            Row(Modifier.padding(end = FastScrollerStripWidth), verticalAlignment = Alignment.CenterVertically) {
                                SectionHeader("${formatDay(day.day)}  ${day.count} 项", Modifier.weight(1f))
                                IconButton(
                                    onClick = {
                                        scope.launch {
                                            keepOffline(context, OfflineKind.DAY, formatDay(day.day), "", model.fetchDay(day.day))
                                        }
                                    },
                                    modifier = (if (compactLandscape) Modifier.size(36.dp) else Modifier).testTag("keepDay_${day.day}"),
                                ) {
                                    Icon(
                                        Icons.Default.DownloadForOffline,
                                        contentDescription = "离线保存这一天",
                                        tint = MaterialTheme.colorScheme.onSurfaceVariant,
                                        modifier = if (compactLandscape) Modifier.size(20.dp) else Modifier,
                                    )
                                }
                            }
                        }
                        items(day.count, key = { "${day.day}/$it" }) { index ->
                            val item = model.itemsOf(day.day)?.getOrNull(index)
                            MediaCell(
                                item,
                                selected = item != null && model.selection.containsKey(item.id),
                                selecting = selecting,
                                onClick = {
                                    if (selecting) {
                                        item?.let(model::toggle)
                                    } else {
                                        ViewerSession.source = model
                                        ViewerSession.startIndex = model.startOf(day.day) + index
                                        onOpenViewer()
                                    }
                                },
                                onSelect = { item?.let(model::toggle) },
                                onRename = { target ->
                                    scope.launch {
                                        val info = runCatching { connection.media.getMedia(target.id).body() }.getOrNull()
                                        if (info != null) renameMedia = target to info.fileName
                                        else android.widget.Toast.makeText(context, "无法读取文件名", android.widget.Toast.LENGTH_SHORT).show()
                                    }
                                },
                                onMove = { moveMedia = it },
                                onDelete = { deleteMedia = it },
                                jumps = setOf(JumpTarget.FOLDER),
                            )
                        }
                    }
                }
                GridScrollbar(gridState, bottomPadding = bottomPadding) { index ->
                    val dayIndex = headerIndexes.indexOfLast { it <= index }.coerceAtLeast(0)
                    days.getOrNull(dayIndex)?.let { formatMonth(it.day.take(7)) }
                }
            }
        }
    }

    renameMedia?.let { (item, fileName) ->
        RenameDialog("重命名文件", "新文件名", fileName, onDismiss = { renameMedia = null }) { newName ->
            renameMedia = null
            scope.launch {
                when (val res = renameMediaOnServer(connection, item.id, newName)) {
                    is LibraryResult.Ok -> android.widget.Toast.makeText(context, "已重命名为 ${res.value.detail.fileName}", android.widget.Toast.LENGTH_SHORT).show()
                    is LibraryResult.Error -> android.widget.Toast.makeText(context, res.message, android.widget.Toast.LENGTH_LONG).show()
                }
            }
        }
    }
    moveMedia?.let { item ->
        MoveFolderPickerDialog("移动到文件夹", connection, onDismiss = { moveMedia = null }) { targetId, targetPath ->
            moveMedia = null
            scope.launch {
                when (val res = moveMediaOnServer(connection, listOf(item.id), targetId, targetPath)) {
                    is LibraryResult.Ok -> {
                        val dest = res.value.targetPath.ifEmpty { "根目录" }
                        android.widget.Toast.makeText(context, "已移动到 $dest", android.widget.Toast.LENGTH_SHORT).show()
                    }
                    is LibraryResult.Error -> android.widget.Toast.makeText(context, res.message, android.widget.Toast.LENGTH_LONG).show()
                }
            }
        }
    }
    deleteMedia?.let { item ->
        DeleteConfirmDialog("移入回收站", "将这项照片/视频移入电脑的回收站？", onDismiss = { deleteMedia = null }) {
            deleteMedia = null
            scope.launch {
                when (val res = deleteMediaOnServer(connection, listOf(item.id))) {
                    is LibraryResult.Ok -> android.widget.Toast.makeText(context, "已移入回收站", android.widget.Toast.LENGTH_SHORT).show()
                    is LibraryResult.Error -> android.widget.Toast.makeText(context, res.message, android.widget.Toast.LENGTH_LONG).show()
                }
            }
        }
    }
}
