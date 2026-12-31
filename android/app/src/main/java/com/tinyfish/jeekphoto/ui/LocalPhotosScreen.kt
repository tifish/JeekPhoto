package com.tinyfish.jeekphoto.ui

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.content.IntentSender
import android.content.pm.PackageManager
import android.database.ContentObserver
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.provider.DocumentsContract
import android.widget.Toast
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.result.IntentSenderRequest
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.grid.*
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.PagerState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.DriveFileMove
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.Checklist
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.DeleteOutline
import androidx.compose.material.icons.filled.FilterList
import androidx.compose.material.icons.filled.Info
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material.icons.filled.PlayCircle
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.Share
import androidx.compose.material.icons.filled.SystemUpdate
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.hideFromAccessibility
import androidx.compose.ui.semantics.onLongClick
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.rememberTextMeasurer
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import androidx.core.content.ContextCompat
import coil3.ImageLoader
import coil3.compose.AsyncImage
import coil3.request.ImageRequest
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.data.LocalPhoto
import com.tinyfish.jeekphoto.data.LocalPhotos
import com.tinyfish.jeekphoto.data.LocalVideoThumbKeyer
import com.tinyfish.jeekphoto.data.LocalVideoThumbModel
import com.tinyfish.jeekphoto.data.LocalVideoThumbnailFetcher
import com.tinyfish.jeekphoto.data.MoveJob
import com.tinyfish.jeekphoto.data.MovePhotoState
import com.tinyfish.jeekphoto.data.canManageMedia
import com.tinyfish.jeekphoto.data.deleteLocalPhotos
import com.tinyfish.jeekphoto.data.filterBusyDays
import com.tinyfish.jeekphoto.data.hiddenUrisOf
import com.tinyfish.jeekphoto.data.openManageAllFilesSettings
import com.tinyfish.jeekphoto.data.shareLocalPhotos
import com.tinyfish.jeekphoto.data.supportsSilentMediaDelete
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import com.tinyfish.jeekphoto.net.ServerConnection
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import me.saket.telephoto.ExperimentalTelephotoApi
import me.saket.telephoto.zoomable.coil3.ZoomableAsyncImage

private data class LocalViewerSession(val photos: List<LocalPhoto>, val start: Int)

private data class PendingMoveNetworkChoice(
    val photos: List<LocalPhoto>,
    val year: String,
    val folderName: String,
    val cellular: Boolean,
)

private data class LocalPhotoAction(
    val label: String,
    val icon: ImageVector,
    val tag: String,
    val badged: Boolean = false,
    val run: () -> Unit,
)

/** Independent of pairing and the remote viewer: every image is opened through a local content URI. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun LocalPhotosScreen(
    onBack: (() -> Unit)? = null,
    bottomBar: (@Composable () -> Unit)? = null,
    navigationRail: (@Composable () -> Unit)? = null,
    onOpenSettings: (() -> Unit)? = null,
    onOpenSyncSettings: (() -> Unit)? = null,
    updateVersion: Long? = null,
    onOpenUpdate: (() -> Unit)? = null,
    connection: ServerConnection? = null,
) {
    val context = LocalContext.current
    val app = JeekPhotoApp.instance
    val settings = app.settings
    val moveQueue = app.moveQueue
    val moveJobs by moveQueue.jobs.collectAsState()
    val movePaused by moveQueue.paused.collectAsState()
    val localMoveUpdates by moveQueue.localUpdates.collectAsState()
    val localSyncUpdates by app.photoSync.localUpdates.collectAsState()
    val connState by (connection?.state ?: remember { kotlinx.coroutines.flow.MutableStateFlow<com.tinyfish.jeekphoto.net.ConnectionState>(com.tinyfish.jeekphoto.net.ConnectionState.Offline("")) }).collectAsState()
    val serverPhotoRootConfigured by (connection?.photoRootConfigured ?: remember { kotlinx.coroutines.flow.MutableStateFlow(false) }).collectAsState()
    val canMoveToPc = connection != null && serverPhotoRootConfigured
    val hiddenUris = remember(moveJobs) { hiddenUrisOf(moveJobs) }
    val savedAlbums by settings.localAlbums.collectAsState(initial = null)
    val custom = savedAlbums ?: return
    val albums = LocalPhotos.defaults + custom
    var selected by rememberSaveable { mutableStateOf("photos") }
    val album = albums.firstOrNull { it.id == selected } ?: albums.first()
    val builtin = album.id == "photos" || album.id == "screenshots"
    val scope = rememberCoroutineScope()
    val loader = remember(context) {
        val videoCache = LocalVideoThumbnailFetcher.defaultDiskCache(context)
        ImageLoader.Builder(context)
            .components {
                add(LocalVideoThumbKeyer())
                add(LocalVideoThumbnailFetcher.ModelFactory(context, videoCache))
                add(LocalVideoThumbnailFetcher.UriFactory(context, videoCache))
            }
            .build()
    }
    DisposableEffect(loader) { onDispose { loader.shutdown() } }
    var revision by remember { mutableIntStateOf(0) }
    var fullAccess by remember { mutableStateOf(LocalPhotos.fullAccess(context)) }
    var hasAccess by remember { mutableStateOf(LocalPhotos.hasAccess(context)) }
    var loadedPhotos by remember { mutableStateOf<List<LocalPhoto>>(emptyList()) }
    var loadedAlbum by remember { mutableStateOf<String?>(null) }
    var onlyBusyDays by rememberSaveable { mutableStateOf(false) }
    val allPhotos = remember(loadedPhotos, loadedAlbum, album.id, hiddenUris) {
        if (loadedAlbum == album.id) loadedPhotos.filterNot { it.uri.toString() in hiddenUris } else emptyList()
    }
    val photos = remember(allPhotos, onlyBusyDays) { if (onlyBusyDays) filterBusyDays(allPhotos) else allPhotos }
    val groups = remember(photos) { photos.groupBy { it.day } }
    var loading by remember { mutableStateOf(true) }
    var error by remember { mutableStateOf<String?>(null) }
    var actionError by remember { mutableStateOf<String?>(null) }
    var actionNotice by remember { mutableStateOf<String?>(null) }
    // Persist the visible photo's identity, not a page number or the album's whole photo list.
    var viewerUri by rememberSaveable { mutableStateOf<Uri?>(null) }
    var viewerSession by remember { mutableStateOf<LocalViewerSession?>(null) }
    val viewing = viewerUri != null
    var returnGridKey by rememberSaveable { mutableStateOf<String?>(null) }
    var returnGridIndex by rememberSaveable { mutableIntStateOf(0) }
    var returnGridOffset by rememberSaveable { mutableIntStateOf(0) }
    var restoreGridOnClose by remember { mutableStateOf(viewing) }
    var removing by remember { mutableStateOf(false) }
    var selecting by rememberSaveable { mutableStateOf(false) }
    var selection by rememberSaveable { mutableStateOf(arrayListOf<Uri>()) }
    val picked = remember(selection) { selection.toSet() }
    var deleting by remember { mutableStateOf(false) }
    var deletionTargets by rememberSaveable { mutableStateOf(arrayListOf<Uri>()) }
    var confirmDeletion by rememberSaveable { mutableStateOf(false) }
    var needsFolderWrite by rememberSaveable { mutableStateOf(false) }
    var writeTarget by rememberSaveable { mutableStateOf<String?>(null) }
    var consent by remember { mutableStateOf<CompletableDeferred<Boolean>?>(null) }
    var moveCandidates by remember { mutableStateOf<List<LocalPhoto>?>(null) }
    var pendingNetworkChoice by remember { mutableStateOf<PendingMoveNetworkChoice?>(null) }
    var showMoveQueueSheet by remember { mutableStateOf(false) }
    var pendingDeleteJob by remember { mutableStateOf<MoveJob?>(null) }
    val silentDeletePromptDismissed by settings.silentDeletePromptDismissed.collectAsState(initial = null)
    var manageMediaGranted by remember { mutableStateOf(canManageMedia()) }
    var showSilentDeletePrompt by rememberSaveable { mutableStateOf(false) }
    var silentDeletePromptHandledInSession by rememberSaveable { mutableStateOf(false) }
    var openedManageMediaSettings by rememberSaveable { mutableStateOf(false) }
    var pendingMoveAfterPermission by remember { mutableStateOf<List<LocalPhoto>?>(null) }
    val canOfferSilentDeletePermission = supportsSilentMediaDelete() && !manageMediaGranted
    val busy = deleting
    val grid = key(album.id, onlyBusyDays) { rememberLazyGridState() }

    fun openViewer(items: List<LocalPhoto>, start: Int) {
        returnGridIndex = grid.firstVisibleItemIndex
        returnGridOffset = grid.firstVisibleItemScrollOffset
        returnGridKey = grid.layoutInfo.visibleItemsInfo.firstOrNull { it.index == returnGridIndex }?.key as? String
        viewerSession = LocalViewerSession(items, start)
        viewerUri = items[start].uri
    }

    fun closeViewer() {
        // Grid rows can realign to different columns as Android recreates the screen.
        if (restoreGridOnClose) {
            val index = returnGridKey?.let { groups.gridIndexOf(it) } ?: returnGridIndex
            grid.requestScrollToItem(index, returnGridOffset)
            restoreGridOnClose = false
        }
        viewerUri = null
        viewerSession = null
    }

    fun closeSelection() {
        selecting = false
        selection = arrayListOf()
    }

    fun togglePhoto(uri: Uri) {
        selection = ArrayList(selection).apply { if (!remove(uri)) add(uri) }
    }

    fun reportActionError(message: String) {
        if (viewerUri != null) Toast.makeText(context, message, Toast.LENGTH_LONG).show()
        else actionError = message
    }

    fun sharePhotos(targets: Set<Uri>) {
        try {
            shareLocalPhotos(context, targets)
        } catch (e: Exception) {
            val diag = ErrorDiagnostics.format(
                operation = "分享本地照片",
                error = e,
                extra = listOf("数量" to "${targets.size}"),
            )
            reportActionError(diag.toCopyText())
        }
    }

    BackHandler(enabled = selecting) { if (!busy) closeSelection() }
    BackHandler(enabled = viewing && viewerSession == null, onBack = ::closeViewer)
    fun refresh() {
        fullAccess = LocalPhotos.fullAccess(context)
        hasAccess = LocalPhotos.hasAccess(context)
        // A partial or revoked grant may no longer include photos from the last query.
        if (builtin && !fullAccess) loadedPhotos = emptyList()
        revision++
    }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) { refresh() }
    val systemDeletion = rememberLauncherForActivityResult(ActivityResultContracts.StartIntentSenderForResult()) {
        consent?.complete(it.resultCode == Activity.RESULT_OK)
    }
    suspend fun requestConsent(sender: IntentSender): Boolean {
        val answer = CompletableDeferred<Boolean>()
        consent = answer
        return try {
            systemDeletion.launch(IntentSenderRequest.Builder(sender).build())
            answer.await()
        } finally {
            consent = null
        }
    }

    fun startDeletion() {
        val targets = deletionTargets.toSet()
        if (targets.isEmpty() || deleting) return
        val jobForDelete = pendingDeleteJob
        pendingDeleteJob = null
        val targetMediaStore = jobForDelete?.mediaStore ?: builtin
        deletionTargets = arrayListOf()
        actionError = null
        deleting = true
        scope.launch {
            try {
                val result = deleteLocalPhotos(context, targets, targetMediaStore, ::requestConsent)
                if (result.deleted.isNotEmpty()) {
                    val session = viewerSession
                    if (session != null && viewerUri in result.deleted) {
                        val currentIndex = session.photos.indexOfFirst { it.uri == viewerUri }
                        val remaining = session.photos.filterNot { it.uri in result.deleted }
                        if (remaining.isEmpty()) closeViewer()
                        else {
                            val nextIndex = currentIndex.coerceIn(0, remaining.lastIndex)
                            viewerUri = remaining[nextIndex].uri
                            viewerSession = LocalViewerSession(remaining, nextIndex)
                        }
                    }
                    loadedPhotos = loadedPhotos.filterNot { it.uri in result.deleted }
                    selection = ArrayList(selection.filterNot { it in result.deleted })
                    if (selection.isEmpty()) closeSelection()
                    if (jobForDelete != null) {
                        moveQueue.markPhotosDeleted(jobForDelete.id, result.deleted.mapTo(HashSet()) { it.toString() })
                    }
                }
                if (jobForDelete != null) {
                    when {
                        result.failedCount == 0 && !result.cancelled -> Unit
                        result.cancelled && result.deleted.isEmpty() -> {
                            actionNotice = "已取消删除 ${jobForDelete.targetPath} 的手机原图，可在后台队列中再次确认或选择保留。"
                        }
                        else -> {
                            reportActionError(buildString {
                                append("已删除手机原图 ${result.deleted.size} 张")
                                if (result.failedCount > 0) append("，${result.failedCount} 张未能删除")
                                if (result.cancelled) append("，其余原图已保留")
                                append("。")
                            })
                        }
                    }
                } else if (result.failedCount > 0 || result.cancelled && result.deleted.isNotEmpty()) {
                    reportActionError(buildString {
                        append("已删除 ${result.deleted.size} 张照片。")
                        if (result.failedCount > 0) append("${result.failedCount} 张无法删除，请检查权限或文件是否仍在。")
                        if (result.cancelled) append("已取消剩余删除。")
                    })
                }
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                reportActionError("无法完成删除，请重试。")
            } finally {
                deleting = false
                refresh()
            }
        }
    }
    val oldStorageWrite = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (granted) {
            if (pendingDeleteJob != null) startDeletion() else confirmDeletion = true
        } else {
            pendingDeleteJob = null
            deletionTargets = arrayListOf()
            reportActionError("未获得存储写入权限，无法删除照片。")
        }
    }
    val folderWrite = rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        val expected = writeTarget
        writeTarget = null
        var grantedWrite = false
        if (expected != null && result.resultCode == Activity.RESULT_OK) {
            val uri = result.data?.data
            val writable = (result.data?.flags ?: 0) and Intent.FLAG_GRANT_WRITE_URI_PERMISSION != 0
            if (uri == null || uri.toString() != expected) {
                reportActionError("请选择原来的目录以授权删除。")
            } else if (!writable) {
                reportActionError("此目录未授予写入权限，无法删除照片。")
            } else {
                try {
                    context.contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
                    actionError = null
                    grantedWrite = true
                } catch (_: SecurityException) {
                    reportActionError("无法保存目录写入权限。")
                }
            }
        }
        if (grantedWrite) {
            if (pendingDeleteJob != null) startDeletion() else confirmDeletion = true
        } else {
            pendingDeleteJob = null
            deletionTargets = arrayListOf()
        }
    }
    fun prepareDeletion(targets: Set<Uri>, forMoveJob: MoveJob? = null) {
        if (targets.isEmpty() || deleting) return
        deletionTargets = ArrayList(targets)
        pendingDeleteJob = forMoveJob
        actionError = null
        val targetMediaStore = forMoveJob?.mediaStore ?: builtin
        val targetAlbumId = forMoveJob?.albumId ?: album.id
        when {
            targetMediaStore && Build.VERSION.SDK_INT >= 30 -> startDeletion()
            targetMediaStore && Build.VERSION.SDK_INT <= 28 && ContextCompat.checkSelfPermission(
                context, Manifest.permission.WRITE_EXTERNAL_STORAGE,
            ) != PackageManager.PERMISSION_GRANTED -> oldStorageWrite.launch(Manifest.permission.WRITE_EXTERNAL_STORAGE)
            !targetMediaStore && context.contentResolver.persistedUriPermissions.none {
                it.uri.toString() == targetAlbumId && it.isWritePermission
            } -> needsFolderWrite = true
            forMoveJob != null -> startDeletion()
            else -> confirmDeletion = true
        }
    }
    fun confirmDeleteMoveJob(job: MoveJob) {
        val pendingUris = job.entries
            .filter { it.state == MovePhotoState.UPLOADED }
            .mapTo(HashSet()) { Uri.parse(it.uri) }
        if (pendingUris.isEmpty()) {
            moveQueue.markPhotosDeleted(job.id, job.entries.mapTo(HashSet()) { it.uri })
            return
        }
        prepareDeletion(pendingUris, forMoveJob = job)
    }
    fun enqueueMoveToPc(targets: List<LocalPhoto>, year: String, folderName: String, wifiOnly: Boolean) {
        if (targets.isEmpty()) return
        moveCandidates = null
        pendingNetworkChoice = null
        actionError = null
        actionNotice = null
        moveQueue.enqueue(
            photos = targets,
            year = year,
            folderName = folderName,
            albumId = album.id,
            mediaStore = builtin,
            wifiOnly = wifiOnly,
        )
        if (selecting) closeSelection()
    }
    fun launchManageAllFilesSettings() {
        openedManageMediaSettings = true
        if (!openManageAllFilesSettings(context)) {
            openedManageMediaSettings = false
            reportActionError("无法打开系统权限设置，请在系统设置中手动开启“所有文件访问权限”。")
        }
    }
    fun openMoveDialog(targets: List<LocalPhoto>) {
        if (targets.isEmpty()) return
        if (builtin && canOfferSilentDeletePermission && silentDeletePromptDismissed == false && !silentDeletePromptHandledInSession) {
            pendingMoveAfterPermission = targets
            silentDeletePromptHandledInSession = true
            showSilentDeletePrompt = true
        } else {
            moveCandidates = targets
        }
    }
    fun handleMoveConfirmed(targets: List<LocalPhoto>, year: String, folderName: String) {
        moveCandidates = null
        if (app.isUnmetered()) {
            enqueueMoveToPc(targets, year, folderName, wifiOnly = false)
        } else {
            pendingNetworkChoice = PendingMoveNetworkChoice(
                photos = targets,
                year = year,
                folderName = folderName,
                cellular = app.isCellularNetwork(),
            )
        }
    }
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
                val diag = ErrorDiagnostics.format(
                    operation = "添加本地目录",
                    error = e,
                    extra = listOf("URI" to uri.toString()),
                )
                actionError = diag.toCopyText()
            }
        }
    }
    LifecycleEventEffect(Lifecycle.Event.ON_RESUME) {
        refresh()
        val previouslyGranted = manageMediaGranted
        val nowGranted = canManageMedia()
        manageMediaGranted = nowGranted
        if (nowGranted) {
            if (showSilentDeletePrompt) showSilentDeletePrompt = false
            if (openedManageMediaSettings || !previouslyGranted) {
                openedManageMediaSettings = false
                actionNotice = "已开启免弹窗删除原图权限，后台移动完成后将自动清理原图。"
                val pendingMove = pendingMoveAfterPermission
                if (pendingMove != null) {
                    pendingMoveAfterPermission = null
                    moveCandidates = pendingMove
                }
            }
        } else if (openedManageMediaSettings) {
            openedManageMediaSettings = false
            if (showSilentDeletePrompt) {
                showSilentDeletePrompt = false
                val pendingMove = pendingMoveAfterPermission
                if (pendingMove != null) {
                    pendingMoveAfterPermission = null
                    moveCandidates = pendingMove
                }
            }
        }
        if (connection != null) {
            scope.launch(Dispatchers.IO) { connection.refreshServerStatus() }
            moveQueue.schedulePendingWork(canSilentDeleteAwaiting = nowGranted)
        }
    }
    LaunchedEffect(connection, connState is com.tinyfish.jeekphoto.net.ConnectionState.Connected) {
        if (connection != null && connState is com.tinyfish.jeekphoto.net.ConnectionState.Connected) {
            withContext(Dispatchers.IO) { connection.refreshServerStatus() }
        }
    }
    LaunchedEffect(canMoveToPc, builtin, hasAccess, manageMediaGranted, silentDeletePromptDismissed, viewing, moveCandidates, pendingNetworkChoice) {
        if (canMoveToPc &&
            builtin &&
            hasAccess &&
            supportsSilentMediaDelete() &&
            !manageMediaGranted &&
            silentDeletePromptDismissed == false &&
            !silentDeletePromptHandledInSession &&
            !viewing &&
            moveCandidates == null &&
            pendingNetworkChoice == null
        ) {
            silentDeletePromptHandledInSession = true
            showSilentDeletePrompt = true
        }
    }
    LaunchedEffect(localMoveUpdates, localSyncUpdates) {
        if (localMoveUpdates > 0L || localSyncUpdates > 0L) revision++
    }
    DisposableEffect(context) {
        val observer = object : ContentObserver(Handler(Looper.getMainLooper())) {
            override fun onChange(selfChange: Boolean) { revision++ }
        }
        context.contentResolver.registerContentObserver(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true, observer)
        context.contentResolver.registerContentObserver(MediaStore.Video.Media.EXTERNAL_CONTENT_URI, true, observer)
        onDispose { context.contentResolver.unregisterContentObserver(observer) }
    }
    LaunchedEffect(album.id, revision) {
        loading = true
        error = null
        try {
            val updated = LocalPhotos.load(context, album.id)
            loadedPhotos = updated
            loadedAlbum = album.id
            val savedPhoto = viewerUri
            if (savedPhoto != null && viewerSession == null) {
                val filtered = if (onlyBusyDays) filterBusyDays(updated) else updated
                val filteredIndex = filtered.indexOfFirst { it.uri == savedPhoto }
                if (filteredIndex >= 0) viewerSession = LocalViewerSession(filtered, filteredIndex)
                else {
                    val fullIndex = updated.indexOfFirst { it.uri == savedPhoto }
                    if (fullIndex >= 0) viewerSession = LocalViewerSession(updated, fullIndex)
                    else {
                        closeViewer()
                        actionError = "上次查看的照片已无法读取。"
                    }
                }
            }
            if (!deleting && selection.isNotEmpty()) {
                val visible = updated.mapTo(HashSet()) { it.uri }
                selection = ArrayList(selection.filter { it in visible })
            }
        } catch (e: Exception) {
            if (e is CancellationException) throw e
            if (viewerSession == null) closeViewer()
            loadedPhotos = emptyList()
            error = ErrorDiagnostics.format(
                operation = "读取本地相册",
                error = e,
                extra = listOf("相册" to "${album.name} (${album.id})", "提示" to "请检查照片权限，或移除此目录后重新添加"),
            ).toCopyText()
        } finally { loading = false }
    }
    val compactLandscape = isCompactLandscape()
    val startRail = if (!selecting) navigationRail else null
    val activeBottomBar = if (!selecting && navigationRail == null) bottomBar else null
    val hasStartRail = startRail != null
    val hasBottomBar = activeBottomBar != null
    val scrollBehavior = if (compactLandscape && !selecting) TopAppBarDefaults.enterAlwaysScrollBehavior() else null
    LaunchedEffect(album.id, selecting, compactLandscape) {
        scrollBehavior?.state?.heightOffset = 0f
        scrollBehavior?.state?.contentOffset = 0f
    }
    Box(Modifier.fillMaxSize()) {
        Row(Modifier.fillMaxSize()) {
            startRail?.invoke()
            Scaffold(
                modifier = (if (viewing) Modifier.semantics { hideFromAccessibility() } else Modifier)
                    .weight(1f)
                    .maybeNestedScroll(scrollBehavior),
                contentWindowInsets = listScaffoldInsets(hasStartRail = hasStartRail),
                topBar = {
                    if (selecting) {
                        TopAppBar(
                            expandedHeight = listTopBarHeight(compactLandscape),
                            windowInsets = listTopBarInsets(hasStartRail = false),
                            title = {
                                Text(
                                    if (deleting) "正在删除…" else "已选 ${picked.size} 张",
                                    style = if (compactLandscape) MaterialTheme.typography.titleMedium else LocalTextStyle.current,
                                )
                            },
                            navigationIcon = {
                                IconButton(onClick = ::closeSelection, enabled = !busy, modifier = Modifier.testTag("closeLocalSelection")) {
                                    Icon(Icons.Default.Close, "退出选择模式")
                                }
                            },
                            actions = {
                                if (canMoveToPc) {
                                    IconButton(
                                        onClick = {
                                            val selectedPhotos = photos.filter { it.uri in picked }
                                            openMoveDialog(selectedPhotos)
                                        },
                                        enabled = picked.isNotEmpty() && !loading && !busy,
                                        modifier = Modifier.testTag("moveLocalSelectionToPc"),
                                    ) {
                                        Icon(Icons.AutoMirrored.Filled.DriveFileMove, "将所选照片移到电脑")
                                    }
                                }
                                IconButton(onClick = { sharePhotos(picked) },
                                    enabled = picked.isNotEmpty() && !loading && !busy, modifier = Modifier.testTag("shareLocalSelection")) {
                                    Icon(Icons.Default.Share, "分享所选照片")
                                }
                                IconButton(onClick = { prepareDeletion(picked) }, enabled = picked.isNotEmpty() && !loading && !busy,
                                    modifier = Modifier.testTag("deleteLocalSelection")) {
                                    Icon(Icons.Default.DeleteOutline, "删除所选照片")
                                }
                            },
                        )
                    } else {
                        val title = "手机照片"
                        val buttonWidth = 48.dp
                        TopAppBar(
                            expandedHeight = listTopBarHeight(compactLandscape),
                            windowInsets = listTopBarInsets(hasStartRail = hasStartRail),
                            scrollBehavior = scrollBehavior,
                            title = {
                                if (compactLandscape) {
                                    Row(
                                        verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                                    ) {
                                        Text(
                                            title,
                                            style = MaterialTheme.typography.titleMedium,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                        )
                                        Row(
                                            Modifier.horizontalScroll(rememberScrollState()),
                                            horizontalArrangement = Arrangement.spacedBy(6.dp),
                                            verticalAlignment = Alignment.CenterVertically,
                                        ) {
                                            albums.forEach { item ->
                                                FilterChip(
                                                    selected = album.id == item.id,
                                                    enabled = !selecting,
                                                    onClick = { selected = item.id },
                                                    label = { Text(item.name, maxLines = 1) },
                                                    modifier = Modifier.testTag("localAlbum_${item.id}"),
                                                )
                                            }
                                            FilterChip(
                                                selected = onlyBusyDays,
                                                enabled = !selecting,
                                                onClick = { onlyBusyDays = !onlyBusyDays },
                                                leadingIcon = {
                                                    Icon(
                                                        if (onlyBusyDays) Icons.Default.Check else Icons.Default.FilterList,
                                                        contentDescription = null,
                                                        modifier = Modifier.size(FilterChipDefaults.IconSize),
                                                    )
                                                },
                                                label = { Text("单日 ≥10 张", maxLines = 1) },
                                                modifier = Modifier.testTag("localFilterOver10"),
                                            )
                                        }
                                    }
                                } else {
                                    Text(title, maxLines = 1, overflow = TextOverflow.Ellipsis)
                                }
                            },
                            navigationIcon = {
                                if (onBack != null) IconButton(onClick = onBack, modifier = Modifier.width(buttonWidth)) {
                                    Icon(Icons.AutoMirrored.Filled.ArrowBack, "返回")
                                }
                            },
                            actions = {
                                BoxWithConstraints {
                                    val actions = buildList {
                                        if (photos.isNotEmpty() && !loading) add(
                                            LocalPhotoAction("选择照片", Icons.Default.Checklist, "selectLocalPhotos") { selecting = true },
                                        )
                                        add(LocalPhotoAction("刷新", Icons.Default.Refresh, "refreshLocalPhotos") { refresh() })
                                        if (!builtin) add(
                                            LocalPhotoAction("移除目录", Icons.Default.DeleteOutline, "removeLocalAlbum") { removing = true },
                                        )
                                        add(LocalPhotoAction("添加目录", Icons.Default.Add, "addLocalAlbum") { directory.launch(null) })
                                        if (updateVersion != null && onOpenUpdate != null) add(
                                            LocalPhotoAction(
                                                "更新到 $updateVersion",
                                                Icons.Default.SystemUpdate,
                                                "updateButton",
                                                badged = true,
                                                run = onOpenUpdate,
                                            ),
                                        )
                                        if (onOpenSettings != null) add(
                                            LocalPhotoAction("设置", Icons.Default.Settings, "settingsButton", run = onOpenSettings),
                                        )
                                    }
                                    val titleStyle = if (compactLandscape) MaterialTheme.typography.titleMedium else MaterialTheme.typography.titleLarge
                                    val titleSize = rememberTextMeasurer().measure(
                                        title, style = titleStyle, maxLines = 1, softWrap = false,
                                    ).size
                                    val leadingWidth = if (onBack != null) buttonWidth + 8.dp else 16.dp
                                    val titleWidth = with(LocalDensity.current) { titleSize.width.toDp() }
                                    val chipsReserve = if (compactLandscape) 200.dp else 0.dp
                                    val slots = ((maxWidth - leadingWidth - titleWidth - chipsReserve - 12.dp) / buttonWidth).toInt().coerceAtLeast(1)
                                    val visibleCount = if (slots >= actions.size) actions.size else slots - 1
                                    var menu by remember(visibleCount, album.id) { mutableStateOf(false) }

                                    Row {
                                        actions.take(visibleCount).forEach { action ->
                                            IconButton(onClick = action.run, modifier = Modifier.width(buttonWidth).testTag(action.tag)) {
                                                if (action.badged) BadgedBox(badge = { Badge() }) { Icon(action.icon, action.label) }
                                                else Icon(action.icon, action.label)
                                            }
                                        }
                                        if (visibleCount < actions.size) Box {
                                            val overflowActions = actions.drop(visibleCount)
                                            val overflowBadged = overflowActions.any { it.badged }
                                            IconButton(onClick = { menu = true }, modifier = Modifier.width(buttonWidth).testTag("localPhotosMenu")) {
                                                if (overflowBadged) BadgedBox(badge = { Badge() }) { Icon(Icons.Default.MoreVert, "更多选项") }
                                                else Icon(Icons.Default.MoreVert, "更多选项")
                                            }
                                            DropdownMenu(expanded = menu, onDismissRequest = { menu = false }) {
                                                overflowActions.forEach { action ->
                                                    DropdownMenuItem(
                                                        text = { Text(action.label) },
                                                        leadingIcon = {
                                                            if (action.badged) BadgedBox(badge = { Badge() }) { Icon(action.icon, contentDescription = null) }
                                                            else Icon(action.icon, contentDescription = null)
                                                        },
                                                        onClick = { menu = false; action.run() },
                                                        modifier = Modifier.testTag(action.tag),
                                                    )
                                                }
                                            }
                                        }
                                    }
                                }
                            },
                        )
                    }
                },
                bottomBar = { activeBottomBar?.invoke() },
            ) { padding ->
                val listBottomPadding = if (hasBottomBar) 0.dp else padding.calculateBottomPadding()
                Column(Modifier.fillMaxSize().edgeToEdgeContentPadding(padding, consumeBottom = hasBottomBar)) {
                    if (!compactLandscape) {
                        Row(Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()).padding(horizontal = 12.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            albums.forEach { item ->
                                FilterChip(selected = album.id == item.id, enabled = !selecting, onClick = { selected = item.id },
                                    label = { Text(item.name) }, modifier = Modifier.testTag("localAlbum_${item.id}"))
                            }
                            FilterChip(
                                selected = onlyBusyDays,
                                enabled = !selecting,
                                onClick = { onlyBusyDays = !onlyBusyDays },
                                leadingIcon = {
                                    Icon(
                                        if (onlyBusyDays) Icons.Default.Check else Icons.Default.FilterList,
                                        contentDescription = null,
                                        modifier = Modifier.size(FilterChipDefaults.IconSize),
                                    )
                                },
                                label = { Text("单日 ≥10 张") },
                                modifier = Modifier.testTag("localFilterOver10"),
                            )
                        }
                    }
                    if (connection != null) {
                        SyncProgressBanner(connection = connection, onOpenSyncSettings = onOpenSyncSettings)
                        MoveQueueBanner(
                            jobs = moveJobs,
                            paused = movePaused,
                            canOfferSilentDeletePermission = canOfferSilentDeletePermission,
                            onOpenSheet = { showMoveQueueSheet = true },
                            onPause = moveQueue::pause,
                            onResume = { moveQueue.resume(canSilentDeleteAwaiting = canManageMedia()) },
                            onOpenSilentDeleteSettings = ::launchManageAllFilesSettings,
                            onConfirmDelete = ::confirmDeleteMoveJob,
                            onDismissCompleted = moveQueue::dismissCompleted,
                        )
                    }
                    actionNotice?.let { notice ->
                        Surface(
                            color = MaterialTheme.colorScheme.secondaryContainer,
                            shape = MaterialTheme.shapes.small,
                            modifier = Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 4.dp).testTag("localActionNotice"),
                        ) {
                            Row(
                                modifier = Modifier.fillMaxWidth().padding(start = 12.dp, end = 4.dp, top = 4.dp, bottom = 4.dp),
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Text(
                                    notice,
                                    color = MaterialTheme.colorScheme.onSecondaryContainer,
                                    style = MaterialTheme.typography.bodySmall,
                                    modifier = Modifier.weight(1f),
                                )
                                IconButton(onClick = { actionNotice = null }, modifier = Modifier.size(32.dp)) {
                                    Icon(Icons.Default.Close, "关闭提示", modifier = Modifier.size(16.dp))
                                }
                            }
                        }
                    }
                    actionError?.let { err ->
                        val lines = err.split('\n', limit = 2)
                        DiagnosticErrorCard(
                            summary = lines[0],
                            details = lines.getOrNull(1),
                            modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp),
                        )
                    }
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
                        loading && allPhotos.isEmpty() -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
                        error != null -> CenterMessage(error!!)
                        allPhotos.isEmpty() -> CenterMessage(if (builtin && !hasAccess) "也可以通过右上角添加目录单独授权。" else "这个目录还没有照片。")
                        photos.isEmpty() -> Box(Modifier.fillMaxSize().padding(24.dp), contentAlignment = Alignment.Center) {
                            Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                Text("没有单日 ≥10 张照片的日期。", color = MaterialTheme.colorScheme.onSurfaceVariant)
                                TextButton(onClick = { onlyBusyDays = false }, modifier = Modifier.testTag("clearLocalFilterOver10")) {
                                    Text("显示全部")
                                }
                            }
                        }
                        else -> key(album.id, onlyBusyDays) {
                            val indexes = remember(photos) { photos.withIndex().associate { it.value.uri to it.index } }
                            val indexByKey = remember(photos) { photos.withIndex().associate { it.value.uri.toString() to it.index } }
                            var dragBaseSelection by remember { mutableStateOf<Set<Uri>>(emptySet()) }
                            fun applyDragRange(anchor: Int, current: Int, selectMode: Boolean) {
                                val desired = applyDragSelectionRange(dragBaseSelection, anchor, current, selectMode) { photos.getOrNull(it)?.uri }
                                selection = ArrayList(desired)
                            }
                            BoxWithConstraints(Modifier.weight(1f)) {
                                LazyVerticalGrid(
                                    GridCells.Fixed(GridColumns.forWidth(maxWidth)),
                                    state = grid,
                                    contentPadding = PaddingValues(bottom = listBottomPadding),
                                    modifier = Modifier
                                        .fillMaxSize()
                                        .pinchToChangeColumns()
                                        .photoDragSelect(
                                            gridState = grid,
                                            enabled = !busy,
                                            selecting = selecting,
                                            startOnLongPressWhenNotSelecting = true,
                                            photoIndexOf = { info -> indexByKey[info.key as? String] },
                                            isSelected = { idx -> photos.getOrNull(idx)?.uri in picked },
                                            onDragStart = { anchor, selectMode ->
                                                dragBaseSelection = selection.toSet()
                                                selecting = true
                                                applyDragRange(anchor, anchor, selectMode)
                                            },
                                            onDragRangeChanged = { anchor, current, selectMode ->
                                                applyDragRange(anchor, current, selectMode)
                                            },
                                        )
                                        .testTag("localPhotoGrid"),
                                ) {
                                    groups.forEach { (day, items) ->
                                        item(key = "day_$day", span = { GridItemSpan(maxLineSpan) }) {
                                            Row(
                                                modifier = Modifier.fillMaxWidth().padding(end = 4.dp),
                                                verticalAlignment = Alignment.CenterVertically,
                                            ) {
                                                SectionHeader("${formatDay(day)}  ${items.size} 项", modifier = Modifier.weight(1f))
                                                if (selecting) {
                                                    val allPicked = items.all { it.uri in picked }
                                                    TextButton(
                                                        onClick = {
                                                            val dayUris = items.mapTo(HashSet()) { it.uri }
                                                            selection = ArrayList(selection).apply {
                                                                if (allPicked) removeAll(dayUris)
                                                                else items.forEach { if (it.uri !in this) add(it.uri) }
                                                            }
                                                        },
                                                        enabled = !busy,
                                                        modifier = Modifier.testTag("selectDay_$day"),
                                                    ) { Text(if (allPicked) "取消全选" else "全选当天") }
                                                } else if (canMoveToPc) {
                                                    TextButton(
                                                        onClick = { openMoveDialog(items) },
                                                        enabled = !busy && !loading,
                                                        modifier = Modifier.testTag("moveDayToPc_$day"),
                                                    ) {
                                                        Icon(
                                                            Icons.AutoMirrored.Filled.DriveFileMove,
                                                            contentDescription = null,
                                                            modifier = Modifier.size(18.dp).padding(end = 4.dp),
                                                        )
                                                        Text("移到电脑")
                                                    }
                                                }
                                            }
                                        }
                                        items(items, key = { it.uri.toString() }) { photo ->
                                            val checked = photo.uri in picked
                                            Box(
                                                modifier = Modifier.aspectRatio(1f).padding(1.dp).background(MaterialTheme.colorScheme.surfaceVariant)
                                                    .testTag("localPhoto_${indexes.getValue(photo.uri)}")
                                                    .semantics {
                                                        if (selecting) this.selected = checked
                                                        if (!busy) {
                                                            onLongClick(label = if (selecting) "切换选择" else "选择照片") {
                                                                selecting = true
                                                                togglePhoto(photo.uri)
                                                                true
                                                            }
                                                        }
                                                    }
                                                    .clickable(enabled = !busy) {
                                                        if (selecting) togglePhoto(photo.uri)
                                                        else openViewer(photos, indexes.getValue(photo.uri))
                                                    },
                                            ) {
                                                val thumbModel: Any = if (photo.isVideo) {
                                                    LocalVideoThumbModel(photo.uri, photo.takenAt, maxSide = 480)
                                                } else photo.uri
                                                AsyncImage(model = thumbModel, imageLoader = loader, contentDescription = photo.name,
                                                    contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize())
                                                if (photo.isVideo) {
                                                    if (photo.durationMs > 0L) {
                                                        Text(
                                                            formatDuration(photo.durationMs),
                                                            color = Color.White,
                                                            fontSize = 11.sp,
                                                            modifier = Modifier
                                                                .align(Alignment.BottomEnd)
                                                                .padding(4.dp)
                                                                .background(Color(0x88000000), RoundedCornerShape(4.dp))
                                                                .padding(horizontal = 4.dp, vertical = 1.dp),
                                                        )
                                                    }
                                                    Icon(
                                                        Icons.Default.PlayCircle,
                                                        contentDescription = null,
                                                        tint = Color.White.copy(alpha = 0.85f),
                                                        modifier = Modifier.align(Alignment.Center).size(28.dp),
                                                    )
                                                }
                                                if (checked) {
                                                    Box(Modifier.fillMaxSize().background(MaterialTheme.colorScheme.primary.copy(alpha = 0.22f)))
                                                    Icon(Icons.Default.CheckCircle, contentDescription = null,
                                                        tint = MaterialTheme.colorScheme.primaryContainer,
                                                        modifier = Modifier.align(Alignment.TopStart).padding(4.dp))
                                                }
                                            }
                                        }
                                    }
                                }
                                GridScrollbar(grid, bottomPadding = listBottomPadding)
                            }
                        }
                    }
                }
            }
        }
        // Keep the same lazy grid and scroll state mounted behind the full-screen viewer.
        val session = viewerSession
        if (session != null) {
            LocalPhotoViewer(
                session, loader, deleting = deleting,
                onPhotoChanged = { viewerUri = it }, onClose = ::closeViewer,
                onShare = { sharePhotos(setOf(it)) }, onDelete = { prepareDeletion(setOf(it)) },
            )
        } else if (viewing) {
            Box(Modifier.viewerOverlay().background(Color.Black), contentAlignment = Alignment.Center) {
                CircularProgressIndicator(color = Color.White)
            }
        }
    }
    if (confirmDeletion) AlertDialog(
        onDismissRequest = { confirmDeletion = false; deletionTargets = arrayListOf() },
        title = { Text("删除 ${deletionTargets.size} 张照片？") },
        text = { Text("将从设备中永久删除这 ${deletionTargets.size} 张照片。") },
        confirmButton = { TextButton(enabled = deletionTargets.isNotEmpty() && !deleting, onClick = {
            confirmDeletion = false
            startDeletion()
        }) { Text("删除") } },
        dismissButton = { TextButton(onClick = { confirmDeletion = false; deletionTargets = arrayListOf() }) { Text("取消") } },
    )
    if (needsFolderWrite) {
        val writeAlbumId = pendingDeleteJob?.albumId ?: album.id
        val writeAlbumName = albums.firstOrNull { it.id == writeAlbumId }?.name ?: album.name
        AlertDialog(
            onDismissRequest = { needsFolderWrite = false; pendingDeleteJob = null; deletionTargets = arrayListOf() },
            title = { Text("授权删除目录中的照片") },
            text = { Text("请在系统文件选择器中重新选择“$writeAlbumName”，允许 JeekPhoto 写入此目录。") },
            confirmButton = { TextButton(onClick = {
                needsFolderWrite = false
                writeTarget = writeAlbumId
                val tree = Uri.parse(writeAlbumId)
                val root = DocumentsContract.buildDocumentUriUsingTree(tree, DocumentsContract.getTreeDocumentId(tree))
                folderWrite.launch(Intent(Intent.ACTION_OPEN_DOCUMENT_TREE).apply {
                    putExtra(DocumentsContract.EXTRA_INITIAL_URI, root)
                    addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION or
                        Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION or Intent.FLAG_GRANT_PREFIX_URI_PERMISSION)
                })
            }) { Text("选择目录") } },
            dismissButton = { TextButton(onClick = {
                needsFolderWrite = false
                pendingDeleteJob = null
                deletionTargets = arrayListOf()
            }) { Text("取消") } },
        )
    }
    if (showSilentDeletePrompt && canMoveToPc && canOfferSilentDeletePermission) {
        SilentDeletePermissionDialog(
            forMoveAction = pendingMoveAfterPermission != null,
            onOpenSettings = ::launchManageAllFilesSettings,
            onDismiss = {
                showSilentDeletePrompt = false
                scope.launch { settings.setSilentDeletePromptDismissed(true) }
                val pendingMove = pendingMoveAfterPermission
                if (pendingMove != null) {
                    pendingMoveAfterPermission = null
                    moveCandidates = pendingMove
                }
            },
        )
    }
    val candidates = moveCandidates
    if (candidates != null && canMoveToPc) {
        MoveToPcConfirmDialog(
            photos = candidates,
            albumId = album.id,
            mediaStore = builtin,
            connection = connection,
            onDismiss = { moveCandidates = null },
            onConfirm = { targetYear, targetFolder -> handleMoveConfirmed(candidates, targetYear, targetFolder) },
        )
    }
    val networkChoice = pendingNetworkChoice
    if (networkChoice != null && canMoveToPc) {
        MoveNetworkChoiceDialog(
            targetPath = "${networkChoice.year}/${networkChoice.folderName}",
            count = networkChoice.photos.size,
            cellular = networkChoice.cellular,
            onDismiss = { pendingNetworkChoice = null },
            onStartNow = { enqueueMoveToPc(networkChoice.photos, networkChoice.year, networkChoice.folderName, wifiOnly = false) },
            onWaitWifi = { enqueueMoveToPc(networkChoice.photos, networkChoice.year, networkChoice.folderName, wifiOnly = true) },
        )
    }
    if (showMoveQueueSheet) {
        ModalBottomSheet(onDismissRequest = { showMoveQueueSheet = false }) {
            MoveQueueSheetContent(
                jobs = moveJobs,
                paused = movePaused,
                canOfferSilentDeletePermission = canOfferSilentDeletePermission,
                onPause = moveQueue::pause,
                onResume = { moveQueue.resume(canSilentDeleteAwaiting = canManageMedia()) },
                onOpenSilentDeleteSettings = {
                    showMoveQueueSheet = false
                    launchManageAllFilesSettings()
                },
                onStartNow = { moveQueue.startNow(it.id) },
                onRetry = { moveQueue.retryJob(it.id, wifiOnly = false) },
                onCancel = { moveQueue.cancelJob(it.id) },
                onConfirmDelete = {
                    showMoveQueueSheet = false
                    confirmDeleteMoveJob(it)
                },
                onKeepOriginals = { moveQueue.markCompletedKeepingOriginals(it.id) },
                onDismissCompleted = moveQueue::dismissCompleted,
            )
        }
    }
    if (removing) AlertDialog(onDismissRequest = { removing = false }, title = { Text("移除目录？") },
        text = { Text("从列表移除“${album.name}”，手机中的照片会保留。") },
        confirmButton = { TextButton(onClick = {
            scope.launch {
                settings.saveLocalAlbums(custom.filter { it.id != album.id })
                val tree = Uri.parse(album.id)
                val grant = context.contentResolver.persistedUriPermissions.firstOrNull { it.uri == tree }
                if (grant != null) {
                    val flags = (if (grant.isReadPermission) Intent.FLAG_GRANT_READ_URI_PERMISSION else 0) or
                        (if (grant.isWritePermission) Intent.FLAG_GRANT_WRITE_URI_PERMISSION else 0)
                    try { context.contentResolver.releasePersistableUriPermission(tree, flags) } catch (_: Throwable) {}
                }
                selected = "photos"
                removing = false
            }
        }) { Text("移除") } }, dismissButton = { TextButton(onClick = { removing = false }) { Text("取消") } })
}

@OptIn(ExperimentalMaterial3Api::class, ExperimentalTelephotoApi::class)
@Composable
private fun LocalPhotoViewer(
    session: LocalViewerSession,
    loader: ImageLoader,
    deleting: Boolean,
    onPhotoChanged: (Uri) -> Unit,
    onClose: () -> Unit,
    onShare: (Uri) -> Unit,
    onDelete: (Uri) -> Unit,
) {
    val photos = session.photos
    val pager = remember(session) { PagerState(currentPage = session.start) { photos.size } }
    val context = LocalContext.current
    val photo = photos[pager.currentPage]
    SideEffect { onPhotoChanged(photo.uri) }
    // Opens with just the photo; a single tap toggles the top bar and system bars.
    var chromeVisible by rememberSaveable { mutableStateOf(false) }
    var showInfo by rememberSaveable { mutableStateOf(false) }
    val position = "${pager.currentPage + 1} / ${photos.size}"
    val buttonWidth = 48.dp
    ImmersiveMode(enabled = !chromeVisible)
    BackHandler { if (showInfo) showInfo = false else if (!deleting) onClose() }
    Box(Modifier.viewerOverlay().background(Color.Black)) {
        // Replace the layout along with its state so old page indices never reach the shorter list.
        key(pager) {
            HorizontalPager(pager, key = { photos[it].uri.toString() }, userScrollEnabled = !deleting,
                modifier = Modifier.fillMaxSize().testTag("localPhotoViewer")) { index ->
                val pagePhoto = photos[index]
                var failed by remember(pagePhoto.uri) { mutableStateOf(false) }
                VerticalSwipe(onShowInfo = {
                    if (!deleting && !pager.isScrollInProgress && pager.currentPage == index) showInfo = true
                }) {
                    if (pagePhoto.isVideo) {
                        var playing by remember(pagePhoto.uri) { mutableStateOf(false) }
                        if (pager.currentPage != index) playing = false
                        if (playing) {
                            LocalVideoPlayer(
                                uri = pagePhoto.uri,
                                isCurrent = pager.currentPage == index,
                                onControllerVisibilityChanged = { visible -> chromeVisible = visible },
                            )
                        } else {
                            Box(
                                Modifier.fillMaxSize().clickable(
                                    indication = null,
                                    interactionSource = remember { MutableInteractionSource() },
                                ) { chromeVisible = !chromeVisible },
                                contentAlignment = Alignment.Center,
                            ) {
                                AsyncImage(
                                    model = ImageRequest.Builder(context)
                                        .data(LocalVideoThumbModel(pagePhoto.uri, pagePhoto.takenAt, maxSide = 1280))
                                        .listener(onError = { _, _ -> failed = true }).build(),
                                    imageLoader = loader,
                                    contentDescription = pagePhoto.name,
                                    contentScale = ContentScale.Fit,
                                    modifier = Modifier.fillMaxSize(),
                                )
                                IconButton(
                                    onClick = { playing = true; chromeVisible = false },
                                    modifier = Modifier.size(96.dp).testTag("localVideoPlayButton"),
                                ) {
                                    Icon(Icons.Default.PlayCircle, contentDescription = "播放视频", tint = Color.White, modifier = Modifier.size(80.dp))
                                }
                            }
                        }
                    } else {
                        Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                            ZoomableAsyncImage(model = ImageRequest.Builder(context).data(pagePhoto.uri)
                                .listener(onError = { _, _ -> failed = true }).build(), imageLoader = loader,
                                contentDescription = pagePhoto.name, modifier = Modifier.fillMaxSize(),
                                onClick = { chromeVisible = !chromeVisible })
                            if (failed) Text("照片无法读取，可能已被移动或撤销授权。", color = Color.White, modifier = Modifier.padding(24.dp))
                        }
                    }
                }
            }
        }
        AnimatedVisibility(
            visible = chromeVisible,
            enter = fadeIn(),
            exit = fadeOut(),
            modifier = Modifier.align(Alignment.TopCenter),
        ) {
            TopAppBar(
                modifier = Modifier.clickable(
                    indication = null,
                    interactionSource = remember { MutableInteractionSource() },
                    onClick = {},
                ),
                title = {
                    Column {
                        Text(position, modifier = Modifier.testTag("localViewerPosition"), maxLines = 1, overflow = TextOverflow.Ellipsis)
                        Text(photo.name, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.bodySmall)
                    }
                },
                navigationIcon = {
                    IconButton(onClick = onClose, enabled = !deleting, modifier = Modifier.width(buttonWidth)) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, "返回照片")
                    }
                },
                actions = {
                    BoxWithConstraints {
                        val actions = listOf(
                            LocalPhotoAction("删除", Icons.Default.DeleteOutline, "localPhotoDeleteButton") { onDelete(photo.uri) },
                            LocalPhotoAction("分享", Icons.Default.Share, "localPhotoShareButton") { onShare(photo.uri) },
                            LocalPhotoAction("照片信息", Icons.Default.Info, "localPhotoInfoButton") { showInfo = true },
                        )
                        val positionSize = rememberTextMeasurer().measure(
                            position, style = MaterialTheme.typography.titleLarge, maxLines = 1, softWrap = false,
                        ).size
                        // Leave room for the back button, the count and a readable part of the filename.
                        val titleWidth = with(LocalDensity.current) { maxOf(96.dp, positionSize.width.toDp()) }
                        val slots = ((maxWidth - buttonWidth - titleWidth - 8.dp) / buttonWidth).toInt().coerceAtLeast(1)
                        val visibleCount = if (slots >= actions.size) actions.size else slots - 1
                        val enabled = !deleting && !pager.isScrollInProgress
                        val defaultColors = IconButtonDefaults.iconButtonColors()
                        // During a swipe, keep the toolbar steady while the action target changes.
                        val buttonColors = if (deleting) defaultColors else
                            defaultColors.copy(disabledContentColor = defaultColors.contentColor)
                        var menu by remember(photo.uri, visibleCount) { mutableStateOf(false) }

                        Row {
                            actions.take(visibleCount).forEach { action ->
                                IconButton(onClick = action.run, enabled = enabled, colors = buttonColors,
                                    modifier = Modifier.width(buttonWidth).testTag(action.tag)) {
                                    Icon(action.icon, action.label)
                                }
                            }
                            if (visibleCount < actions.size) Box {
                                IconButton(onClick = { menu = true }, enabled = enabled, colors = buttonColors,
                                    modifier = Modifier.width(buttonWidth).testTag("localPhotoMenu")) {
                                    Icon(Icons.Default.MoreVert, "更多照片操作")
                                }
                                DropdownMenu(expanded = menu, onDismissRequest = { menu = false }) {
                                    actions.drop(visibleCount).forEach { action ->
                                        DropdownMenuItem(
                                            text = { Text(action.label) },
                                            leadingIcon = { Icon(action.icon, contentDescription = null) },
                                            onClick = { menu = false; action.run() },
                                            modifier = Modifier.testTag(action.tag),
                                        )
                                    }
                                }
                            }
                        }
                    }
                },
                colors = TopAppBarDefaults.topAppBarColors(
                    containerColor = Color(0x88000000),
                    titleContentColor = Color.White,
                    navigationIconContentColor = Color.White,
                    actionIconContentColor = Color.White,
                ),
            )
        }
    }
    if (showInfo) {
        ModalBottomSheet(onDismissRequest = { showInfo = false }) { LocalPhotoInfoSheet(photo) }
    }
}

private fun Modifier.viewerOverlay() = fillMaxSize().pointerInput(Unit) {
    // The viewer owns the whole screen, including areas without a clickable control.
    awaitPointerEventScope { while (true) awaitPointerEvent() }
}

/** Resolves a saved grid key after the album is reloaded, accounting for the date headers. */
private fun Map<String, List<LocalPhoto>>.gridIndexOf(key: String): Int? {
    var headerIndex = 0
    for ((day, items) in this) {
        if (key == "day_$day") return headerIndex
        val itemIndex = items.indexOfFirst { it.uri.toString() == key }
        if (itemIndex >= 0) return headerIndex + 1 + itemIndex
        headerIndex += 1 + items.size
    }
    return null
}
