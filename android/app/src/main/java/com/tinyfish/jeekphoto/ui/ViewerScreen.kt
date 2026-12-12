package com.tinyfish.jeekphoto.ui

import android.app.Activity
import android.content.pm.ActivityInfo
import android.os.Build
import com.tinyfish.jeekphoto.BuildConfig
import androidx.activity.compose.BackHandler
import androidx.activity.compose.LocalActivity
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.background
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.height
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.HighQuality
import androidx.compose.material.icons.filled.Info
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material.icons.filled.PlayCircle
import androidx.compose.material.icons.filled.RotateLeft
import androidx.compose.material.icons.filled.RotateRight
import androidx.compose.material.icons.filled.Star
import androidx.compose.material.icons.filled.StarBorder
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import coil3.memory.MemoryCache
import coil3.compose.asPainter
import androidx.compose.foundation.Image
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.ui.layout.ContentScale
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withTimeoutOrNull
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import coil3.compose.AsyncImage
import coil3.request.ImageRequest
import coil3.request.crossfade
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.data.PhotoCoordinates
import com.tinyfish.jeekphoto.api.models.MediaDetail
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.api.models.MediaKind
import com.tinyfish.jeekphoto.api.models.RotateRequest
import com.tinyfish.jeekphoto.net.ServerConnection
import android.widget.Toast
import androidx.compose.animation.core.Animatable
import kotlin.math.sin
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.input.pointer.positionChange
import androidx.compose.ui.input.pointer.util.VelocityTracker
import kotlin.math.abs
import kotlinx.coroutines.launch
import me.saket.telephoto.ExperimentalTelephotoApi
import me.saket.telephoto.zoomable.coil3.ZoomableAsyncImage
import me.saket.telephoto.zoomable.rememberZoomableImageState

/** Long side of the server's preview image; originals larger than this are worth loading. */
private const val PreviewSize = 1920

/**
 * Full-screen pager over the list the user came from. Pinch to zoom, swipe sideways to move,
 * flick down to close, flick up for details. On Wi-Fi zooming in loads the original; on mobile
 * data a button does.
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ViewerScreen(onClose: () -> Unit) {
    val source = remember { ViewerSession.source }
    val pager = rememberPagerState(initialPage = ViewerSession.startIndex) { source.count }
    // Opens with just the photo; a tap shows the top bar.
    var chromeVisible by remember { mutableStateOf(false) }
    var infoFor by remember { mutableStateOf<MediaItem?>(null) }
    var moreMenu by remember { mutableStateOf(false) }
    var renameTarget by remember { mutableStateOf<Pair<MediaItem, String>?>(null) }
    var moveTarget by remember { mutableStateOf<Pair<MediaItem, String>?>(null) }
    var deleteTarget by remember { mutableStateOf<MediaItem?>(null) }
    var originalItemId by remember { mutableStateOf<Long?>(null) }
    val rotation = remember { Rotation() }
    val connection = LocalConnection.current
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val itemAt = { index: Int -> source.itemAt(index)?.let(MediaUpdates::latest) }

    ImmersiveMode(enabled = !chromeVisible)
    HdrMode(enabled = itemAt(pager.currentPage)?.hdr == true)
    BackHandler(onBack = onClose)
    LaunchedEffect(pager) {
        snapshotFlow { pager.currentPage }.collect {
            ViewerSession.startIndex = it
            // Leaving a photo settles its turns.
            rotation.sendNow()
        }
    }
    androidx.compose.runtime.DisposableEffect(Unit) { onDispose { rotation.sendNow() } }

    Box(Modifier.fillMaxSize().background(Color.Black).testTag("viewer")) {
        HorizontalPager(state = pager, beyondViewportPageCount = 1, key = { source.itemAt(it)?.id ?: -it.toLong() - 1 }) { page ->
            val item = itemAt(page)
            if (item == null) {
                Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
            } else {
                ViewerPage(
                    item = item,
                    isCurrent = page == pager.currentPage,
                    originalRequested = originalItemId == item.id && page == pager.currentPage,
                    onTap = { chromeVisible = !chromeVisible },
                    onDismiss = onClose,
                    onShowInfo = { infoFor = item },
                    turn = if (rotation.id == item.id) rotation.degrees else 0,
                )
            }
        }

        val current = itemAt(pager.currentPage)
        // One compact row at the bottom, so it covers as little of the photo as possible.
        AnimatedVisibility(chromeVisible, enter = fadeIn(), exit = fadeOut(), modifier = Modifier.align(Alignment.BottomCenter)) {
            Row(
                Modifier.fillMaxWidth().background(Color(0x66000000)).navigationBarsPadding().height(44.dp).padding(horizontal = 4.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                IconButton(onClick = onClose, modifier = Modifier.size(40.dp)) {
                    Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回", tint = Color.White, modifier = Modifier.size(20.dp))
                }
                Text(
                    (current?.let { formatTaken(it.takenAt) + "  ·  " } ?: "") + "${pager.currentPage + 1} / ${source.count}",
                    color = Color.White,
                    style = MaterialTheme.typography.bodyMedium,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f).padding(start = 4.dp).testTag("viewerTitle"),
                )
                if (current != null && current.kind == MediaKind.PHOTO && maxOf(current.width, current.height) > PreviewSize
                    && !JeekPhotoApp.instance.isUnmetered()
                ) {
                    TextButton(
                        onClick = { originalItemId = current.id },
                        contentPadding = PaddingValues(horizontal = 8.dp),
                        modifier = Modifier.height(40.dp).testTag("originalButton"),
                    ) {
                        Icon(Icons.Default.HighQuality, contentDescription = null, tint = Color.White, modifier = Modifier.size(20.dp))
                        Text(" 原图", color = Color.White, style = MaterialTheme.typography.bodyMedium)
                    }
                }
                if (current?.kind == MediaKind.PHOTO) {
                    IconButton(
                        onClick = { rotation.turn(current, connection, -90) },
                        enabled = !rotation.busy,
                        modifier = Modifier.size(40.dp).testTag("rotateLeftButton"),
                    ) {
                        Icon(Icons.Default.RotateLeft, contentDescription = "向左旋转", tint = Color.White, modifier = Modifier.size(20.dp))
                    }
                    IconButton(
                        onClick = { rotation.turn(current, connection, 90) },
                        enabled = !rotation.busy,
                        modifier = Modifier.size(40.dp).testTag("rotateRightButton"),
                    ) {
                        Icon(Icons.Default.RotateRight, contentDescription = "向右旋转", tint = Color.White, modifier = Modifier.size(20.dp))
                    }
                }
                if (current != null) {
                    val favorite = Favorites.isFavorite(current)
                    IconButton(
                        onClick = { Favorites.set(current, !favorite, connection) },
                        modifier = Modifier.size(40.dp).testTag("favoriteButton"),
                    ) {
                        Icon(
                            if (favorite) Icons.Default.Star else Icons.Default.StarBorder,
                            contentDescription = if (favorite) "取消收藏" else "收藏",
                            tint = if (favorite) FavoriteColor else Color.White,
                            modifier = Modifier.size(20.dp),
                        )
                    }
                }
                IconButton(onClick = { infoFor = current }, enabled = current != null, modifier = Modifier.size(40.dp).testTag("infoButton")) {
                    Icon(Icons.Default.Info, contentDescription = "信息", tint = Color.White, modifier = Modifier.size(20.dp))
                }
                if (current != null) {
                    Box {
                        IconButton(onClick = { moreMenu = true }, modifier = Modifier.size(40.dp).testTag("viewerMoreButton")) {
                            Icon(Icons.Default.MoreVert, contentDescription = "更多", tint = Color.White, modifier = Modifier.size(20.dp))
                        }
                        DropdownMenu(expanded = moreMenu, onDismissRequest = { moreMenu = false }) {
                            DropdownMenuItem(
                                text = { Text("重命名…") },
                                onClick = {
                                    moreMenu = false
                                    scope.launch {
                                        val detail = runCatching { connection.media.getMedia(current.id).body() }.getOrNull()
                                        if (detail != null) renameTarget = current to detail.fileName
                                        else Toast.makeText(context, "无法读取文件名", Toast.LENGTH_SHORT).show()
                                    }
                                },
                                modifier = Modifier.testTag("viewerRenameMenu"),
                            )
                            DropdownMenuItem(
                                text = { Text("移动到…") },
                                onClick = {
                                    moreMenu = false
                                    scope.launch {
                                        val detail = runCatching { connection.media.getMedia(current.id).body() }.getOrNull()
                                        val initialPath = detail?.path?.replace('\\', '/')?.substringBeforeLast('/', "") ?: ""
                                        moveTarget = current to initialPath
                                    }
                                },
                                modifier = Modifier.testTag("viewerMoveMenu"),
                            )
                            DropdownMenuItem(
                                text = { Text("移入回收站…") },
                                onClick = {
                                    moreMenu = false
                                    deleteTarget = current
                                },
                                modifier = Modifier.testTag("viewerDeleteMenu"),
                            )
                        }
                    }
                }
            }
        }
    }

    infoFor?.let { item ->
        ModalBottomSheet(onDismissRequest = { infoFor = null }) { MediaInfoSheet(item) }
    }
    renameTarget?.let { (item, currentName) ->
        RenameDialog(
            title = "重命名文件",
            label = "新文件名",
            initial = currentName,
            onDismiss = { renameTarget = null },
            onConfirm = { newName ->
                renameTarget = null
                scope.launch {
                    when (val res = renameMediaOnServer(connection, item.id, newName)) {
                        is LibraryResult.Ok -> Toast.makeText(context, "已重命名为 ${res.value.detail.fileName}", Toast.LENGTH_SHORT).show()
                        is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                    }
                }
            },
        )
    }
    moveTarget?.let { (item, initialPath) ->
        MoveFolderPickerDialog(
            title = "移动到文件夹",
            connection = connection,
            initialPath = initialPath,
            onDismiss = { moveTarget = null },
            onConfirm = { folderId, relPath ->
                moveTarget = null
                scope.launch {
                    when (val res = moveMediaOnServer(connection, listOf(item.id), folderId, relPath)) {
                        is LibraryResult.Ok -> {
                            val dest = res.value.targetPath.ifEmpty { "根目录" }
                            Toast.makeText(context, "已移动到 $dest", Toast.LENGTH_SHORT).show()
                        }
                        is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                    }
                }
            },
        )
    }
    deleteTarget?.let { item ->
        DeleteConfirmDialog(
            title = "移入回收站",
            message = "将这项照片/视频移入电脑的回收站？（可在 Windows 回收站中恢复）",
            onDismiss = { deleteTarget = null },
            onConfirm = {
                deleteTarget = null
                scope.launch {
                    when (val res = deleteMediaOnServer(connection, listOf(item.id))) {
                        is LibraryResult.Ok -> {
                            Toast.makeText(context, "已移入回收站", Toast.LENGTH_SHORT).show()
                            onClose()
                        }
                        is LibraryResult.Error -> Toast.makeText(context, res.message, Toast.LENGTH_LONG).show()
                    }
                }
            },
        )
    }
}

@OptIn(ExperimentalTelephotoApi::class)
@Composable
private fun ViewerPage(
    item: MediaItem,
    isCurrent: Boolean,
    originalRequested: Boolean,
    onTap: () -> Unit,
    onDismiss: () -> Unit,
    onShowInfo: () -> Unit,
    turn: Int,
) {
    val connection = LocalConnection.current
    val loader = LocalImageLoader.current
    val context = LocalContext.current

    val zoomState = rememberZoomableImageState()
    val wantsOriginal = item.kind == MediaKind.PHOTO && maxOf(item.width, item.height) > PreviewSize
    // A downloaded original is on the phone, so it is shown at once.
    var useOriginal by remember(item.id) {
        mutableStateOf(wantsOriginal && JeekPhotoApp.instance.offline.originalFile(item.id, item.version).exists())
    }
    if (originalRequested && wantsOriginal) useOriginal = true
    LaunchedEffect(item.id, isCurrent) {
        if (!wantsOriginal || !isCurrent) return@LaunchedEffect
        snapshotFlow { zoomState.zoomableState.zoomFraction ?: 0f }.collect { fraction ->
            if (fraction > 0.2f && JeekPhotoApp.instance.isUnmetered()) useOriginal = true
        }
    }

    VerticalSwipe(onDismiss = onDismiss, onShowInfo = onShowInfo) {
        if (item.kind == MediaKind.VIDEO) {
            var playing by remember(item.id) { mutableStateOf(false) }
            if (!isCurrent) playing = false
            if (playing) {
                VideoPlayer(item)
            } else {
                Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                    AsyncImage(
                        model = connection.previewUrl(item.id, item.version, item.hdr, item.imageRev),
                        imageLoader = loader,
                        contentDescription = null,
                        modifier = Modifier.fillMaxSize(),
                    )
                    IconButton(onClick = { playing = true }, modifier = Modifier.size(96.dp).testTag("playButton")) {
                        Icon(Icons.Default.PlayCircle, contentDescription = "播放", tint = Color.White, modifier = Modifier.size(80.dp))
                    }
                }
            }
        } else {
            val previewUrl = connection.previewUrl(item.id, item.version, item.hdr, item.imageRev)
            // A preview already in memory (just rotated, or seen before) stands in better than the thumbnail.
            val previewInMemory = loader.memoryCache?.get(MemoryCache.Key(previewUrl)) != null
            val url = if (useOriginal) connection.originalUrl(item.id, item.version) else previewUrl
            var loadedUrl by remember(item.id) { mutableStateOf<String?>(null) }
            val model = ImageRequest.Builder(context)
                .data(url)
                .placeholderMemoryCacheKey(if (useOriginal || previewInMemory) previewUrl else connection.thumbUrlOf(item))
                .crossfade(false)
                .listener(onSuccess = { _, result ->
                    loadedUrl = url
                    if (BuildConfig.DEBUG && item.hdr) logGainmap(item.id, result)
                })
                .build()
            // Turning animates; the turn ending (the server's rotated image took over) applies at once.
            val angle = remember(item.id) { Animatable(turn.toFloat()) }
            LaunchedEffect(turn) { if (turn == 0) angle.snapTo(0f) else angle.animateTo(turn.toFloat()) }
            val shownAngle = if (turn == 0) 0f else angle.value
            ZoomableAsyncImage(
                model = model,
                imageLoader = loader,
                contentDescription = null,
                state = zoomState,
                modifier = Modifier
                    .fillMaxSize()
                    .graphicsLayer {
                        // A quarter turn swaps the sides, so the photo is scaled to fit the screen again.
                        val w = item.width.coerceAtLeast(1).toFloat()
                        val h = item.height.coerceAtLeast(1).toFloat()
                        val fit = minOf(size.width / w, size.height / h)
                        val turnedFit = minOf(size.width / h, size.height / w)
                        val scale = 1f + (turnedFit / fit - 1f) * abs(sin(Math.toRadians(shownAngle.toDouble()))).toFloat()
                        rotationZ = shownAngle
                        scaleX = scale
                        scaleY = scale
                    }
                    .testTag(if (useOriginal) "imageOriginal" else "imagePreview"),
                onClick = { onTap() },
            )
            RotatedCover(item, previewUrl, url, loadedUrl, zoomState.isImageDisplayed)
        }
    }
}

/**
 * Covers the switch to a rotated item. The zoomable image keeps drawing the old picture for a few
 * frames after its model changes, and the on-screen turn has already ended, so the old picture
 * would flash unturned. From the frame the rotated item arrives, its preview (loaded into the
 * memory cache beforehand) is drawn over the page instead, the same picture the zoomable image is
 * about to show, until that image has loaded, is displayed and has had time to decode its tiles.
 */
@Composable
private fun RotatedCover(item: MediaItem, previewUrl: String, url: String, loadedUrl: String?, imageDisplayed: Boolean) {
    var shownVersion by remember(item.id) { mutableLongStateOf(item.version) }
    if (item.version == shownVersion) return
    val loader = LocalImageLoader.current
    val context = LocalContext.current
    val cover = remember(previewUrl) { loader.memoryCache?.get(MemoryCache.Key(previewUrl))?.image }
    val ready by androidx.compose.runtime.rememberUpdatedState(loadedUrl == url && imageDisplayed)
    LaunchedEffect(item.version) {
        withTimeoutOrNull(10_000) {
            snapshotFlow { ready }.first { it }
            delay(400)
        }
        shownVersion = item.version
    }
    if (cover != null) {
        Image(
            painter = cover.asPainter(context),
            contentDescription = null,
            contentScale = ContentScale.Fit,
            modifier = Modifier.fillMaxSize().background(Color.Black),
        )
    }
}

/**
 * Rotating in the viewer. Each tap turns the photo a quarter left or right on screen at once.
 * Nothing goes to the server until the photo is left (swiped away, viewer closed) or the taps
 * have stopped for a few seconds; then only the net turn is sent, and nothing when it comes back
 * to where it started. The server rotates the file losslessly; its rotated preview is loaded into
 * the memory cache before the viewer switches to it, so the switch happens in one frame with that
 * preview as the placeholder and the photo never shows unturned in between. The request runs in
 * the app's scope, so closing the viewer still sends it.
 */
private class Rotation {
    /** The item being turned. */
    var id by mutableStateOf<Long?>(null)

    /** Clockwise turn (negative: counterclockwise) shown on top of the item's current image. */
    var degrees by mutableIntStateOf(0)

    /** Sent to the server; waiting for its rotated image. */
    var busy by mutableStateOf(false)

    private var pending: Job? = null
    private var queued: (suspend () -> Unit)? = null

    fun turn(item: MediaItem, connection: ServerConnection, quarter: Int) {
        if (busy) return
        if (id != item.id) set(item.id, 0)
        set(item.id, degrees + quarter)
        queued = { send(item, connection) }
        schedule(SETTLE_MS)
    }

    /** Sends turns still waiting for more taps. */
    fun sendNow() {
        if (!busy && queued != null) schedule(0)
    }

    private fun schedule(delayMs: Long) {
        pending?.cancel()
        pending = JeekPhotoApp.instance.scope.launch(Dispatchers.Main) {
            delay(delayMs)
            val action = queued ?: return@launch
            queued = null
            action()
        }
    }

    private suspend fun send(item: MediaItem, connection: ServerConnection) {
        val clockwise = (degrees % 360 + 360) % 360
        // Turned back to where it was: nothing to change.
        if (clockwise == 0) return set(null, 0)
        busy = true
        val response = runCatching { connection.media.rotateMedia(item.id, RotateRequest(clockwise)) }.getOrNull()
        val updated = response?.takeIf { it.isSuccessful }?.body()
        if (updated == null) {
            val message = when (response?.code()) {
                422 -> "这种格式不能无损旋转"
                null -> "旋转失败：连不上服务器"
                else -> "旋转失败"
            }
            Toast.makeText(JeekPhotoApp.instance, message, Toast.LENGTH_SHORT).show()
            busy = false
            // Animates back.
            degrees = 0
            id = null
            return
        }
        val app = JeekPhotoApp.instance
        app.imageLoader.value?.full?.let { loader ->
            withTimeoutOrNull(10_000) {
                loader.execute(ImageRequest.Builder(app).data(connection.previewUrl(updated.id, updated.version, updated.hdr, updated.imageRev)).build())
            }
        }
        // In one frame: the rotated item replaces the old one and the on-screen turn ends.
        MediaUpdates.put(updated)
        app.offline.update(listOf(updated))
        busy = false
        set(null, 0)
    }

    private fun set(id: Long?, degrees: Int) {
        this.id = id
        this.degrees = degrees
    }

    private companion object {
        const val SETTLE_MS = 3000L
    }
}

/**
 * Swipe up for the info sheet, or down to close when a dismiss action is supplied. Only a clearly vertical drag counts
 * (vertical movement at least twice the horizontal when it passes the touch slop); anything
 * more sideways is left to the pager, so a slightly curved left/right swipe still turns the
 * page. Closing takes a short drag or a downward flick; the info sheet needs a deliberate drag
 * of [INFO_SWIPE_RATIO] of the height, as a quick flick up is easy to make by accident. A zoomed
 * image consumes its own drags (panning), so they never reach this.
 */
@Composable
internal fun VerticalSwipe(onDismiss: (() -> Unit)? = null, onShowInfo: () -> Unit, content: @Composable () -> Unit) {
    val offsetY = remember { androidx.compose.animation.core.Animatable(0f) }
    val scope = rememberCoroutineScope()
    val dismiss by androidx.compose.runtime.rememberUpdatedState(onDismiss)
    val showInfo by androidx.compose.runtime.rememberUpdatedState(onShowInfo)
    Box(
        Modifier
            .fillMaxSize()
            .pointerInput(Unit) {
                awaitEachGesture {
                    val down = awaitFirstDown(requireUnconsumed = false)
                    val velocity = VelocityTracker().apply { addPosition(down.uptimeMillis, down.position) }
                    var total = Offset.Zero
                    var dragging = false
                    while (true) {
                        val event = awaitPointerEvent()
                        if (event.changes.size > 1) {
                            if (dragging) scope.launch { offsetY.animateTo(0f) }
                            break // a pinch is for zooming
                        }
                        val change = event.changes.first()
                        if (!change.pressed) {
                            if (dragging) {
                                val height = size.height.toFloat()
                                val speed = velocity.calculateVelocity().y
                                val dy = offsetY.value
                                val close = dismiss
                                when {
                                    close != null && (dy > height * DISMISS_SWIPE_RATIO || (dy > 0 && speed > FLICK_VELOCITY)) -> close()
                                    dy < -height * INFO_SWIPE_RATIO -> {
                                        showInfo()
                                        scope.launch { offsetY.animateTo(0f) }
                                    }
                                    else -> scope.launch { offsetY.animateTo(0f) }
                                }
                            }
                            break
                        }
                        if (!dragging) {
                            if (change.isConsumed) break // the zoomed image pans
                            total += change.positionChange()
                            if (total.getDistance() > viewConfiguration.touchSlop) {
                                if (abs(total.y) < 2 * abs(total.x)) break // sideways: the pager's
                                if (total.y > 0 && dismiss == null) break
                                dragging = true
                            }
                        }
                        if (dragging) {
                            velocity.addPosition(change.uptimeMillis, change.position)
                            val dy = change.positionChange().y
                            change.consume()
                            scope.launch { offsetY.snapTo(offsetY.value + dy) }
                        }
                    }
                }
            }
            .graphicsLayer { translationY = offsetY.value },
    ) { content() }
}

private const val DISMISS_SWIPE_RATIO = 0.12f
private const val INFO_SWIPE_RATIO = 0.15f
private const val FLICK_VELOCITY = 2500f

private sealed interface InfoLoadState {
    data object Loading : InfoLoadState
    data class Loaded(val detail: MediaDetail) : InfoLoadState
    data object Failed : InfoLoadState
}

@Composable
private fun MediaInfoSheet(item: MediaItem) {
    val connection = LocalConnection.current
    val loadState by produceState<InfoLoadState>(InfoLoadState.Loading, item.id) {
        val loaded = runCatching { connection.media.getMedia(item.id).takeIf { it.isSuccessful }?.body() }.getOrNull()
        value = if (loaded != null) InfoLoadState.Loaded(loaded) else InfoLoadState.Failed
    }
    Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal = 20.dp)
        .navigationBarsPadding().padding(bottom = 24.dp).testTag("infoSheet")) {
        Text(formatTaken(item.takenAt), style = MaterialTheme.typography.titleLarge)
        val d = when (val s = loadState) {
            InfoLoadState.Loading -> {
                CircularProgressIndicator(Modifier.padding(16.dp))
                return@Column
            }
            InfoLoadState.Failed -> {
                Text(
                    "无法加载详情，请检查网络连接",
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    modifier = Modifier.padding(vertical = 16.dp),
                )
                return@Column
            }
            is InfoLoadState.Loaded -> s.detail
        }
        InfoLine("文件", d.fileName + (d.rawFile?.let { "（另有 $it）" } ?: ""))
        InfoLine("相册", d.folderTitle)
        InfoLine("路径", d.path.replace('\\', '/'))
        InfoLine("尺寸", "${d.width} × ${d.height}，${"%.1f".format(d.propertySize / 1024.0 / 1024.0)} MB")
        if (d.kind == MediaKind.VIDEO) InfoLine("时长", formatDuration(d.durationMs))
        if (d.kind == MediaKind.PHOTO) InfoLine("HDR", if (item.hdr) "Ultra HDR（带增益图，支持 HDR 的屏幕上更亮）" else "无")
        listOfNotNull(d.make, d.model).joinToString(" ").takeIf { it.isNotBlank() }?.let { InfoLine("相机", it) }
        d.lens?.let { InfoLine("镜头", it) }
        listOfNotNull(
            d.focalLength?.let { "${trimNumber(it)}mm" },
            d.fNumber?.let { "f/${trimNumber(it)}" },
            d.exposureTime,
            d.iso?.let { "ISO $it" },
        ).takeIf { it.isNotEmpty() }?.let { InfoLine("参数", it.joinToString("  ")) }
        PhotoCoordinates.from(d.latitude, d.longitude)?.let { PhotoLocation(it) }
        InfoLine("时间来源", when (d.takenSource) {
            "ExifOriginal" -> "拍摄时间（EXIF）"
            "ExifModified" -> "修改时间（EXIF）"
            "VideoMetadata" -> "视频元数据"
            "FileName" -> "文件名"
            "Folder" -> "文件夹名"
            else -> "文件时间"
        })
    }
}

private fun trimNumber(value: Double): String = if (value % 1.0 == 0.0) value.toLong().toString() else value.toString()

@Composable
internal fun InfoLine(label: String, value: String) {
    Row(Modifier.padding(vertical = 4.dp)) {
        Text(label, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(end = 12.dp).width(72.dp))
        Text(value, modifier = Modifier.weight(1f))
    }
}

/** Asks for HDR mode while the viewer shows an HDR photo; [HdrWindowMode] applies it. */
@Composable
private fun HdrMode(enabled: Boolean) {
    LaunchedEffect(enabled) { HdrWindow.viewerShowsHdr = enabled }
    androidx.compose.runtime.DisposableEffect(Unit) {
        onDispose { HdrWindow.viewerShowsHdr = false }
    }
}

/** Who wants the window in HDR mode. */
object HdrWindow {
    var viewerShowsHdr by androidx.compose.runtime.mutableStateOf(false)
}

/**
 * Lets HDR screens show Ultra HDR gain maps (Android 14+). Off unless needed: some phones dim the
 * rest of the interface in HDR mode. It is on while the viewer shows an HDR photo, and all the
 * time when HDR thumbnails are switched on.
 */
@Composable
fun HdrWindowMode(hdrThumbs: Boolean) {
    val activity = LocalActivity.current ?: return
    if (Build.VERSION.SDK_INT < Build.VERSION_CODES.UPSIDE_DOWN_CAKE) return
    val hdr = hdrThumbs || HdrWindow.viewerShowsHdr
    LaunchedEffect(hdr) {
        activity.window.colorMode = if (hdr) ActivityInfo.COLOR_MODE_HDR else ActivityInfo.COLOR_MODE_DEFAULT
    }
}

/** Debug builds log whether a decoded HDR image kept its gain map. */
internal fun logGainmap(id: Long, result: coil3.request.SuccessResult) {
    val bitmap = (result.image as? coil3.BitmapImage)?.bitmap
    val hasGainmap = Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE && bitmap?.hasGainmap() == true
    android.util.Log.d("JeekPhotoHdr", "media $id decoded ${bitmap?.width}x${bitmap?.height} config=${bitmap?.config} gainmap=$hasGainmap")
}

/** Hides the system bars while the viewer chrome is hidden. */
@Composable
internal fun ImmersiveMode(enabled: Boolean) {
    val activity = LocalActivity.current ?: return
    LaunchedEffect(enabled) {
        val controller = WindowCompat.getInsetsController(activity.window, activity.window.decorView)
        controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        if (enabled) controller.hide(WindowInsetsCompat.Type.systemBars()) else controller.show(WindowInsetsCompat.Type.systemBars())
    }
    androidx.compose.runtime.DisposableEffect(Unit) {
        onDispose {
            WindowCompat.getInsetsController(activity.window, activity.window.decorView).show(WindowInsetsCompat.Type.systemBars())
        }
    }
}
