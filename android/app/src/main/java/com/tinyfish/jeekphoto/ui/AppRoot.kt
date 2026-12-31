package com.tinyfish.jeekphoto.ui

import android.os.Build
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.navigation.NavBackStackEntry
import androidx.navigation.NavType
import androidx.navigation.compose.NavHost
import androidx.navigation.compose.composable
import androidx.navigation.compose.rememberNavController
import androidx.navigation.navArgument
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.data.LanPairingUiState
import com.tinyfish.jeekphoto.data.PairingUri
import com.tinyfish.jeekphoto.net.LOCAL_NETWORK_PERMISSION
import com.tinyfish.jeekphoto.net.PairingClient
import com.tinyfish.jeekphoto.util.DiagnosticError
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import com.tinyfish.jeekphoto.net.hasLocalNetworkPermission
import com.tinyfish.jeekphoto.net.isLocalNetworkPermissionRequired
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

object Routes {
    const val HOME = "home"
    const val FOLDER = "folder/{id}"
    const val VIEWER = "viewer"
    const val SETTINGS = "settings"
    const val SYNC_SETTINGS = "sync_settings"
    const val LOCAL_PHOTOS = "local_photos"
    const val OFFLINE_MANAGER = "offline"
    const val OFFLINE_SET = "offline/{id}"
    const val PERSON = "person/{key}?name={name}"

    /** [key] is "p:<person id>" or "g:<group id>"; [name] is shown until the list loads. */
    fun person(key: String, name: String) = "person/$key?name=${android.net.Uri.encode(name)}"

    fun offlineSet(id: String) = "offline/$id"

    fun folder(id: Long) = "folder/$id"
}

private var localNetworkAutoPromptedThisProcess = false

/** Pairing until a server is paired; then the gallery. */
@Composable
fun AppRoot(pendingPairLink: String?, onPairLinkConsumed: () -> Unit) {
    val app = JeekPhotoApp.instance
    val context = LocalContext.current
    val connection by app.connection.collectAsState()
    val imageLoader by app.imageLoader.collectAsState()
    val lanPairingState by app.lanPairing.uiState.collectAsState()
    val lanConnectedMessage by app.lanPairing.lastConnectedMessage.collectAsState()
    val scope = rememberCoroutineScope()
    var pairing by remember { mutableStateOf(false) }
    var pairError by remember { mutableStateOf<DiagnosticError?>(null) }
    var localPhotos by rememberSaveable { mutableStateOf(false) }

    LaunchedEffect(lanConnectedMessage) {
        if (lanConnectedMessage != null) {
            Toast.makeText(context, lanConnectedMessage, Toast.LENGTH_SHORT).show()
            app.lanPairing.consumeConnectedMessage()
        }
    }

    fun pair(link: String) {
        val uri = PairingUri.parse(link)
        if (uri == null) {
            pairError = ErrorDiagnostics.formatCustom(
                summary = "这不是 JeekPhoto 的配对二维码。",
                operation = "解析配对链接",
                reason = "内容不符合 jeekphoto://pair 格式（长度 ${link.length}）",
            )
            return
        }
        pairing = true
        pairError = null
        scope.launch {
            try {
                val deviceName = "${Build.MANUFACTURER} ${Build.MODEL}".trim()
                val clientDeviceId = app.settings.getOrCreateClientDeviceId()
                app.pairWith(PairingClient.pair(uri, deviceName, clientDeviceId))
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                pairError = ErrorDiagnostics.format(
                    operation = "扫码配对",
                    error = e,
                    targetName = uri.serverName,
                    network = app.describeActiveNetwork(),
                    extra = if (uri.hosts.isNotEmpty()) listOf("二维码地址" to uri.hosts.joinToString()) else emptyList(),
                )
            } finally {
                pairing = false
            }
        }
    }

    LaunchedEffect(pendingPairLink) {
        if (pendingPairLink != null) {
            onPairLinkConsumed()
            pair(pendingPairLink)
        }
    }

    val current = connection
    val loader = imageLoader
    if (localPhotos) {
        androidx.activity.compose.BackHandler { localPhotos = false }
        LocalPhotosScreen(onBack = { localPhotos = false })
        LanPairingDialogs(lanPairingState)
        return
    }
    if (current == null || loader == null) {
        PairScreen(busy = pairing, error = pairError, onScanned = ::pair, onOpenLocalPhotos = { localPhotos = true })
        LanPairingDialogs(lanPairingState)
        return
    }

    val hdrThumbs by app.settings.hdrThumbnails.collectAsState(initial = false)
    val localNetworkPermissionLauncher = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        if (allowed || hasLocalNetworkPermission(context)) {
            current.preferLanIfAvailable()
        }
    }
    LaunchedEffect(current) {
        if (isLocalNetworkPermissionRequired() &&
            !localNetworkAutoPromptedThisProcess &&
            app.isLanNetworkTransport() &&
            !hasLocalNetworkPermission(context)
        ) {
            localNetworkAutoPromptedThisProcess = true
            localNetworkPermissionLauncher.launch(LOCAL_NETWORK_PERMISSION)
        }
    }
    HdrWindowMode(hdrThumbs)
    LanPairingDialogs(lanPairingState)
    CompositionLocalProvider(
        LocalConnection provides current,
        LocalImageLoader provides loader.full,
        LocalThumbLoader provides loader.thumbs,
        LocalHdrThumbs provides hdrThumbs,
    ) {
        key(current) {
            val navController = rememberNavController()

            // While a screen animates in or out it still takes taps: tapping a folder right after going
            // back would hit the departing screen and open one of its subfolders, and a quick second
            // back would pop twice. Only the screen that is fully shown (resumed) may navigate.
            fun NavBackStackEntry.go(route: String) {
                if (lifecycle.currentState == Lifecycle.State.RESUMED) navController.navigate(route)
            }
            fun NavBackStackEntry.back() {
                if (lifecycle.currentState == Lifecycle.State.RESUMED) navController.popBackStack()
            }

            val jump: (com.tinyfish.jeekphoto.api.models.MediaItem, JumpTarget) -> Unit = { item, target ->
                PhotoJump.start(
                    item, target, current,
                    openFolder = { navController.currentBackStackEntry?.go(Routes.folder(it)) },
                    goHome = { navController.popBackStack(Routes.HOME, inclusive = false) },
                )
            }

            CompositionLocalProvider(LocalPhotoJump provides jump) {
                NavHost(navController, startDestination = Routes.HOME) {
                    composable(Routes.HOME) { entry ->
                        HomeScreen(
                            onOpenFolder = { entry.go(Routes.folder(it)) },
                            onOpenViewer = { entry.go(Routes.VIEWER) },
                            onOpenSettings = { entry.go(Routes.SETTINGS) },
                            onOpenSyncSettings = { entry.go(Routes.SYNC_SETTINGS) },
                            onOpenPerson = { key, name -> entry.go(Routes.person(key, name)) },
                        )
                    }
                    composable(Routes.FOLDER, arguments = listOf(navArgument("id") { type = NavType.LongType })) { entry ->
                        FolderScreen(
                            folderId = entry.arguments?.getLong("id") ?: 0,
                            onOpenFolder = { entry.go(Routes.folder(it)) },
                            onOpenViewer = { entry.go(Routes.VIEWER) },
                            onBack = { entry.back() },
                        )
                    }
                    composable(Routes.VIEWER) { entry ->
                        DisposableEffect(Unit) {
                            app.setMediaViewerOpen(true)
                            onDispose { app.setMediaViewerOpen(false) }
                        }
                        ViewerScreen(onClose = { entry.back() })
                    }
                    composable(Routes.OFFLINE_MANAGER) { entry ->
                        OfflineManagerScreen(
                            onOpenSet = { entry.go(Routes.offlineSet(it)) },
                            onBack = { entry.back() },
                        )
                    }
                    composable(Routes.OFFLINE_SET) { entry ->
                        OfflineSetScreen(
                            setId = entry.arguments?.getString("id") ?: "",
                            onOpenViewer = { entry.go(Routes.VIEWER) },
                            onBack = { entry.back() },
                        )
                    }
                    composable(
                        Routes.PERSON,
                        arguments = listOf(navArgument("key") { type = NavType.StringType }, navArgument("name") { type = NavType.StringType; defaultValue = "" }),
                    ) { entry ->
                        PersonScreen(
                            key = entry.arguments?.getString("key") ?: "",
                            initialName = entry.arguments?.getString("name") ?: "",
                            onOpenViewer = { entry.go(Routes.VIEWER) },
                            onBack = { entry.back() },
                        )
                    }
                    composable(Routes.SETTINGS) { entry ->
                        SettingsScreen(
                            onOpenSyncSettings = { entry.go(Routes.SYNC_SETTINGS) },
                            onOpenOfflineManager = { entry.go(Routes.OFFLINE_MANAGER) },
                            onBack = { entry.back() },
                        )
                    }
                    composable(Routes.SYNC_SETTINGS) { entry ->
                        SyncSettingsScreen(onBack = { entry.back() })
                    }
                    // Accept navigation state saved by versions that opened local photos as a separate screen.
                    composable(Routes.LOCAL_PHOTOS) { entry ->
                        LocalPhotosScreen(
                            onBack = { entry.back() },
                            onOpenSettings = { entry.go(Routes.SETTINGS) },
                            onOpenSyncSettings = { entry.go(Routes.SYNC_SETTINGS) },
                        )
                    }
                }
            }
        }
        UpdatePrompt()
    }
}

@Composable
private fun LanPairingDialogs(state: LanPairingUiState) {
    val coordinator = JeekPhotoApp.instance.lanPairing
    when (state) {
        LanPairingUiState.Idle -> Unit

        is LanPairingUiState.PromptConnect -> {
            AlertDialog(
                onDismissRequest = {},
                title = { Text("发现局域网电脑") },
                text = {
                    val extra = if (state.alreadyPairedOther) {
                        "\n当前已连接其他电脑，确认连接后将切换到此电脑。"
                    } else {
                        ""
                    }
                    Text(
                        "在局域网内发现“${state.server.name}”，是否需要连接？$extra",
                        modifier = Modifier.testTag("lanDiscoverMessage"),
                    )
                },
                dismissButton = {
                    TextButton(
                        onClick = { coordinator.rejectPrompt(state.server) },
                        modifier = Modifier.testTag("lanDiscoverReject"),
                    ) {
                        Text("否，不再提示")
                    }
                },
                confirmButton = {
                    Button(
                        onClick = { coordinator.acceptPrompt(state.server) },
                        modifier = Modifier.testTag("lanDiscoverAccept"),
                    ) {
                        Text("是，连接")
                    }
                },
            )
        }

        is LanPairingUiState.Requesting -> {
            AlertDialog(
                onDismissRequest = {},
                title = { Text("正在发起连接") },
                text = {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(12.dp),
                    ) {
                        CircularProgressIndicator(modifier = Modifier.size(24.dp), strokeWidth = 2.5.dp)
                        Text("正在向“${state.server.name}”发起连接请求…")
                    }
                },
                confirmButton = {
                    TextButton(
                        onClick = { coordinator.cancelPairing() },
                        modifier = Modifier.testTag("lanPairCancel"),
                    ) {
                        Text("取消")
                    }
                },
            )
        }

        is LanPairingUiState.WaitingDesktopConfirm -> {
            AlertDialog(
                onDismissRequest = {},
                title = { Text("请在电脑上确认数字") },
                text = {
                    Column(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalAlignment = Alignment.CenterHorizontally,
                    ) {
                        Text(
                            "请在“${state.server.name}”弹出的提示中，选择以下 2 位数字以授权连接：",
                            textAlign = TextAlign.Center,
                        )
                        Spacer(Modifier.height(16.dp))
                        Text(
                            text = state.code,
                            fontSize = 48.sp,
                            fontWeight = FontWeight.Bold,
                            color = MaterialTheme.colorScheme.primary,
                            modifier = Modifier.padding(vertical = 4.dp).testTag("lanPairCode"),
                        )
                        Spacer(Modifier.height(8.dp))
                        Text(
                            text = "剩余 ${state.remainingSeconds} 秒",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.testTag("lanPairCountdown"),
                        )
                    }
                },
                confirmButton = {
                    TextButton(
                        onClick = { coordinator.cancelPairing() },
                        modifier = Modifier.testTag("lanPairCancel"),
                    ) {
                        Text("取消")
                    }
                },
            )
        }

        is LanPairingUiState.ResultError -> {
            AlertDialog(
                onDismissRequest = { coordinator.dismissError() },
                title = { Text("配对未完成") },
                text = {
                    if (!state.details.isNullOrBlank()) {
                        DiagnosticErrorCard(
                            summary = state.message,
                            details = state.details,
                            summaryTestTag = "lanPairErrorMessage",
                            detailsTestTag = "lanPairErrorDetails",
                            copyTestTag = "lanPairErrorCopy",
                        )
                    } else {
                        Text(
                            state.message,
                            modifier = Modifier.testTag("lanPairErrorMessage"),
                        )
                    }
                },
                dismissButton = {
                    TextButton(
                        onClick = { coordinator.dismissError() },
                        modifier = Modifier.testTag("lanPairErrorClose"),
                    ) {
                        Text("关闭")
                    }
                },
                confirmButton = {
                    Button(
                        onClick = { coordinator.acceptPrompt(state.server) },
                        modifier = Modifier.testTag("lanPairRetry"),
                    ) {
                        Text("重试")
                    }
                },
            )
        }
    }
}
