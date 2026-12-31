package com.tinyfish.jeekphoto.ui

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.AssistChip
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LocalTextStyle
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.material3.pulltorefresh.PullToRefreshBox
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import coil3.compose.AsyncImage
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.api.models.NameRequest
import com.tinyfish.jeekphoto.api.models.PeopleOverview
import com.tinyfish.jeekphoto.api.models.PersonSummary
import com.tinyfish.jeekphoto.api.models.RemoveFacesRequest
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.net.isOfflineCopy
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

/** Counts changes to names, so the people page reloads after a person page named or corrected someone. */
object PeopleChanges {
    var count by mutableIntStateOf(0)
        private set

    fun changed() {
        count++
    }
}

class PeopleViewModel(private val connection: ServerConnection) : ViewModel() {
    var overview by mutableStateOf<PeopleOverview?>(null)
        private set
    var error by mutableStateOf<String?>(null)
        private set
    var loading by mutableStateOf(false)
        private set
    var loadedChanges = -1
        private set

    /** What is shown is the offline copy; once the server is reachable [revalidate] replaces it. */
    var stale = false
        private set

    /** The last silent load; [revalidate] does not start another while it runs. */
    private var loadJob: kotlinx.coroutines.Job? = null

    init {
        loadJob = viewModelScope.launch {
            // While the server is still being reached, show last time's copy at once.
            if (!connection.isConnected) try {
                val response = connection.cached.people.getPeople()
                if (response.isSuccessful) {
                    overview = response.body()
                    stale = true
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
        loading = !silent || overview == null
        val changes = PeopleChanges.count
        try {
            val response = connection.people.getPeople()
            if (response.isSuccessful) {
                overview = response.body()
                error = null
                stale = response.isOfflineCopy
                loadedChanges = changes
            } else {
                val raw = runCatching { response.errorBody()?.string() }.getOrNull()
                error = ErrorDiagnostics.formatHttpFailure(
                    connection = connection,
                    operation = "加载人物列表",
                    method = "GET",
                    path = "/api/v1/people",
                    code = response.code(),
                    rawErrorBody = raw,
                ).toCopyText()
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            error = ErrorDiagnostics.formatConnectionError(
                connection = connection,
                operation = "加载人物列表",
                error = e,
                extra = listOf("提示" to "下拉可以重试"),
            ).toCopyText()
        } finally {
            loading = false
        }
    }
}

/** Named people first, then unnamed groups of faces, as round avatars. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun PeopleContent(model: PeopleViewModel, onOpenPerson: (String, String) -> Unit, modifier: Modifier = Modifier, bottomPadding: Dp = 0.dp) {
    LaunchedEffect(PeopleChanges.count) {
        if (model.loadedChanges >= 0 && model.loadedChanges != PeopleChanges.count) model.refresh()
    }
    val overview = model.overview
    PullToRefreshBox(isRefreshing = model.loading && overview != null, onRefresh = model::refresh, modifier = modifier.fillMaxSize()) {
        when {
            overview == null && model.error != null -> CenterMessage(model.error!!)
            overview == null -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
            !overview.available -> CenterMessage("服务器上没有安装人脸识别模型。")
            else -> androidx.compose.foundation.layout.BoxWithConstraints(Modifier.fillMaxSize()) {
                val columns = (maxWidth / AvatarMinWidth).toInt().coerceAtLeast(3)
                LazyVerticalGrid(
                    columns = GridCells.Fixed(columns),
                    contentPadding = PaddingValues(bottom = bottomPadding),
                    modifier = Modifier.fillMaxSize().testTag("peopleGrid"),
                ) {
                    val status = when {
                        overview.pending > 0 -> "正在识别人脸，还有 ${overview.pending} 张照片。"
                        overview.grouping -> "正在给人脸分组……"
                        else -> null
                    }
                    status?.let {
                        item(key = "status", span = { GridItemSpan(maxLineSpan) }) {
                            Text(it, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(12.dp))
                        }
                    }
                    if (overview.people.isNotEmpty()) {
                        item(key = "peopleHeader", span = { GridItemSpan(maxLineSpan) }) { SectionHeader("已命名  ${overview.people.size}") }
                        items(overview.people, key = { "p${it.id}" }) { person ->
                            PersonAvatar(person, onClick = { onOpenPerson("p:${person.id}", person.name) })
                        }
                    }
                    if (overview.groups.isNotEmpty()) {
                        item(key = "groupsHeader", span = { GridItemSpan(maxLineSpan) }) {
                            SectionHeader("未命名  ${overview.groups.size}" + if (overview.people.isEmpty()) "（点开一组，给 TA 起名）" else "")
                        }
                        items(overview.groups, key = { "g${it.id}" }) { group ->
                            PersonAvatar(group, onClick = { onOpenPerson("g:${group.id}", "") })
                        }
                    }
                    if (overview.people.isEmpty() && overview.groups.isEmpty() && status == null) {
                        item(span = { GridItemSpan(maxLineSpan) }) { CenterMessage("还没有找到人脸。") }
                    }
                }
            }
        }
    }
}

private val AvatarMinWidth = 100.dp

/** A round face, the name (or nothing for an unnamed group) and how many photos. */
@Composable
fun PersonAvatar(person: PersonSummary, onClick: () -> Unit, modifier: Modifier = Modifier) {
    val connection = LocalConnection.current
    Column(modifier.padding(8.dp).clickable(onClick = onClick), horizontalAlignment = Alignment.CenterHorizontally) {
        AsyncImage(
            model = connection.faceThumbUrl(person.coverFaceId, person.coverVersion),
            imageLoader = LocalThumbLoader.current,
            contentDescription = person.name.ifEmpty { null },
            contentScale = ContentScale.Crop,
            modifier = Modifier.fillMaxWidth().aspectRatio(1f).clip(CircleShape).background(MaterialTheme.colorScheme.surfaceVariant),
        )
        if (person.name.isNotEmpty()) {
            Text(
                person.name,
                style = MaterialTheme.typography.titleSmall,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
                textAlign = TextAlign.Center,
                modifier = Modifier.padding(top = 4.dp),
            )
        }
        Text("${person.count} 项", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}

class PersonViewModel(private val connection: ServerConnection, initialKey: String, initialName: String) : ViewModel() {
    /** "p:<person id>" or "g:<group id>"; naming a group turns it into a person. */
    var key by mutableStateOf(initialKey)
        private set
    var name by mutableStateOf(initialName)
        private set
    var items by mutableStateOf<List<MediaItem>?>(null)
        private set
    var error by mutableStateOf<String?>(null)
        private set
    var loading by mutableStateOf(false)
        private set
    val selection = mutableStateMapOf<Long, MediaItem>()

    val isGroup get() = key.startsWith("g:")
    private val id get() = key.substring(2)

    /** What is shown is the offline copy; once the server is reachable [revalidate] replaces it. */
    var stale = false
        private set

    /** The last silent load; [revalidate] does not start another while it runs. */
    private var loadJob: kotlinx.coroutines.Job? = null

    init {
        loadJob = viewModelScope.launch {
            // While the server is still being reached, show last time's copy at once.
            if (!connection.isConnected) try {
                val response = if (isGroup) connection.cached.people.getGroupMedia(id.toLong()) else connection.cached.people.getPersonMedia(id)
                if (response.isSuccessful) {
                    items = response.body()?.items ?: emptyList()
                    stale = true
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
        loading = !silent || items == null
        try {
            val response = if (isGroup) connection.people.getGroupMedia(id.toLong()) else connection.people.getPersonMedia(id)
            when {
                response.isSuccessful -> {
                    items = response.body()?.items ?: emptyList()
                    error = null
                    stale = response.isOfflineCopy
                }
                response.code() == 404 -> error = if (isGroup) "这一组已经重新分过了，请返回刷新人物列表。" else "没有这个人了。"
                else -> {
                    val raw = runCatching { response.errorBody()?.string() }.getOrNull()
                    error = ErrorDiagnostics.formatHttpFailure(
                        connection = connection,
                        operation = "加载人物照片",
                        method = "GET",
                        path = if (isGroup) "/api/v1/people/groups/$id/media" else "/api/v1/people/$id/media",
                        code = response.code(),
                        rawErrorBody = raw,
                    ).toCopyText()
                }
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            error = ErrorDiagnostics.formatConnectionError(
                connection = connection,
                operation = "加载人物照片",
                error = e,
                extra = listOf("对象" to (if (isGroup) "group:$id" else "person:$id"), "提示" to "下拉可以重试"),
            ).toCopyText()
        } finally {
            loading = false
        }
    }

    /** Names the group, or renames (merging into an existing name) the person. */
    fun setName(newName: String, onFailed: (String) -> Unit) {
        viewModelScope.launch {
            try {
                val response = if (isGroup) connection.people.nameGroup(id.toLong(), NameRequest(newName))
                else connection.people.renamePerson(id, NameRequest(newName))
                val person = response.body()
                if (response.isSuccessful && person != null) {
                    key = "p:${person.id}"
                    name = person.name
                    PeopleChanges.changed()
                    refresh()
                } else {
                    onFailed("没能保存名字（HTTP ${response.code()}）")
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                onFailed("无法连接服务器。")
            }
        }
    }

    /** The selected photos are not this person. */
    fun removeSelected(onFailed: (String) -> Unit) {
        val ids = selection.keys.toList()
        viewModelScope.launch {
            try {
                val response = connection.people.removeFromPerson(id, RemoveFacesRequest(ids))
                if (response.isSuccessful) {
                    selection.clear()
                    PeopleChanges.changed()
                    refresh()
                } else {
                    onFailed("没能保存（HTTP ${response.code()}）")
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                onFailed("无法连接服务器。")
            }
        }
    }

    fun forget(onDone: () -> Unit, onFailed: (String) -> Unit) {
        viewModelScope.launch {
            try {
                val response = connection.people.forgetPerson(id)
                if (response.isSuccessful) {
                    PeopleChanges.changed()
                    onDone()
                } else {
                    onFailed("没能忘记（HTTP ${response.code()}）")
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                onFailed("无法连接服务器。")
            }
        }
    }
}

/** One person's (or unnamed group's) photos; name, rename, merge, forget, and "not them" for selected photos. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun PersonScreen(key: String, initialName: String, onOpenViewer: () -> Unit, onBack: () -> Unit) {
    val connection = LocalConnection.current
    val model: PersonViewModel = viewModel(key = "person-$key") { PersonViewModel(connection, key, initialName) }
    val connected = connection.state.collectAsState().value is com.tinyfish.jeekphoto.net.ConnectionState.Connected
    LaunchedEffect(connected) { if (connected && (model.error != null || model.stale)) model.revalidate() }
    var naming by remember { mutableStateOf(false) }
    var confirmForget by remember { mutableStateOf(false) }
    var confirmRemove by remember { mutableStateOf(false) }
    var menu by remember { mutableStateOf(false) }
    var message by remember { mutableStateOf<String?>(null) }
    val selecting = model.selection.isNotEmpty()
    BackHandler(enabled = selecting) { model.selection.clear() }
    val compactLandscape = isCompactLandscape()
    val scrollBehavior = if (compactLandscape && !selecting) TopAppBarDefaults.enterAlwaysScrollBehavior() else null
    LaunchedEffect(selecting, compactLandscape) {
        scrollBehavior?.state?.heightOffset = 0f
        scrollBehavior?.state?.contentOffset = 0f
    }
    Scaffold(
        modifier = Modifier.maybeNestedScroll(scrollBehavior),
        contentWindowInsets = listScaffoldInsets(),
        topBar = {
            if (selecting) {
                TopAppBar(
                    expandedHeight = listTopBarHeight(compactLandscape),
                    windowInsets = listTopBarInsets(),
                    title = {
                        Text(
                            "已选 ${model.selection.size} 项",
                            style = if (compactLandscape) MaterialTheme.typography.titleMedium else LocalTextStyle.current,
                        )
                    },
                    navigationIcon = { IconButton(onClick = { model.selection.clear() }) { Icon(Icons.Default.Close, contentDescription = "取消选择") } },
                    actions = { TextButton(onClick = { confirmRemove = true }, modifier = Modifier.testTag("notThemButton")) { Text("不是 TA") } },
                )
                return@Scaffold
            }
            TopAppBar(
                expandedHeight = listTopBarHeight(compactLandscape),
                windowInsets = listTopBarInsets(),
                scrollBehavior = scrollBehavior,
                title = {
                    ListTitleWithCount(
                        if (model.isGroup) "未命名" else model.name,
                        model.items?.let { "${it.size} 项" },
                        compactLandscape,
                    )
                },
                navigationIcon = { IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回") } },
                actions = {
                    if (model.isGroup) {
                        TextButton(onClick = { naming = true }, modifier = Modifier.testTag("nameButton")) { Text("命名") }
                    } else {
                        IconButton(onClick = { menu = true }, modifier = Modifier.testTag("personMenu")) { Icon(Icons.Default.MoreVert, contentDescription = "更多") }
                        DropdownMenu(expanded = menu, onDismissRequest = { menu = false }) {
                            DropdownMenuItem(text = { Text("改名或合并") }, onClick = { menu = false; naming = true })
                            DropdownMenuItem(text = { Text("忘记这个人") }, onClick = { menu = false; confirmForget = true })
                        }
                    }
                },
            )
        },
    ) { padding ->
        val items = model.items
        val bottomPadding = padding.calculateBottomPadding()
        PullToRefreshBox(
            isRefreshing = model.loading && items != null,
            onRefresh = model::refresh,
            modifier = Modifier.edgeToEdgeContentPadding(padding, consumeBottom = false).fillMaxSize(),
        ) {
            when {
                items == null && model.error != null -> CenterMessage(model.error!!)
                items == null -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
                else -> androidx.compose.foundation.layout.BoxWithConstraints(Modifier.fillMaxSize()) {
                    val gridState = rememberLazyGridState()
                    val sections = remember(items) { DaySections(items) }
                    var dragging by remember { mutableStateOf(false) }
                    val hint = !model.isGroup && !dragging && model.selection.isEmpty() && items.isNotEmpty()
                    val headerOffset = if (hint) 1 else 0
                    var dragBaseSelection by remember { mutableStateOf<Map<Long, MediaItem>>(emptyMap()) }
                    fun applyDragRange(anchor: Int, current: Int, selectMode: Boolean) {
                        val desired = LinkedHashMap(dragBaseSelection)
                        val from = minOf(anchor, current)
                        val to = maxOf(anchor, current)
                        for (i in from..to) {
                            val media = items.getOrNull(i) ?: continue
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
                            .testTag("personGrid")
                            .pinchToChangeColumns()
                            .photoDragSelect(
                                gridState = gridState,
                                enabled = !model.isGroup,
                                selecting = selecting,
                                startOnLongPressWhenNotSelecting = false,
                                photoIndexOf = { info -> sections.itemIndexAt(info.index - headerOffset) },
                                isSelected = { idx -> items.getOrNull(idx)?.let { it.id in model.selection } == true },
                                onDragStart = { anchor, selectMode ->
                                    dragging = true
                                    dragBaseSelection = model.selection.toMap()
                                    applyDragRange(anchor, anchor, selectMode)
                                },
                                onDragRangeChanged = { anchor, current, selectMode ->
                                    applyDragRange(anchor, current, selectMode)
                                },
                                onDragEnd = { dragging = false },
                            ),
                    ) {
                        if (hint) {
                            item(span = { GridItemSpan(maxLineSpan) }) {
                                Text("长按照片选“选择”进入多选（多选时可拖动连选），标记“不是 TA”。", style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp))
                            }
                        }
                        daySections(sections, "") { index ->
                            val item = items[index]
                            fun toggle() {
                                if (model.selection.remove(item.id) == null) model.selection[item.id] = item
                            }
                            MediaCell(
                                item,
                                selected = item.id in model.selection,
                                selecting = selecting,
                                onClick = {
                                    if (selecting) toggle() else {
                                        ViewerSession.source = ListMediaSource(items)
                                        ViewerSession.startIndex = index
                                        onOpenViewer()
                                    }
                                },
                                onSelect = if (model.isGroup) null else ({ toggle() }),
                            )
                        }
                    }
                    GridScrollbar(gridState, bottomPadding = bottomPadding) { index -> sections.dayAt(index - if (hint) 1 else 0)?.let(::formatDay) }
                }
            }
        }
    }

    if (naming) {
        NameDialog(
            title = if (model.isGroup) "这是谁？" else "改名",
            initial = if (model.isGroup) "" else model.name,
            onDismiss = { naming = false },
            onConfirm = { name ->
                naming = false
                model.setName(name) { message = it }
            },
        )
    }
    if (confirmForget) {
        AlertDialog(
            onDismissRequest = { confirmForget = false },
            title = { Text("忘记“${model.name}”？") },
            text = { Text("名字会被删掉，TA 的照片回到未命名的组里。照片本身不受影响。") },
            confirmButton = {
                TextButton(onClick = {
                    confirmForget = false
                    model.forget(onDone = onBack) { message = it }
                }) { Text("忘记") }
            },
            dismissButton = { TextButton(onClick = { confirmForget = false }) { Text("取消") } },
        )
    }
    if (confirmRemove) {
        AlertDialog(
            onDismissRequest = { confirmRemove = false },
            title = { Text("不是 ${model.name}？") },
            text = { Text("选中的 ${model.selection.size} 项里，被认成“${model.name}”的脸以后不再算作 TA。") },
            confirmButton = {
                TextButton(onClick = {
                    confirmRemove = false
                    model.removeSelected { message = it }
                }, modifier = Modifier.testTag("confirmNotThem")) { Text("不是 TA") }
            },
            dismissButton = { TextButton(onClick = { confirmRemove = false }) { Text("取消") } },
        )
    }
    message?.let { text ->
        AlertDialog(onDismissRequest = { message = null }, text = { Text(text) }, confirmButton = { TextButton(onClick = { message = null }) { Text("好") } })
    }
}

/** Asks for a name; the names already given are offered, picking one merges into that person. */
@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun NameDialog(title: String, initial: String, onDismiss: () -> Unit, onConfirm: (String) -> Unit) {
    val connection = LocalConnection.current
    var name by remember { mutableStateOf(initial) }
    val existing by produceState(emptyList<String>()) {
        value = runCatching { connection.people.getPeople().body()?.people?.map { it.name } }.getOrNull().orEmpty()
    }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(title) },
        text = {
            Column {
                OutlinedTextField(
                    value = name,
                    onValueChange = { name = it },
                    singleLine = true,
                    placeholder = { Text("名字") },
                    modifier = Modifier.fillMaxWidth().testTag("nameField"),
                )
                val others = existing.filter { it != initial }
                if (others.isNotEmpty()) {
                    Text("或者是已有的人（合并）：", style = MaterialTheme.typography.bodySmall, modifier = Modifier.padding(top = 12.dp, bottom = 4.dp))
                    FlowRow {
                        others.forEach { other ->
                            AssistChip(onClick = { name = other }, label = { Text(other) }, modifier = Modifier.padding(end = 6.dp))
                        }
                    }
                }
            }
        },
        confirmButton = {
            TextButton(onClick = { onConfirm(name.trim()) }, enabled = name.isNotBlank(), modifier = Modifier.testTag("confirmName")) { Text("确定") }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text("取消") } },
    )
}
