package com.tinyfish.jeekphoto.ui

import android.widget.Toast
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.DriveFileMove
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.DeleteOutline
import androidx.compose.material.icons.filled.DownloadForOffline
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material.icons.filled.Star
import androidx.compose.material.icons.filled.StarBorder
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LocalTextStyle
import androidx.compose.material3.MaterialTheme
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
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import com.tinyfish.jeekphoto.api.models.FolderDetail
import com.tinyfish.jeekphoto.api.models.FolderSummary
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.net.isOfflineCopy
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import com.tinyfish.jeekphoto.offline.OfflineKind
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

class FolderViewModel(private val connection: ServerConnection, private val folderId: Long, val favoritesOnly: Boolean = false) : ViewModel() {
    var detail by mutableStateOf<FolderDetail?>(null)
        private set
    var items by mutableStateOf<List<MediaItem>>(emptyList())
        private set
    var error by mutableStateOf<String?>(null)
        private set
    var loading by mutableStateOf(false)
        private set

    val selection = mutableStateMapOf<Long, MediaItem>()

    fun toggle(item: MediaItem) {
        if (selection.remove(item.id) == null) selection[item.id] = item
    }

    /** [Favorites.changes] when the folder was loaded; a favorites-only folder reloads after later changes. */
    var loadedChanges = -1
        private set

    /** Leaves the parameter out unless filtering, so the unfiltered URLs (and their offline copies) stay the same. */
    private val favoritesParam get() = if (favoritesOnly) true else null

    /** What is shown is the offline copy; once the server is reachable [revalidate] replaces it. */
    var stale = false
        private set

    /** The last silent load; [revalidate] does not start another while it runs. */
    private var loadJob: kotlinx.coroutines.Job? = null

    init {
        loadJob = viewModelScope.launch {
            // While the server is still being reached, show last time's copy at once.
            if (!connection.isConnected) try {
                val folder = connection.cached.folders.getFolder(folderId, favoritesParam)
                val media = connection.cached.folders.getFolderMedia(folderId, favorites = favoritesParam)
                if (folder.isSuccessful && media.isSuccessful) {
                    detail = folder.body()
                    items = media.body()?.items ?: emptyList()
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
        loading = !silent || detail == null
        val changes = Favorites.changes
        try {
            val folder = connection.folders.getFolder(folderId, favoritesParam)
            val media = connection.folders.getFolderMedia(folderId, favorites = favoritesParam)
            if (folder.isSuccessful && media.isSuccessful) {
                detail = folder.body()
                items = media.body()?.items ?: emptyList()
                error = null
                stale = folder.isOfflineCopy || media.isOfflineCopy
                loadedChanges = changes
            } else {
                val failedResp = if (!folder.isSuccessful) folder else media
                val failedPath = if (!folder.isSuccessful) "/api/v1/folders/$folderId" else "/api/v1/folders/$folderId/media"
                val raw = runCatching { failedResp.errorBody()?.string() }.getOrNull()
                error = ErrorDiagnostics.formatHttpFailure(
                    connection = connection,
                    operation = "加载文件夹",
                    method = "GET",
                    path = failedPath,
                    code = failedResp.code(),
                    rawErrorBody = raw,
                    extra = listOf("文件夹 ID" to "$folderId"),
                ).toCopyText()
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            error = ErrorDiagnostics.formatConnectionError(
                connection = connection,
                operation = "加载文件夹",
                error = e,
                extra = listOf("文件夹 ID" to "$folderId", "提示" to "下拉可以重试"),
            ).toCopyText()
        } finally {
            loading = false
        }
    }
}

/** A folder pushed onto the navigation stack, with a back button. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun FolderScreen(folderId: Long, onOpenFolder: (Long) -> Unit, onOpenViewer: () -> Unit, onBack: () -> Unit) {
    val connection = LocalConnection.current
    val favoritesOnly = Favorites.only
    val model: FolderViewModel = viewModel(key = folderModelKey(folderId, favoritesOnly)) { FolderViewModel(connection, folderId, favoritesOnly) }
    var confirmOffline by remember { mutableStateOf(false) }
    var folderMenu by remember { mutableStateOf(false) }
    var renameThisFolder by remember { mutableStateOf<FolderSummary?>(null) }
    var moveThisFolder by remember { mutableStateOf<FolderSummary?>(null) }
    var deleteThisFolder by remember { mutableStateOf<FolderSummary?>(null) }
    var moveSelection by remember { mutableStateOf<List<MediaItem>?>(null) }
    var deleteSelection by remember { mutableStateOf<List<MediaItem>?>(null) }
    val connected = connection.state.collectAsState().value is com.tinyfish.jeekphoto.net.ConnectionState.Connected
    LaunchedEffect(connected) { if (connected && (model.error != null || model.stale)) model.revalidate() }
    LaunchedEffect(LibraryChanges.version) { if (LibraryChanges.version > 0) model.revalidate() }
    val scope = rememberCoroutineScope()
    val context = LocalContext.current
    val compactLandscape = isCompactLandscape()
    val selecting = model.selection.isNotEmpty()
    BackHandler(enabled = selecting) { model.selection.clear() }
    val scrollBehavior = if (compactLandscape && !selecting) TopAppBarDefaults.enterAlwaysScrollBehavior() else null
    LaunchedEffect(folderId, compactLandscape, selecting) {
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
                    navigationIcon = {
                        IconButton(onClick = { model.selection.clear() }) { Icon(Icons.Default.Close, contentDescription = "取消选择") }
                    },
                    actions = {
                        IconButton(onClick = { moveSelection = model.selection.values.toList() }, modifier = Modifier.testTag("moveFolderSelection")) {
                            Icon(Icons.AutoMirrored.Filled.DriveFileMove, contentDescription = "移动到文件夹")
                        }
                        IconButton(onClick = { deleteSelection = model.selection.values.toList() }, modifier = Modifier.testTag("deleteFolderSelection")) {
                            Icon(Icons.Default.DeleteOutline, contentDescription = "移入回收站")
                        }
                        IconButton(onClick = {
                            val selected = model.selection.values.sortedByDescending { it.takenAt }
                            keepOffline(context, OfflineKind.SELECTION, "选中的 ${selected.size} 项", model.detail?.folder?.name ?: "", selected)
                            model.selection.clear()
                        }, modifier = Modifier.testTag("keepFolderSelection")) {
                            Icon(Icons.Default.DownloadForOffline, contentDescription = "离线保存")
                        }
                    },
                )
            } else {
                TopAppBar(
                    expandedHeight = listTopBarHeight(compactLandscape),
                    windowInsets = listTopBarInsets(),
                    scrollBehavior = scrollBehavior,
                    title = {
                        val count = model.detail?.folder?.let { "${it.totalCount} 项" + if (favoritesOnly) "收藏" else "" }
                        ListTitleWithCount(model.detail?.folder?.name ?: "", count, compactLandscape)
                    },
                    navigationIcon = {
                        IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回") }
                    },
                    actions = {
                        FavoritesFilterButton()
                        model.detail?.folder?.let { folder ->
                            IconButton(onClick = { confirmOffline = true }, modifier = Modifier.testTag("keepOfflineButton")) {
                                Icon(Icons.Default.DownloadForOffline, contentDescription = "离线保存")
                            }
                            if (folder.id > 0) {
                                Box {
                                    IconButton(onClick = { folderMenu = true }, modifier = Modifier.testTag("folderMoreButton")) {
                                        Icon(Icons.Default.MoreVert, contentDescription = "文件夹操作")
                                    }
                                    DropdownMenu(expanded = folderMenu, onDismissRequest = { folderMenu = false }) {
                                        DropdownMenuItem(text = { Text("重命名文件夹…") }, onClick = { folderMenu = false; renameThisFolder = folder }, modifier = Modifier.testTag("renameThisFolder"))
                                        DropdownMenuItem(text = { Text("移动文件夹…") }, onClick = { folderMenu = false; moveThisFolder = folder }, modifier = Modifier.testTag("moveThisFolder"))
                                        DropdownMenuItem(text = { Text("移入回收站…") }, onClick = { folderMenu = false; deleteThisFolder = folder }, modifier = Modifier.testTag("deleteThisFolder"))
                                    }
                                }
                            }
                            if (confirmOffline) {
                                val fetchResult by produceState<Pair<List<MediaItem>?, Boolean>>(null to false, folderId, favoritesOnly) {
                                    val favorites = if (favoritesOnly) true else null
                                    val fetched = runCatching {
                                        val resp = connection.folders.getFolderMedia(folderId, recursive = true, favorites = favorites)
                                        if (resp.isSuccessful) resp.body()?.items ?: emptyList() else null
                                    }.getOrNull()
                                    value = if (fetched != null) fetched to false else null to true
                                }
                                val (items, failed) = fetchResult
                                AlertDialog(
                                    onDismissRequest = { confirmOffline = false },
                                    title = { Text("离线保存") },
                                    text = {
                                        Text(
                                            when {
                                                failed -> "无法获取文件夹内容，请检查网络连接。"
                                                items != null -> "把“${folder.name}”${if (favoritesOnly) "收藏" else ""}的 ${items.size} 项（含子文件夹、照片原图和视频）下载到手机上？大约需要 ${formatBytes(downloadSize(items))}。"
                                                else -> "正在计算大小…"
                                            },
                                        )
                                    },
                                    confirmButton = {
                                        TextButton(onClick = {
                                            confirmOffline = false
                                            keepOffline(context, OfflineKind.FOLDER, folder.name, formatFolderDate(folder.date), items ?: emptyList())
                                        }, enabled = items != null && !failed, modifier = Modifier.testTag("confirmOffline")) { Text("下载") }
                                    },
                                    dismissButton = { TextButton(onClick = { confirmOffline = false }) { Text("取消") } },
                                )
                            }
                        }
                    },
                )
            }
        },
    ) { padding ->
        FolderContent(
            model,
            onOpenFolder,
            onOpenViewer,
            Modifier.edgeToEdgeContentPadding(padding, consumeBottom = false),
            bottomPadding = padding.calculateBottomPadding(),
        )
    }

    renameThisFolder?.let { folder ->
        RenameDialog(
            title = "重命名文件夹",
            label = "新文件夹名",
            initial = folder.name,
            onDismiss = { renameThisFolder = null },
            onConfirm = { newName ->
                renameThisFolder = null
                scope.launch {
                    when (val res = renameFolderOnServer(connection, folder.id, newName)) {
                        is LibraryResult.Ok -> {
                            Toast.makeText(context, "文件夹已重命名为 ${res.value.name}", Toast.LENGTH_SHORT).show()
                            model.revalidate()
                        }
                        is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                    }
                }
            },
        )
    }
    moveThisFolder?.let { folder ->
        MoveFolderPickerDialog(
            title = "移动文件夹",
            connection = connection,
            excludeSubtreeId = folder.id,
            onDismiss = { moveThisFolder = null },
            onConfirm = { parentId, parentPath ->
                moveThisFolder = null
                scope.launch {
                    when (val res = moveFolderOnServer(connection, folder.id, parentId, parentPath)) {
                        is LibraryResult.Ok -> {
                            Toast.makeText(context, "已移动文件夹 ${res.value.name}", Toast.LENGTH_SHORT).show()
                            model.revalidate()
                        }
                        is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                    }
                }
            },
        )
    }
    deleteThisFolder?.let { folder ->
        DeleteConfirmDialog(
            title = "删除文件夹",
            message = "将文件夹“${folder.name}”（共 ${folder.totalCount} 项）移入电脑的回收站？",
            onDismiss = { deleteThisFolder = null },
            onConfirm = {
                deleteThisFolder = null
                scope.launch {
                    when (val res = deleteFolderOnServer(connection, folder.id)) {
                        is LibraryResult.Ok -> {
                            Toast.makeText(context, "已将文件夹移入回收站", Toast.LENGTH_SHORT).show()
                            onBack()
                        }
                        is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                    }
                }
            },
        )
    }
    moveSelection?.let { selectedItems ->
        MoveFolderPickerDialog(
            title = "移动 ${selectedItems.size} 项到文件夹",
            connection = connection,
            onDismiss = { moveSelection = null },
            onConfirm = { targetId, targetPath ->
                moveSelection = null
                scope.launch {
                    when (val res = moveMediaOnServer(connection, selectedItems.map { it.id }, targetId, targetPath)) {
                        is LibraryResult.Ok -> {
                            model.selection.clear()
                            val dest = res.value.targetPath.ifEmpty { "根目录" }
                            Toast.makeText(context, "已将 ${res.value.moved.size} 项移动到 $dest", Toast.LENGTH_SHORT).show()
                            model.revalidate()
                        }
                        is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                    }
                }
            },
        )
    }
    deleteSelection?.let { selectedItems ->
        DeleteConfirmDialog(
            title = "移入回收站",
            message = "将选中的 ${selectedItems.size} 项照片/视频移入电脑的回收站？",
            onDismiss = { deleteSelection = null },
            onConfirm = {
                deleteSelection = null
                scope.launch {
                    when (val res = deleteMediaOnServer(connection, selectedItems.map { it.id })) {
                        is LibraryResult.Ok -> {
                            model.selection.clear()
                            Toast.makeText(context, "已将 ${res.value.deletedIds.size} 项移入回收站", Toast.LENGTH_SHORT).show()
                            model.revalidate()
                        }
                        is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                    }
                }
            },
        )
    }
}

/** Subfolders as album cards, then the folder's own items as a grid. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun FolderContent(
    model: FolderViewModel,
    onOpenFolder: (Long) -> Unit,
    onOpenViewer: () -> Unit,
    modifier: Modifier = Modifier,
    bottomPadding: Dp = 0.dp,
) {
    val detail = model.detail
    val connection = LocalConnection.current
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var renameFolder by remember { mutableStateOf<FolderSummary?>(null) }
    var moveFolder by remember { mutableStateOf<FolderSummary?>(null) }
    var deleteFolder by remember { mutableStateOf<FolderSummary?>(null) }
    var renameMedia by remember { mutableStateOf<Pair<MediaItem, String>?>(null) }
    var moveMedia by remember { mutableStateOf<MediaItem?>(null) }
    var deleteMedia by remember { mutableStateOf<MediaItem?>(null) }

    LaunchedEffect(model, Favorites.changes) {
        if (model.favoritesOnly && model.loadedChanges >= 0 && model.loadedChanges != Favorites.changes) model.refresh()
    }
    PullToRefreshBox(isRefreshing = model.loading && detail != null, onRefresh = model::refresh, modifier = modifier.fillMaxSize()) {
        when {
            detail == null && model.error != null -> CenterMessage(model.error!!)
            detail == null -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
            else -> androidx.compose.foundation.layout.BoxWithConstraints(Modifier.fillMaxSize()) {
                val grid = MixedGrid(maxWidth)
                val gridState = rememberLazyGridState()
                val selecting = model.selection.isNotEmpty()
                LazyVerticalGrid(
                    columns = GridCells.Fixed(grid.columns),
                    state = gridState,
                    contentPadding = PaddingValues(bottom = bottomPadding),
                    modifier = Modifier.fillMaxSize().testTag("folderGrid").pinchToChangeColumns(),
                ) {
                    items(detail.children, key = { "f${it.id}" }, span = { GridItemSpan(grid.folderSpan) }) { child ->
                        FolderCard(
                            child,
                            onClick = { onOpenFolder(child.id) },
                            onRename = { renameFolder = it },
                            onMove = { moveFolder = it },
                            onDelete = { deleteFolder = it },
                        )
                    }
                    if (model.items.isNotEmpty()) {
                        if (detail.children.isNotEmpty()) {
                            item(key = "mediaHeader", span = { GridItemSpan(maxLineSpan) }) {
                                SectionHeader("${model.items.size} 张照片和视频")
                            }
                        }
                        items(model.items.size, key = { "m${model.items[it].id}" }, span = { GridItemSpan(grid.mediaSpan) }) { index ->
                            val item = model.items[index]
                            MediaCell(
                                item,
                                selected = model.selection.containsKey(item.id),
                                selecting = selecting,
                                jumps = setOf(JumpTarget.TIMELINE),
                                onSelect = { model.toggle(item) },
                                onRename = { target ->
                                    scope.launch {
                                        val info = runCatching { connection.media.getMedia(target.id).body() }.getOrNull()
                                        if (info != null) renameMedia = target to info.fileName
                                        else Toast.makeText(context, "无法读取文件名", Toast.LENGTH_SHORT).show()
                                    }
                                },
                                onMove = { moveMedia = it },
                                onDelete = { deleteMedia = it },
                                onClick = {
                                    if (selecting) {
                                        model.toggle(item)
                                    } else {
                                        ViewerSession.source = ListMediaSource(model.items)
                                        ViewerSession.startIndex = index
                                        onOpenViewer()
                                    }
                                },
                            )
                        }
                    }
                    if (detail.children.isEmpty() && model.items.isEmpty()) {
                        item(span = { GridItemSpan(maxLineSpan) }) {
                            CenterMessage(if (model.favoritesOnly) "这里还没有收藏。在大图里点星标收藏照片。" else "这个文件夹是空的。")
                        }
                    }
                }
                val firstItem = detail.children.size + if (detail.children.isNotEmpty()) 1 else 0
                val jumpTo = PhotoJump.pendingFor(JumpTarget.FOLDER)
                LaunchedEffect(jumpTo, model.items) {
                    val item = jumpTo ?: return@LaunchedEffect
                    val index = model.items.indexOfFirst { it.id == item.id }
                    if (index < 0) return@LaunchedEffect
                    gridState.scrollToItem(firstItem + index, -gridState.layoutInfo.viewportSize.height / 3)
                    PhotoJump.take(item)
                }
                GridScrollbar(gridState, bottomPadding = bottomPadding) { index -> model.items.getOrNull(index - firstItem)?.let { formatDay(it.takenAt.take(10)) } }
            }
        }
    }

    renameFolder?.let { folder ->
        RenameDialog("重命名文件夹", "新文件夹名", folder.name, onDismiss = { renameFolder = null }) { newName ->
            renameFolder = null
            scope.launch {
                when (val res = renameFolderOnServer(connection, folder.id, newName)) {
                    is LibraryResult.Ok -> {
                        Toast.makeText(context, "已重命名为 ${res.value.name}", Toast.LENGTH_SHORT).show()
                        model.revalidate()
                    }
                    is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                }
            }
        }
    }
    moveFolder?.let { folder ->
        MoveFolderPickerDialog("移动文件夹", connection, excludeSubtreeId = folder.id, onDismiss = { moveFolder = null }) { parentId, parentPath ->
            moveFolder = null
            scope.launch {
                when (val res = moveFolderOnServer(connection, folder.id, parentId, parentPath)) {
                    is LibraryResult.Ok -> {
                        Toast.makeText(context, "已移动文件夹 ${res.value.name}", Toast.LENGTH_SHORT).show()
                        model.revalidate()
                    }
                    is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                }
            }
        }
    }
    deleteFolder?.let { folder ->
        DeleteConfirmDialog("删除文件夹", "将文件夹“${folder.name}”（共 ${folder.totalCount} 项）移入电脑的回收站？", onDismiss = { deleteFolder = null }) {
            deleteFolder = null
            scope.launch {
                when (val res = deleteFolderOnServer(connection, folder.id)) {
                    is LibraryResult.Ok -> {
                        Toast.makeText(context, "已将文件夹移入回收站", Toast.LENGTH_SHORT).show()
                        model.revalidate()
                    }
                    is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                }
            }
        }
    }
    renameMedia?.let { (item, fileName) ->
        RenameDialog("重命名文件", "新文件名", fileName, onDismiss = { renameMedia = null }) { newName ->
            renameMedia = null
            scope.launch {
                when (val res = renameMediaOnServer(connection, item.id, newName)) {
                    is LibraryResult.Ok -> {
                        Toast.makeText(context, "已重命名为 ${res.value.detail.fileName}", Toast.LENGTH_SHORT).show()
                        model.revalidate()
                    }
                    is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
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
                        Toast.makeText(context, "已移动到 $dest", Toast.LENGTH_SHORT).show()
                        model.revalidate()
                    }
                    is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                }
            }
        }
    }
    deleteMedia?.let { item ->
        DeleteConfirmDialog("移入回收站", "将这项照片/视频移入电脑的回收站？", onDismiss = { deleteMedia = null }) {
            deleteMedia = null
            scope.launch {
                when (val res = deleteMediaOnServer(connection, listOf(item.id))) {
                    is LibraryResult.Ok -> {
                        Toast.makeText(context, "已移入回收站", Toast.LENGTH_SHORT).show()
                        model.revalidate()
                    }
                    is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                }
            }
        }
    }
}

/** Folders shown with and without the favorites filter are separate models, each keeping its place. */
fun folderModelKey(folderId: Long, favoritesOnly: Boolean) = if (favoritesOnly) "folder-$folderId-favorites" else "folder-$folderId"

/** Switches folders and the timeline between everything and favorites only. */
@Composable
fun FavoritesFilterButton() {
    IconButton(onClick = { Favorites.only = !Favorites.only }, modifier = Modifier.testTag("favoritesFilter")) {
        if (Favorites.only) Icon(Icons.Default.Star, contentDescription = "显示全部", tint = FavoriteColor)
        else Icon(Icons.Default.StarBorder, contentDescription = "只看收藏")
    }
}
