package com.tinyfish.jeekphoto.ui

import android.widget.Toast
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsetsSides
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.only
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.DriveFileMove
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.CloudDone
import androidx.compose.material.icons.filled.CloudOff
import androidx.compose.material.icons.filled.DeleteOutline
import androidx.compose.material.icons.filled.DownloadForOffline
import androidx.compose.material.icons.filled.Folder
import androidx.compose.material.icons.filled.People
import androidx.compose.material.icons.filled.PhotoLibrary
import androidx.compose.material.icons.filled.Photo
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.SystemUpdate
import androidx.compose.material3.Badge
import androidx.compose.material3.BadgedBox
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.LocalTextStyle
import androidx.compose.material3.NavigationRail
import androidx.compose.material3.NavigationRailItem
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.ui.Alignment
import androidx.compose.ui.unit.dp
import com.tinyfish.jeekphoto.update.AppUpdater
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveableStateHolder
import androidx.compose.runtime.setValue
import com.tinyfish.jeekphoto.api.models.MediaItem
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import com.tinyfish.jeekphoto.offline.OfflineKind
import androidx.lifecycle.viewmodel.compose.viewModel
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.data.HomeTab
import com.tinyfish.jeekphoto.net.ConnectionState
import kotlinx.coroutines.launch

private data class TabInfo(val tab: HomeTab, val label: String, val icon: ImageVector)

private val Tabs = listOf(
    TabInfo(HomeTab.FOLDERS, "文件夹", Icons.Default.Folder),
    TabInfo(HomeTab.TIMELINE, "时间", Icons.Default.PhotoLibrary),
    TabInfo(HomeTab.PEOPLE, "人物", Icons.Default.People),
    TabInfo(HomeTab.SEARCH, "搜索", Icons.Default.Search),
    TabInfo(HomeTab.LOCAL_PHOTOS, "本地", Icons.Default.Photo),
)

/** Tabs that the favorites filter applies to. */
private val FilteredTabs = setOf(HomeTab.FOLDERS, HomeTab.TIMELINE)

/** The tabs; the selected one is remembered across launches (folders the first time). */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun HomeScreen(
    onOpenFolder: (Long) -> Unit,
    onOpenViewer: () -> Unit,
    onOpenSettings: () -> Unit,
    onOpenSyncSettings: () -> Unit,
    onOpenPerson: (String, String) -> Unit,
) {
    val app = JeekPhotoApp.instance
    val connection = LocalConnection.current
    val tab by app.settings.lastTab.collectAsState(initial = null)
    val state by connection.state.collectAsState()
    val update by AppUpdater.available.collectAsState()
    val moveJobs by app.moveQueue.jobs.collectAsState()
    val remoteMoveUpdates by app.moveQueue.remoteUpdates.collectAsState()
    val remoteSyncUpdates by app.photoSync.remoteUpdates.collectAsState()
    val activeMoveCount = moveJobs.count { it.isActive || it.status == com.tinyfish.jeekphoto.data.MoveJobStatus.FAILED }
    val scope = rememberCoroutineScope()
    val selected = tab ?: return
    val compactLandscape = isCompactLandscape()

    // Filtering by favorites switches to models of their own, so each view keeps its place.
    val favoritesOnly = Favorites.only
    val folders: FolderViewModel = viewModel(key = folderModelKey(0, favoritesOnly)) { FolderViewModel(connection, 0, favoritesOnly) }
    val timeline: TimelineViewModel = viewModel(key = if (favoritesOnly) "timeline-favorites" else "timeline") { TimelineViewModel(connection, favoritesOnly) }
    val search: SearchViewModel = viewModel(key = "search") { SearchViewModel(connection) }
    val people: PeopleViewModel = viewModel(key = "people") { PeopleViewModel(connection) }

    val context = LocalContext.current
    LaunchedEffect(state is ConnectionState.Connected) {
        // Lists shown from their offline copy (or not at all) come again from the server.
        if (state is ConnectionState.Connected) {
            if (folders.error != null || folders.stale) folders.revalidate()
            if (timeline.error != null || timeline.stale) timeline.revalidate()
            if (people.error != null || people.stale) people.revalidate()
        }
    }
    LaunchedEffect(remoteMoveUpdates, remoteSyncUpdates) {
        if (remoteMoveUpdates > 0L || remoteSyncUpdates > 0L) {
            folders.revalidate()
            timeline.revalidate()
            people.revalidate()
        }
    }
    LaunchedEffect(LibraryChanges.version) {
        if (LibraryChanges.version > 0) {
            folders.revalidate()
            timeline.revalidate()
            people.revalidate()
        }
    }
    var moveSelection by remember { mutableStateOf<List<MediaItem>?>(null) }
    var deleteSelection by remember { mutableStateOf<List<MediaItem>?>(null) }
    val localPhotosState = rememberSaveableStateHolder()
    val bottomBar: @Composable () -> Unit = {
        NavigationBar {
            Tabs.forEach { info ->
                NavigationBarItem(
                    selected = selected == info.tab,
                    onClick = { scope.launch { app.settings.setLastTab(info.tab) } },
                    icon = {
                        if (info.tab == HomeTab.LOCAL_PHOTOS && activeMoveCount > 0) {
                            BadgedBox(badge = { Badge { Text("$activeMoveCount") } }) { Icon(info.icon, contentDescription = null) }
                        } else {
                            Icon(info.icon, contentDescription = null)
                        }
                    },
                    label = { Text(info.label, maxLines = 1, overflow = TextOverflow.Ellipsis) },
                    modifier = Modifier.testTag("tab_${info.tab.name}"),
                )
            }
        }
    }
    val navigationRail: @Composable () -> Unit = {
        NavigationRail(
            containerColor = MaterialTheme.colorScheme.surfaceContainer,
            windowInsets = safeBarInsets().only(WindowInsetsSides.Vertical + WindowInsetsSides.Start),
        ) {
            Column(
                modifier = Modifier.weight(1f).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(2.dp, Alignment.CenterVertically),
                horizontalAlignment = Alignment.CenterHorizontally,
            ) {
                Tabs.forEach { info ->
                    NavigationRailItem(
                        selected = selected == info.tab,
                        onClick = { scope.launch { app.settings.setLastTab(info.tab) } },
                        icon = {
                            if (info.tab == HomeTab.LOCAL_PHOTOS && activeMoveCount > 0) {
                                BadgedBox(badge = { Badge { Text("$activeMoveCount") } }) { Icon(info.icon, contentDescription = null) }
                            } else {
                                Icon(info.icon, contentDescription = null)
                            }
                        },
                        label = { Text(info.label, maxLines = 1, overflow = TextOverflow.Ellipsis) },
                        modifier = Modifier.testTag("tab_${info.tab.name}"),
                    )
                }
            }
        }
    }
    if (selected == HomeTab.LOCAL_PHOTOS) {
        localPhotosState.SaveableStateProvider(HomeTab.LOCAL_PHOTOS.name) {
            LocalPhotosScreen(
                bottomBar = if (compactLandscape) null else bottomBar,
                navigationRail = if (compactLandscape) navigationRail else null,
                onOpenSettings = onOpenSettings,
                onOpenSyncSettings = onOpenSyncSettings,
                updateVersion = update?.versionCode,
                onOpenUpdate = if (update != null) AppUpdater::offer else null,
                connection = connection,
            )
        }
        return
    }
    val activeSelection = when (selected) {
        HomeTab.TIMELINE -> timeline.selection
        HomeTab.FOLDERS -> folders.selection
        else -> null
    }
    val selecting = activeSelection?.isNotEmpty() == true
    BackHandler(enabled = selecting) { activeSelection?.clear() }
    val allowCollapse = compactLandscape && !selecting && (selected != HomeTab.SEARCH || search.result != null)
    val scrollBehavior = if (allowCollapse) TopAppBarDefaults.enterAlwaysScrollBehavior() else null
    LaunchedEffect(selected, selecting, compactLandscape) {
        scrollBehavior?.state?.heightOffset = 0f
        scrollBehavior?.state?.contentOffset = 0f
    }
    Row(Modifier.fillMaxSize()) {
        if (compactLandscape) navigationRail()
        Scaffold(
            modifier = Modifier.weight(1f).maybeNestedScroll(scrollBehavior),
            contentWindowInsets = listScaffoldInsets(hasStartRail = compactLandscape),
            topBar = {
                if (selecting && activeSelection != null) {
                    TopAppBar(
                        expandedHeight = listTopBarHeight(compactLandscape),
                        windowInsets = listTopBarInsets(hasStartRail = compactLandscape),
                        title = {
                            Text(
                                "已选 ${activeSelection.size} 项",
                                style = if (compactLandscape) MaterialTheme.typography.titleMedium else LocalTextStyle.current,
                            )
                        },
                        navigationIcon = {
                            IconButton(onClick = { activeSelection.clear() }) { Icon(Icons.Default.Close, contentDescription = "取消选择") }
                        },
                        actions = {
                            IconButton(
                                onClick = { moveSelection = activeSelection.values.toList() },
                                modifier = Modifier.testTag("moveSelection"),
                            ) {
                                Icon(Icons.AutoMirrored.Filled.DriveFileMove, contentDescription = "移动到文件夹")
                            }
                            IconButton(
                                onClick = { deleteSelection = activeSelection.values.toList() },
                                modifier = Modifier.testTag("deleteSelection"),
                            ) {
                                Icon(Icons.Default.DeleteOutline, contentDescription = "移入回收站")
                            }
                            IconButton(onClick = {
                                val items = activeSelection.values.sortedByDescending { it.takenAt }
                                if (items.isEmpty()) return@IconButton
                                val range = listOf(items.last().takenAt, items.first().takenAt).map { formatTaken(it).substringBefore(' ') }.distinct()
                                keepOffline(context, OfflineKind.SELECTION, "选中的 ${items.size} 项", range.joinToString(" ~ "), items)
                                activeSelection.clear()
                            }, modifier = Modifier.testTag("keepSelection")) {
                                Icon(Icons.Default.DownloadForOffline, contentDescription = "离线保存")
                            }
                        },
                    )
                    return@Scaffold
                }
                TopAppBar(
                    expandedHeight = if (compactLandscape && selected == HomeTab.SEARCH) 52.dp else listTopBarHeight(compactLandscape),
                    windowInsets = listTopBarInsets(hasStartRail = compactLandscape),
                    scrollBehavior = scrollBehavior,
                    title = {
                        if (compactLandscape && selected == HomeTab.SEARCH) {
                            CompactSearchBar(search, Modifier.fillMaxWidth().padding(end = 4.dp))
                        } else {
                            val title = if (selected == HomeTab.FOLDERS) connection.config.serverName.ifBlank { "JeekPhoto" } else Tabs.first { it.tab == selected }.label
                            Text(
                                if (favoritesOnly && selected in FilteredTabs) "$title · 收藏" else title,
                                style = if (compactLandscape) MaterialTheme.typography.titleMedium else LocalTextStyle.current,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                            )
                        }
                    },
                    actions = {
                        if (selected in FilteredTabs) FavoritesFilterButton()
                        val (icon, tint) = when (state) {
                            is ConnectionState.Connected -> Icons.Default.CloudDone to MaterialTheme.colorScheme.primary
                            is ConnectionState.Offline -> Icons.Default.CloudOff to MaterialTheme.colorScheme.error
                            ConnectionState.Connecting -> Icons.Default.CloudOff to MaterialTheme.colorScheme.onSurfaceVariant
                        }
                        update?.let { release ->
                            TextButton(onClick = AppUpdater::offer, modifier = Modifier.testTag("updateButton")) {
                                BadgedBox(badge = { Badge() }) { Icon(Icons.Default.SystemUpdate, contentDescription = null) }
                                Text("更新到 ${release.versionCode}", Modifier.padding(start = 6.dp))
                            }
                        }
                        IconButton(onClick = { connection.reconnect() }) { Icon(icon, contentDescription = "连接状态", tint = tint) }
                        IconButton(onClick = onOpenSettings, modifier = Modifier.testTag("settingsButton")) {
                            Icon(Icons.Default.Settings, contentDescription = "设置")
                        }
                    },
                )
            },
            bottomBar = { if (!compactLandscape) bottomBar() },
        ) { padding ->
            val modifier = Modifier.edgeToEdgeContentPadding(padding, consumeBottom = !compactLandscape)
            val bottomPadding = if (compactLandscape) padding.calculateBottomPadding() else 0.dp
            Column(modifier.fillMaxSize()) {
                SyncProgressBanner(connection = connection, onOpenSyncSettings = onOpenSyncSettings)
                val contentModifier = Modifier.weight(1f).fillMaxWidth()
                when (selected) {
                    HomeTab.FOLDERS -> FolderContent(folders, onOpenFolder, onOpenViewer, contentModifier, bottomPadding)
                    HomeTab.TIMELINE -> TimelineContent(timeline, onOpenViewer, contentModifier, bottomPadding)
                    HomeTab.PEOPLE -> PeopleContent(people, onOpenPerson, contentModifier, bottomPadding)
                    HomeTab.SEARCH -> SearchContent(search, onOpenFolder, onOpenViewer, onOpenPerson, contentModifier, showSearchField = !compactLandscape, bottomPadding = bottomPadding)
                    HomeTab.LOCAL_PHOTOS -> Unit // Rendered with its own app bar and full-screen viewer above.
                }
            }
        }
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
                            activeSelection?.clear()
                            val dest = res.value.targetPath.ifEmpty { "根目录" }
                            Toast.makeText(context, "已将 ${res.value.moved.size} 项移动到 $dest", Toast.LENGTH_SHORT).show()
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
                            activeSelection?.clear()
                            Toast.makeText(context, "已将 ${res.value.deletedIds.size} 项移入回收站", Toast.LENGTH_SHORT).show()
                        }
                        is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                    }
                }
            },
        )
    }
}
