package com.tinyfish.jeekphoto.ui

import android.widget.Toast
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.LocalTextStyle
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import coil3.compose.AsyncImage
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.offline.OfflineKind
import com.tinyfish.jeekphoto.offline.OfflineSet
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

/** Kept-offline folders, dates and selections with their download progress. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun OfflineManagerScreen(onOpenSet: (String) -> Unit, onBack: () -> Unit) {
    val compactLandscape = isCompactLandscape()
    val scrollBehavior = if (compactLandscape) TopAppBarDefaults.enterAlwaysScrollBehavior() else null
    LaunchedEffect(compactLandscape) {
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
                    Text(
                        "离线内容",
                        style = if (compactLandscape) MaterialTheme.typography.titleMedium else LocalTextStyle.current,
                    )
                },
                navigationIcon = { IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回") } },
            )
        },
    ) { padding ->
        OfflineContent(
            onOpenSet,
            Modifier.edgeToEdgeContentPadding(padding, consumeBottom = false),
            bottomPadding = padding.calculateBottomPadding(),
        )
    }
}

@Composable
private fun OfflineContent(onOpenSet: (String) -> Unit, modifier: Modifier, bottomPadding: Dp = 0.dp) {
    val store = JeekPhotoApp.instance.offline
    val sets by store.sets.collectAsState()
    var deleting by remember { mutableStateOf<OfflineSet?>(null) }
    val sizeBytes by produceState(0L, sets) {
        value = withContext(Dispatchers.IO) { store.sizeBytes() }
    }

    if (sets.isEmpty()) {
        CenterMessage("在文件夹右上角点下载按钮，或者在时间页长按选择照片，就能把它们保存到手机上，没有网络也能看。", modifier)
        return
    }

    LazyColumn(
        modifier.fillMaxSize().testTag("offlineList"),
        contentPadding = PaddingValues(bottom = bottomPadding),
    ) {
        item {
            Text(
                "共 ${sets.sumOf { it.entries.size }} 项，占用 ${sizeBytes / 1024 / 1024} MB",
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(16.dp),
            )
        }
        items(sets, key = { it.id }) { set ->
            Row(
                Modifier.fillMaxWidth().clickable { onOpenSet(set.id) }.padding(horizontal = 16.dp, vertical = 8.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Box(Modifier.size(72.dp).clip(RoundedCornerShape(8.dp)).background(MaterialTheme.colorScheme.surfaceVariant)) {
                    set.cover?.let { cover ->
                        AsyncImage(
                            model = LocalConnection.current.thumbUrl(cover.id, cover.version, cover.hdr && LocalHdrThumbs.current, cover.imageRev),
                            imageLoader = LocalThumbLoader.current,
                            contentDescription = null,
                            contentScale = ContentScale.Crop,
                            modifier = Modifier.fillMaxSize(),
                        )
                    }
                }
                Column(Modifier.weight(1f).padding(horizontal = 12.dp)) {
                    Text(set.title, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    Text(
                        listOf(set.subtitle, if (set.isComplete) "${set.entries.size} 项，已全部下载" else "已下载 ${set.doneCount} / ${set.entries.size}")
                            .filter { it.isNotEmpty() }.joinToString(" · "),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    if (!set.isComplete) {
                        LinearProgressIndicator(
                            progress = { set.doneCount.toFloat() / set.entries.size.coerceAtLeast(1) },
                            modifier = Modifier.fillMaxWidth().padding(top = 6.dp),
                        )
                    }
                }
                IconButton(onClick = { deleting = set }) { Icon(Icons.Default.Delete, contentDescription = "删除") }
            }
        }
    }

    deleting?.let { set ->
        AlertDialog(
            onDismissRequest = { deleting = null },
            title = { Text("删除离线内容") },
            text = { Text("从手机上删除“${set.title}”的 ${set.entries.size} 项离线内容？电脑上的照片不受影响。") },
            confirmButton = {
                TextButton(onClick = {
                    store.delete(set.id)
                    deleting = null
                }) { Text("删除") }
            },
            dismissButton = { TextButton(onClick = { deleting = null }) { Text("取消") } },
        )
    }
}

/** The items of one offline set; works without a network. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun OfflineSetScreen(setId: String, onOpenViewer: () -> Unit, onBack: () -> Unit) {
    val sets by JeekPhotoApp.instance.offline.sets.collectAsState()
    val set = sets.firstOrNull { it.id == setId }
    // Newest first, like the timeline, so each day is one section.
    val items = remember(set) { set?.entries?.map { it.toMediaItem() }?.sortedByDescending { it.takenAt } ?: emptyList() }
    val sections = remember(items) { DaySections(items) }
    val compactLandscape = isCompactLandscape()
    val scrollBehavior = if (compactLandscape) TopAppBarDefaults.enterAlwaysScrollBehavior() else null
    LaunchedEffect(setId, compactLandscape) {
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
                    Text(
                        set?.title ?: "",
                        style = if (compactLandscape) MaterialTheme.typography.titleMedium else LocalTextStyle.current,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                },
                navigationIcon = { IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回") } },
            )
        },
    ) { padding ->
        val bottomPadding = padding.calculateBottomPadding()
        BoxWithConstraints(Modifier.fillMaxSize().edgeToEdgeContentPadding(padding, consumeBottom = false)) {
            val gridState = rememberLazyGridState()
            LazyVerticalGrid(
                GridCells.Fixed(GridColumns.forWidth(maxWidth)),
                Modifier.fillMaxSize().testTag("offlineSetGrid").pinchToChangeColumns(),
                state = gridState,
                contentPadding = PaddingValues(bottom = bottomPadding),
            ) {
                daySections(sections, "") { index ->
                    MediaCell(items[index], onClick = {
                        ViewerSession.source = ListMediaSource(items)
                        ViewerSession.startIndex = index
                        onOpenViewer()
                    })
                }
            }
            GridScrollbar(gridState, bottomPadding = bottomPadding) { index -> sections.dayAt(index)?.let(::formatDay) }
        }
    }
}

/** Adds items to the offline store and tells the user. */
fun keepOffline(context: android.content.Context, kind: OfflineKind, title: String, subtitle: String, items: List<MediaItem>) {
    if (items.isEmpty()) {
        Toast.makeText(context, "没有可以保存的照片", Toast.LENGTH_SHORT).show()
        return
    }
    JeekPhotoApp.instance.offline.add(kind, title, subtitle, items)
    Toast.makeText(context, "已加入离线下载：${items.size} 项，约 ${formatBytes(downloadSize(items))}", Toast.LENGTH_SHORT).show()
}

/** Rough download size: originals and videos plus about 300 KB of thumbnail and preview per item. */
fun downloadSize(items: List<MediaItem>): Long =
    items.sumOf { it.propertySize + 300L * 1024 }

fun formatBytes(bytes: Long): String = when {
    bytes >= 1024L * 1024 * 1024 -> "%.1f GB".format(bytes / 1024.0 / 1024 / 1024)
    else -> "${(bytes / 1024 / 1024).coerceAtLeast(1)} MB"
}
