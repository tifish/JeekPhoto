package com.tinyfish.jeekphoto.ui

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.DownloadForOffline
import androidx.compose.material.icons.filled.Star
import androidx.compose.material.icons.filled.StarBorder
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.tinyfish.jeekphoto.offline.OfflineKind
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.pulltorefresh.PullToRefreshBox
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import com.tinyfish.jeekphoto.api.models.FolderDetail
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.net.isOfflineCopy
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
            if (!connection.isConnected) runCatching {
                val folder = connection.cached.folders.getFolder(folderId, favoritesParam)
                val media = connection.cached.folders.getFolderMedia(folderId, favorites = favoritesParam)
                if (folder.isSuccessful && media.isSuccessful) {
                    detail = folder.body()
                    items = media.body()?.items ?: emptyList()
                    stale = true
                }
            }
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
                error = "加载失败（HTTP ${folder.code()}）"
            }
        } catch (e: Exception) {
            error = "无法连接服务器 ${connection.config.serverName}，下拉可以重试。"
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
    val connected = connection.state.collectAsState().value is com.tinyfish.jeekphoto.net.ConnectionState.Connected
    androidx.compose.runtime.LaunchedEffect(connected) { if (connected && (model.error != null || model.stale)) model.revalidate() }
    val scope = rememberCoroutineScope()
    val context = LocalContext.current
    val compactLandscape = isCompactLandscape()
    val scrollBehavior = if (compactLandscape) TopAppBarDefaults.enterAlwaysScrollBehavior() else null
    androidx.compose.runtime.LaunchedEffect(folderId, compactLandscape) {
        scrollBehavior?.state?.heightOffset = 0f
        scrollBehavior?.state?.contentOffset = 0f
    }
    Scaffold(
        modifier = Modifier.maybeNestedScroll(scrollBehavior),
        contentWindowInsets = listScaffoldInsets(),
        topBar = {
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
                        if (confirmOffline) {
                            // The list (with sizes) is fetched first, so the dialog can say how much will be downloaded.
                            val items by androidx.compose.runtime.produceState<List<MediaItem>?>(null, folderId) {
                                val favorites = if (favoritesOnly) true else null
                                value = runCatching { connection.folders.getFolderMedia(folderId, recursive = true, favorites = favorites).body()?.items }.getOrNull() ?: emptyList()
                            }
                            AlertDialog(
                                onDismissRequest = { confirmOffline = false },
                                title = { Text("离线保存") },
                                text = {
                                    Text(items?.let { "把“${folder.name}”${if (favoritesOnly) "收藏" else ""}的 ${it.size} 项（含子文件夹，照片含原图）下载到手机上？大约需要 ${formatBytes(downloadSize(it))}。" }
                                        ?: "正在计算大小…")
                                },
                                confirmButton = {
                                    TextButton(onClick = {
                                        confirmOffline = false
                                        keepOffline(context, OfflineKind.FOLDER, folder.name, formatFolderDate(folder.date), items ?: emptyList())
                                    }, enabled = items != null, modifier = Modifier.testTag("confirmOffline")) { Text("下载") }
                                },
                                dismissButton = { TextButton(onClick = { confirmOffline = false }) { Text("取消") } },
                            )
                        }
                    }
                },
            )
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
    androidx.compose.runtime.LaunchedEffect(model, Favorites.changes) {
        if (model.favoritesOnly && model.loadedChanges >= 0 && model.loadedChanges != Favorites.changes) model.refresh()
    }
    PullToRefreshBox(isRefreshing = model.loading && detail != null, onRefresh = model::refresh, modifier = modifier.fillMaxSize()) {
        when {
            detail == null && model.error != null -> CenterMessage(model.error!!)
            detail == null -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
            else -> androidx.compose.foundation.layout.BoxWithConstraints(Modifier.fillMaxSize()) {
                val grid = MixedGrid(maxWidth)
                val gridState = rememberLazyGridState()
                LazyVerticalGrid(
                    columns = GridCells.Fixed(grid.columns),
                    state = gridState,
                    contentPadding = PaddingValues(bottom = bottomPadding),
                    modifier = Modifier.fillMaxSize().testTag("folderGrid").pinchToChangeColumns(),
                ) {
                    items(detail.children, key = { "f${it.id}" }, span = { GridItemSpan(grid.folderSpan) }) { child ->
                        FolderCard(child, onClick = { onOpenFolder(child.id) })
                    }
                    if (model.items.isNotEmpty()) {
                        if (detail.children.isNotEmpty()) {
                            item(key = "mediaHeader", span = { GridItemSpan(maxLineSpan) }) {
                                SectionHeader("${model.items.size} 张照片和视频")
                            }
                        }
                        items(model.items.size, key = { "m${model.items[it].id}" }, span = { GridItemSpan(grid.mediaSpan) }) { index ->
                            MediaCell(model.items[index], jumps = setOf(JumpTarget.TIMELINE), onClick = {
                                ViewerSession.source = ListMediaSource(model.items)
                                ViewerSession.startIndex = index
                                onOpenViewer()
                            })
                        }
                    }
                    if (detail.children.isEmpty() && model.items.isEmpty()) {
                        item(span = { GridItemSpan(maxLineSpan) }) {
                            CenterMessage(if (model.favoritesOnly) "这里还没有收藏。在大图里点星标收藏照片。" else "这个文件夹是空的。")
                        }
                    }
                }
                // Subfolders, then the header over the items when there are subfolders, then the items.
                val firstItem = detail.children.size + if (detail.children.isNotEmpty()) 1 else 0
                // A photo jumped to from another grid; the folder's first answer may still be the offline copy.
                val jumpTo = PhotoJump.pendingFor(JumpTarget.FOLDER)
                androidx.compose.runtime.LaunchedEffect(jumpTo, model.items) {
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
