package com.tinyfish.jeekphoto.ui

import android.content.Intent
import android.database.ContentObserver
import android.net.Uri
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.grid.*
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.DeleteOutline
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import coil3.ImageLoader
import coil3.compose.AsyncImage
import coil3.request.ImageRequest
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.data.LocalPhoto
import com.tinyfish.jeekphoto.data.LocalPhotos
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch
import me.saket.telephoto.ExperimentalTelephotoApi
import me.saket.telephoto.zoomable.coil3.ZoomableAsyncImage

/** Independent of pairing and the remote viewer: every image is opened through a local content URI. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun LocalPhotosScreen(onBack: (() -> Unit)? = null, bottomBar: @Composable () -> Unit = {}) {
    val context = LocalContext.current
    val settings = JeekPhotoApp.instance.settings
    val custom by settings.localAlbums.collectAsState(initial = emptyList())
    val albums = LocalPhotos.defaults + custom
    var selected by rememberSaveable { mutableStateOf("photos") }
    val album = albums.firstOrNull { it.id == selected } ?: albums.first()
    val scope = rememberCoroutineScope()
    val loader = remember(context) { ImageLoader.Builder(context).build() }
    DisposableEffect(loader) { onDispose { loader.shutdown() } }
    var revision by remember { mutableIntStateOf(0) }
    var fullAccess by remember { mutableStateOf(LocalPhotos.fullAccess(context)) }
    var hasAccess by remember { mutableStateOf(LocalPhotos.hasAccess(context)) }
    var photos by remember { mutableStateOf<List<LocalPhoto>>(emptyList()) }
    var loading by remember { mutableStateOf(true) }
    var error by remember { mutableStateOf<String?>(null) }
    var actionError by remember { mutableStateOf<String?>(null) }
    var viewer by rememberSaveable { mutableIntStateOf(-1) }
    var viewerPhotos by remember { mutableStateOf<List<LocalPhoto>>(emptyList()) }
    var removing by remember { mutableStateOf(false) }
    fun refresh() {
        fullAccess = LocalPhotos.fullAccess(context)
        hasAccess = LocalPhotos.hasAccess(context)
        revision++
    }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) { refresh() }
    val directory = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        if (uri != null) scope.launch {
            try {
                context.contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
                val added = LocalPhotos.album(context, uri)
                settings.saveLocalAlbums(custom + added)
                selected = added.id
                actionError = null
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                actionError = "无法添加目录，请重新选择：${e.message.orEmpty()}"
            }
        }
    }
    LifecycleEventEffect(Lifecycle.Event.ON_RESUME) { refresh() }
    DisposableEffect(context) {
        val observer = object : ContentObserver(Handler(Looper.getMainLooper())) {
            override fun onChange(selfChange: Boolean) { revision++ }
        }
        context.contentResolver.registerContentObserver(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true, observer)
        onDispose { context.contentResolver.unregisterContentObserver(observer) }
    }
    LaunchedEffect(album.id, revision) {
        loading = true
        error = null
        photos = emptyList()
        try {
            photos = LocalPhotos.load(context, album.id)
        } catch (e: Exception) {
            if (e is CancellationException) throw e
            error = "无法读取照片。请检查照片权限，或移除此目录后重新添加。"
        } finally { loading = false }
    }
    if (viewer >= 0 && viewerPhotos.isNotEmpty()) {
        LocalPhotoViewer(viewerPhotos, viewer.coerceAtMost(viewerPhotos.lastIndex), loader) { viewer = -1 }
        return
    }
    val builtin = album.id in setOf("photos", "screenshots")
    Scaffold(
        topBar = {
            TopAppBar(title = { Text("手机照片") }, navigationIcon = {
                if (onBack != null) IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, "返回") }
            }, actions = {
                IconButton(onClick = { refresh() }, modifier = Modifier.testTag("refreshLocalPhotos")) { Icon(Icons.Default.Refresh, "刷新") }
                if (!builtin) IconButton(onClick = { removing = true }, modifier = Modifier.testTag("removeLocalAlbum")) {
                    Icon(Icons.Default.DeleteOutline, "移除目录")
                }
                IconButton(onClick = { directory.launch(null) }, modifier = Modifier.testTag("addLocalAlbum")) { Icon(Icons.Default.Add, "添加目录") }
            })
        },
        bottomBar = bottomBar,
    ) { padding ->
        Column(Modifier.fillMaxSize().padding(padding)) {
            Row(Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()).padding(horizontal = 12.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                albums.forEach { item ->
                    FilterChip(selected = album.id == item.id, onClick = { selected = item.id },
                        label = { Text(item.name) }, modifier = Modifier.testTag("localAlbum_${item.id}"))
                }
            }
            actionError?.let { Text(it, color = MaterialTheme.colorScheme.error, modifier = Modifier.padding(12.dp)) }
            if (builtin && !fullAccess) {
                Column(Modifier.padding(horizontal = 16.dp)) {
                    Text(if (hasAccess) "仅显示已授权的照片。" else "允许访问手机照片后，即可按天浏览照片和截图。")
                    TextButton(onClick = { permission.launch(LocalPhotos.permissions()) }, modifier = Modifier.testTag("grantLocalPhotos")) {
                        Text(if (hasAccess) "管理照片授权" else "授权访问照片")
                    }
                    if (!hasAccess) TextButton(onClick = {
                        context.startActivity(Intent(android.provider.Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:${context.packageName}")))
                    }) { Text("打开系统设置") }
                }
            }
            when {
                loading -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
                error != null -> CenterMessage(error!!)
                photos.isEmpty() -> CenterMessage(if (builtin && !hasAccess) "也可以通过右上角添加目录单独授权。" else "这个目录还没有照片。")
                else -> key(album.id) {
                    val groups = remember(photos) { photos.groupBy { it.day } }
                    val indexes = remember(photos) { photos.withIndex().associate { it.value.uri to it.index } }
                    val grid = rememberLazyGridState()
                    BoxWithConstraints(Modifier.weight(1f)) {
                        LazyVerticalGrid(GridCells.Fixed(GridColumns.forWidth(maxWidth)), state = grid,
                            modifier = Modifier.fillMaxSize().pinchToChangeColumns().testTag("localPhotoGrid")) {
                            groups.forEach { (day, items) ->
                                item(key = "day_$day", span = { GridItemSpan(maxLineSpan) }) { SectionHeader("${formatDay(day)}  ${items.size} 项") }
                                items(items, key = { it.uri.toString() }) { photo ->
                                    AsyncImage(model = photo.uri, imageLoader = loader, contentDescription = photo.name, contentScale = ContentScale.Crop,
                                        modifier = Modifier.aspectRatio(1f).padding(1.dp).background(MaterialTheme.colorScheme.surfaceVariant)
                                            .testTag("localPhoto_${indexes.getValue(photo.uri)}").clickable {
                                                viewerPhotos = photos
                                                viewer = indexes.getValue(photo.uri)
                                            })
                                }
                            }
                        }
                        GridScrollbar(grid)
                    }
                }
            }
        }
    }
    if (removing) AlertDialog(onDismissRequest = { removing = false }, title = { Text("移除目录？") },
        text = { Text("从列表移除“${album.name}”，手机中的照片会保留。") },
        confirmButton = { TextButton(onClick = {
            scope.launch {
                settings.saveLocalAlbums(custom.filter { it.id != album.id })
                runCatching { context.contentResolver.releasePersistableUriPermission(Uri.parse(album.id), Intent.FLAG_GRANT_READ_URI_PERMISSION) }
                selected = "photos"
                removing = false
            }
        }) { Text("移除") } }, dismissButton = { TextButton(onClick = { removing = false }) { Text("取消") } })
}

@OptIn(ExperimentalMaterial3Api::class, ExperimentalTelephotoApi::class)
@Composable
private fun LocalPhotoViewer(photos: List<LocalPhoto>, start: Int, loader: ImageLoader, onClose: () -> Unit) {
    BackHandler(onBack = onClose)
    val pager = rememberPagerState(initialPage = start) { photos.size }
    val context = LocalContext.current
    Scaffold(containerColor = Color.Black, topBar = {
        TopAppBar(title = {
            Column {
                Text("${pager.currentPage + 1} / ${photos.size}", modifier = Modifier.testTag("localViewerPosition"))
                Text(photos[pager.currentPage].name, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.bodySmall)
            }
        }, navigationIcon = { IconButton(onClick = onClose) { Icon(Icons.AutoMirrored.Filled.ArrowBack, "返回照片") } },
            colors = TopAppBarDefaults.topAppBarColors(containerColor = Color.Black, titleContentColor = Color.White, navigationIconContentColor = Color.White))
    }) { padding ->
        HorizontalPager(pager, key = { photos[it].uri.toString() }, modifier = Modifier.fillMaxSize().padding(padding).testTag("localPhotoViewer")) { index ->
            var failed by remember(photos[index].uri) { mutableStateOf(false) }
            Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                ZoomableAsyncImage(model = ImageRequest.Builder(context).data(photos[index].uri)
                    .listener(onError = { _, _ -> failed = true }).build(), imageLoader = loader,
                    contentDescription = photos[index].name, modifier = Modifier.fillMaxSize())
                if (failed) Text("照片无法读取，可能已被移动或撤销授权。", color = Color.White, modifier = Modifier.padding(24.dp))
            }
        }
    }
}
