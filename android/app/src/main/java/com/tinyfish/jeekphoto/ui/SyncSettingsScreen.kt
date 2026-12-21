package com.tinyfish.jeekphoto.ui

import android.app.Activity
import android.content.IntentSender
import android.net.Uri
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.api.models.SyncCategoryConfig
import com.tinyfish.jeekphoto.api.models.SyncConfigResponse
import com.tinyfish.jeekphoto.data.MeshServerEntry
import com.tinyfish.jeekphoto.data.SyncDirection
import com.tinyfish.jeekphoto.data.SyncNetworkBlock
import com.tinyfish.jeekphoto.data.SyncRunState
import com.tinyfish.jeekphoto.data.canManageMedia
import com.tinyfish.jeekphoto.data.deleteLocalPhotos
import com.tinyfish.jeekphoto.data.isWifiSsidExcluded
import com.tinyfish.jeekphoto.data.openManageAllFilesSettings
import com.tinyfish.jeekphoto.data.supportsSilentMediaDelete
import com.tinyfish.jeekphoto.net.ConnectionState
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

private val syncSettingsTimeFormatter: DateTimeFormatter = DateTimeFormatter.ofPattern("MM-dd HH:mm")

internal enum class SyncPillTone {
    NEUTRAL,
    INFO,
    SUCCESS,
    WARNING,
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SyncSettingsScreen(onBack: () -> Unit) {
    val app = JeekPhotoApp.instance
    val connection = LocalConnection.current
    val context = LocalContext.current
    val scope = rememberCoroutineScope()

    val connState by connection.state.collectAsState()
    val syncPhotos by app.settings.syncPhotos.collectAsState(initial = false)
    val syncScreenshots by app.settings.syncScreenshots.collectAsState(initial = false)
    val syncPhotosDirection by app.settings.syncPhotosDirection.collectAsState(initial = SyncDirection.SEND_RECEIVE)
    val syncScreenshotsDirection by app.settings.syncScreenshotsDirection.collectAsState(initial = SyncDirection.SEND_RECEIVE)
    val syncWifiOnly by app.settings.syncWifiOnly.collectAsState(initial = true)
    val excludedWifis by app.settings.syncExcludedWifis.collectAsState(initial = emptyList())
    val knownWifis by app.settings.knownWifiSsids.collectAsState(initial = emptyList())
    val meshServers by app.settings.meshServers.collectAsState(initial = emptyList())
    val syncStatus by app.photoSync.status.collectAsState()

    var pcSyncConfig by remember { mutableStateOf<SyncConfigResponse?>(null) }
    var configRefreshTick by remember { mutableIntStateOf(0) }
    var showSyncMeteredDialog by remember { mutableStateOf(false) }
    var meteredBlockedSsid by remember { mutableStateOf<String?>(null) }
    var showExcludedWifis by remember { mutableStateOf(false) }
    var showSwitchPcDialog by remember { mutableStateOf(false) }
    var switchingServerId by remember { mutableStateOf<String?>(null) }
    var meshSwitchMessage by remember { mutableStateOf<String?>(null) }
    var manageMediaGranted by remember { mutableStateOf(canManageMedia()) }
    var deleteConsent by remember { mutableStateOf<CompletableDeferred<Boolean>?>(null) }

    val consentLauncher = rememberLauncherForActivityResult(ActivityResultContracts.StartIntentSenderForResult()) {
        deleteConsent?.complete(it.resultCode == Activity.RESULT_OK)
    }
    suspend fun requestDeleteConsent(sender: IntentSender): Boolean {
        val deferred = CompletableDeferred<Boolean>()
        deleteConsent = deferred
        return try {
            consentLauncher.launch(IntentSenderRequest.Builder(sender).build())
            deferred.await()
        } finally {
            deleteConsent = null
        }
    }

    fun confirmPendingLocalDeletes() {
        val targets = syncStatus.pendingLocalDeletes.mapTo(HashSet()) { Uri.parse(it.uri) }
        if (targets.isEmpty()) return
        scope.launch {
            val result = deleteLocalPhotos(context, targets, mediaStore = true, ::requestDeleteConsent)
            if (result.deleted.isNotEmpty()) {
                val deviceId = connection.config.deviceId.ifBlank { "default" }
                app.photoSync.markPendingLocalDeletesRemoved(deviceId, result.deleted.mapTo(HashSet()) { it.toString() })
                Toast.makeText(context, "已同步删除手机端 ${result.deleted.size} 个文件", Toast.LENGTH_SHORT).show()
            }
        }
    }

    LifecycleEventEffect(Lifecycle.Event.ON_RESUME) {
        manageMediaGranted = canManageMedia()
        configRefreshTick++
    }

    LaunchedEffect(connState is ConnectionState.Connected, connection.config.fingerprint, configRefreshTick) {
        if (connState is ConnectionState.Connected) {
            pcSyncConfig = withContext(Dispatchers.IO) {
                runCatching { connection.sync.getSyncConfig().takeIf { it.isSuccessful }?.body() }.getOrNull()
            }
        } else {
            pcSyncConfig = null
        }
    }

    val isConnected = connState is ConnectionState.Connected
    val currentPeer = meshServers.firstOrNull { it.fingerprint.equals(connection.config.fingerprint, ignoreCase = true) }
    val activePeerSyncEnabled = currentPeer?.syncEnabled ?: true
    val pcAllowsSync = pcSyncConfig?.syncEnabled ?: true
    val photosCat = pcSyncConfig?.categories?.firstOrNull { it.category == SyncCategory.PHOTOS }
    val screenshotsCat = pcSyncConfig?.categories?.firstOrNull { it.category == SyncCategory.SCREENSHOTS }
    val anyCategoryEnabled = syncPhotos || syncScreenshots

    val photosIssue = if (syncPhotos && isConnected && pcSyncConfig != null) describePcCategoryIssue(photosCat) else null
    val screenshotsIssue = if (syncScreenshots && isConnected && pcSyncConfig != null) describePcCategoryIssue(screenshotsCat) else null
    val hasAnyReadyEnabledCategory = (syncPhotos && photosIssue == null) || (syncScreenshots && screenshotsIssue == null)
    val allEnabledCategoriesBlockedOnPc = anyCategoryEnabled && isConnected && pcSyncConfig != null && !hasAnyReadyEnabledCategory
    val anyEnabledCategoryBlockedOnPc = photosIssue != null || screenshotsIssue != null

    LaunchedEffect(pcSyncConfig, activePeerSyncEnabled, allEnabledCategoriesBlockedOnPc, syncStatus.state, syncStatus.error) {
        val err = syncStatus.error
        if (!syncStatus.isRunning &&
            syncStatus.state == SyncRunState.ERROR &&
            !err.isNullOrBlank() &&
            pcSyncConfig != null &&
            pcAllowsSync &&
            activePeerSyncEnabled &&
            !allEnabledCategoriesBlockedOnPc &&
            (err.contains("同步目录") || err.contains("允许同步") || err.contains("已关闭与此电脑"))
        ) {
            app.photoSync.dismissBanner()
        }
    }

    if (showSyncMeteredDialog) {
        SyncMeteredConfirmDialog(
            blockedWifiSsid = meteredBlockedSsid,
            onDismiss = { showSyncMeteredDialog = false },
            onSyncOnce = {
                showSyncMeteredDialog = false
                app.scheduleSyncIfEnabled(manual = true, allowMeteredOnce = true)
            },
            onWaitWifi = {
                val blocked = meteredBlockedSsid
                showSyncMeteredDialog = false
                app.photoSync.markWaitingWifi(blockedWifiSsid = blocked)
                if (blocked == null) {
                    app.photoSync.triggerSync(wifiOnly = true, allowMeteredOnce = false, replace = false)
                }
            },
        )
    }

    if (showExcludedWifis) {
        ExcludedWifiDialog(
            excludedWifis = excludedWifis,
            knownWifis = knownWifis,
            onAddWifi = { ssid ->
                scope.launch {
                    app.settings.addExcludedWifi(ssid)
                    app.refreshSyncSchedule(triggerImmediate = false)
                }
            },
            onRemoveWifi = { ssid ->
                scope.launch {
                    val wasCurrent = ssid.equals(app.currentWifiSsid(), ignoreCase = true)
                    app.settings.removeExcludedWifi(ssid)
                    app.refreshSyncSchedule(triggerImmediate = wasCurrent)
                }
            },
            onToggleWifi = { ssid ->
                scope.launch {
                    val removing = isWifiSsidExcluded(ssid, excludedWifis)
                    val wasCurrent = ssid.equals(app.currentWifiSsid(), ignoreCase = true)
                    app.settings.toggleExcludedWifi(ssid)
                    app.refreshSyncSchedule(triggerImmediate = removing && wasCurrent)
                }
            },
            onDismiss = { showExcludedWifis = false },
        )
    }

    if (showSwitchPcDialog && meshServers.size > 1) {
        SwitchTargetPcDialog(
            servers = meshServers,
            currentFingerprint = connection.config.fingerprint,
            switchingServerId = switchingServerId,
            onSelect = { peer ->
                switchingServerId = peer.deviceId
                meshSwitchMessage = "正在切换到 ${peer.name}…"
                scope.launch {
                    runCatching { app.switchToMeshServer(peer) }
                        .onSuccess {
                            meshSwitchMessage = "已切换到 ${peer.name}。"
                            showSwitchPcDialog = false
                        }
                        .onFailure { meshSwitchMessage = "切换失败：${it.message}" }
                    switchingServerId = null
                }
            },
            onDismiss = { if (switchingServerId == null) showSwitchPcDialog = false },
        )
    }

    val compactLandscape = isCompactLandscape()
    Scaffold(
        contentWindowInsets = listScaffoldInsets(),
        topBar = {
            TopAppBar(
                expandedHeight = listTopBarHeight(compactLandscape),
                windowInsets = listTopBarInsets(),
                title = {
                    Text(
                        "照片同步",
                        style = if (compactLandscape) MaterialTheme.typography.titleMedium else androidx.compose.material3.LocalTextStyle.current,
                    )
                },
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回")
                    }
                },
            )
        },
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .edgeToEdgeContentPadding(padding, consumeBottom = false)
                .verticalScroll(rememberScrollState())
                .padding(start = 16.dp, end = 16.dp, top = 12.dp, bottom = 20.dp + padding.calculateBottomPadding()),
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            // Card 1: Target PC & Live Sync Status
            val (badgeText, badgeTone) = when {
                syncStatus.isRunning -> "同步中" to SyncPillTone.INFO
                !activePeerSyncEnabled -> "未启用此电脑" to SyncPillTone.NEUTRAL
                !pcAllowsSync -> "电脑已暂停" to SyncPillTone.WARNING
                !anyCategoryEnabled -> "未开启" to SyncPillTone.NEUTRAL
                allEnabledCategoriesBlockedOnPc -> "需电脑设目录" to SyncPillTone.WARNING
                !isConnected -> "离线" to SyncPillTone.NEUTRAL
                syncStatus.state == SyncRunState.WAITING_WIFI -> "等待 Wi-Fi" to SyncPillTone.NEUTRAL
                syncStatus.state == SyncRunState.ERROR -> "上次出错" to SyncPillTone.WARNING
                anyEnabledCategoryBlockedOnPc -> "部分待配置" to SyncPillTone.WARNING
                else -> "已就绪" to SyncPillTone.SUCCESS
            }

            Surface(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(14.dp),
                tonalElevation = 1.dp,
            ) {
                Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text(connection.config.serverName, style = MaterialTheme.typography.titleMedium)
                            Text(
                                when (val s = connState) {
                                    is ConnectionState.Connected -> if (s.isLan) "内网直连" else "外网连接"
                                    ConnectionState.Connecting -> "正在连接电脑…"
                                    is ConnectionState.Offline -> "当前离线，连上电脑后自动同步"
                                },
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                        SyncStatusPill(text = badgeText, tone = badgeTone)
                    }

                    // Multi-PC toggle & switcher right on the current PC card (no duplicate card at bottom)
                    if (currentPeer != null && (meshServers.size > 1 || !currentPeer.syncEnabled)) {
                        HorizontalDivider()
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .toggleable(value = currentPeer.syncEnabled, onValueChange = { enabled ->
                                    scope.launch {
                                        app.settings.setMeshServerSyncEnabled(currentPeer.deviceId, enabled)
                                        app.refreshSyncSchedule(triggerImmediate = enabled)
                                    }
                                })
                                .padding(vertical = 2.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(12.dp),
                        ) {
                            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                                Text("允许与此电脑同步", style = MaterialTheme.typography.bodyMedium)
                                Text(
                                    if (currentPeer.syncEnabled) {
                                        "仅同步当前连接的电脑，切到其他电脑时需单独开启"
                                    } else {
                                        "开启后，下方已选目录将与这台电脑自动同步"
                                    },
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                            Switch(checked = currentPeer.syncEnabled, onCheckedChange = null)
                        }
                        if (meshServers.size > 1) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                            ) {
                                Text(
                                    "已互联 ${meshServers.size} 台电脑",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    modifier = Modifier.weight(1f),
                                )
                                OutlinedButton(
                                    enabled = switchingServerId == null,
                                    onClick = { showSwitchPcDialog = true },
                                ) {
                                    Text("切换电脑")
                                }
                            }
                        }
                        meshSwitchMessage?.let { msg ->
                            Text(msg, color = MaterialTheme.colorScheme.primary, style = MaterialTheme.typography.bodySmall)
                        }
                    }

                    if (syncStatus.isRunning) {
                        if (syncStatus.total > 0) {
                            LinearProgressIndicator(
                                progress = { (syncStatus.done.toFloat() / syncStatus.total).coerceIn(0f, 1f) },
                                modifier = Modifier.fillMaxWidth(),
                            )
                        } else {
                            LinearProgressIndicator(modifier = Modifier.fillMaxWidth())
                        }
                    }

                    // At most ONE contextual blocker box, prioritized cleanly so alerts never stack redundantly.
                    when {
                        syncStatus.isRunning -> {
                            val runningText = if (syncStatus.total > 0) {
                                "正在同步：${syncStatus.done}/${syncStatus.total} ${syncStatus.currentFile}".trim()
                            } else {
                                syncStatus.phase.ifBlank { "正在扫描…" }
                            }
                            Text(
                                runningText,
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier.testTag("syncStatusText"),
                            )
                        }
                        !activePeerSyncEnabled -> Unit
                        !pcAllowsSync -> {
                            SyncAlertBox(
                                text = "电脑端已暂停此手机同步，请在电脑管理窗口「设置」页打开允许开关。",
                            )
                        }
                        allEnabledCategoriesBlockedOnPc -> {
                            SyncAlertBox(
                                text = "电脑端尚未为已开启的目录设置路径，请在电脑管理窗口「设置」页指定根目录或同步目录。",
                                testTag = "syncPcConfigStatus",
                            )
                        }
                        syncStatus.pendingLocalDeletes.isNotEmpty() -> {
                            SyncAlertBox(
                                text = "电脑端已删除 ${syncStatus.pendingLocalDeletes.size} 个文件，待从手机同步删除。",
                                actionLabel = "确认删除",
                                onAction = ::confirmPendingLocalDeletes,
                            )
                        }
                        else -> {
                            val isError = !syncStatus.error.isNullOrBlank() && anyCategoryEnabled
                            val summary = when {
                                isError -> "上次出错：${syncStatus.error}"
                                syncStatus.state == SyncRunState.WAITING_WIFI -> {
                                    val blocked = syncStatus.blockedWifiSsid
                                    if (!blocked.isNullOrBlank()) "当前 Wi-Fi「$blocked」已设为不同步" else "等待连接 Wi-Fi 后自动同步"
                                }
                                syncStatus.lastSyncAt != null -> {
                                    val time = Instant.ofEpochMilli(syncStatus.lastSyncAt!!)
                                        .atZone(ZoneId.systemDefault())
                                        .format(syncSettingsTimeFormatter)
                                    "最近同步：$time（${syncStatus.lastSummary ?: "已是最新"}）"
                                }
                                !anyCategoryEnabled -> "在下方开启「照片」或「截图与录屏」后将自动同步"
                                else -> "尚未同步"
                            }
                            Text(
                                summary,
                                style = MaterialTheme.typography.bodySmall,
                                color = if (isError) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier.testTag("syncStatusText"),
                            )
                        }
                    }

                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        val canSyncNow = syncStatus.isRunning ||
                            (isConnected && anyCategoryEnabled && activePeerSyncEnabled && pcAllowsSync && !allEnabledCategoriesBlockedOnPc)
                        Button(
                            onClick = {
                                if (syncStatus.isRunning) {
                                    app.photoSync.requestCancel()
                                } else {
                                    when (val block = app.syncNetworkBlock(wifiOnly = syncWifiOnly, allowMeteredOnce = false, excludedWifiSsids = excludedWifis)) {
                                        SyncNetworkBlock.None -> app.scheduleSyncIfEnabled(manual = true, allowMeteredOnce = false)
                                        SyncNetworkBlock.WaitingWifi -> {
                                            meteredBlockedSsid = null
                                            showSyncMeteredDialog = true
                                        }
                                        is SyncNetworkBlock.ExcludedWifi -> {
                                            meteredBlockedSsid = block.ssid
                                            showSyncMeteredDialog = true
                                        }
                                    }
                                }
                            },
                            enabled = canSyncNow,
                            modifier = Modifier.testTag("syncNowButton"),
                        ) {
                            Text(if (syncStatus.isRunning) "停止同步" else "立即同步")
                        }
                        if (isConnected && !syncStatus.isRunning) {
                            TextButton(onClick = { configRefreshTick++ }) {
                                Text("刷新状态")
                            }
                        }
                    }
                }
            }

            // Card 2: Sync Folders & Direction
            Surface(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(14.dp),
                tonalElevation = 1.dp,
            ) {
                Column(
                    Modifier
                        .padding(16.dp)
                        .alpha(if (activePeerSyncEnabled) 1f else 0.65f),
                    verticalArrangement = Arrangement.spacedBy(12.dp),
                ) {
                    Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                        Text("同步内容", style = MaterialTheme.typography.titleMedium)
                        if (!activePeerSyncEnabled) {
                            Text(
                                "开启上方“允许与此电脑同步”后，以下目录设置才会生效。",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                    }

                    SyncCategoryToggleSection(
                        title = "照片（相机相册）",
                        subtitle = "DCIM/Camera",
                        pcStatusText = if (syncPhotos && activePeerSyncEnabled && isConnected && pcSyncConfig != null) {
                            photosIssue ?: "电脑端目录已就绪"
                        } else {
                            null
                        },
                        pcStatusIsError = photosIssue != null,
                        enabled = syncPhotos,
                        direction = syncPhotosDirection,
                        switchTestTag = "syncPhotosSwitch",
                        directionTestTagPrefix = "settingsPhotosDir",
                        onToggle = { enabled ->
                            scope.launch {
                                app.settings.setSyncPhotos(enabled)
                                app.refreshSyncSchedule(triggerImmediate = enabled)
                            }
                        },
                        onSelectDirection = { dir ->
                            scope.launch {
                                app.settings.setSyncPhotosDirection(dir)
                                app.refreshSyncSchedule(triggerImmediate = true)
                            }
                        },
                    )

                    HorizontalDivider()

                    SyncCategoryToggleSection(
                        title = "截图与录屏",
                        subtitle = "Screenshots 及录屏目录",
                        pcStatusText = if (syncScreenshots && activePeerSyncEnabled && isConnected && pcSyncConfig != null) {
                            screenshotsIssue ?: "电脑端目录已就绪"
                        } else {
                            null
                        },
                        pcStatusIsError = screenshotsIssue != null,
                        enabled = syncScreenshots,
                        direction = syncScreenshotsDirection,
                        switchTestTag = "syncScreenshotsSwitch",
                        directionTestTagPrefix = "settingsScreenshotsDir",
                        onToggle = { enabled ->
                            scope.launch {
                                app.settings.setSyncScreenshots(enabled)
                                app.refreshSyncSchedule(triggerImmediate = enabled)
                            }
                        },
                        onSelectDirection = { dir ->
                            scope.launch {
                                app.settings.setSyncScreenshotsDirection(dir)
                                app.refreshSyncSchedule(triggerImmediate = true)
                            }
                        },
                    )

                    val needsLocalDelete = activePeerSyncEnabled && (
                        (syncPhotos && syncPhotosDirection != SyncDirection.SEND_ONLY) ||
                            (syncScreenshots && syncScreenshotsDirection != SyncDirection.SEND_ONLY)
                        )
                    if (needsLocalDelete && supportsSilentMediaDelete() && !manageMediaGranted) {
                        Surface(
                            color = MaterialTheme.colorScheme.secondaryContainer,
                            shape = RoundedCornerShape(10.dp),
                            modifier = Modifier.fillMaxWidth(),
                        ) {
                            Row(
                                modifier = Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 10.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                            ) {
                                Text(
                                    "授予所有文件访问权限后，电脑删除照片时手机可自动同步删除，无需每次确认。",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSecondaryContainer,
                                    modifier = Modifier.weight(1f),
                                )
                                TextButton(onClick = { openManageAllFilesSettings(context) }) {
                                    Text("去开启")
                                }
                            }
                        }
                    }
                }
            }

            // Card 3: Network Conditions
            Surface(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(14.dp),
                tonalElevation = 1.dp,
            ) {
                Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text("网络条件", style = MaterialTheme.typography.titleMedium)
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .toggleable(value = syncWifiOnly, onValueChange = { wifiOnly ->
                                scope.launch {
                                    app.settings.setSyncWifiOnly(wifiOnly)
                                    app.refreshSyncSchedule(triggerImmediate = false)
                                }
                            })
                            .padding(vertical = 4.dp)
                            .testTag("syncWifiOnlySwitch"),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(12.dp),
                    ) {
                        Column(Modifier.weight(1f)) {
                            Text("仅在 Wi-Fi 下同步", style = MaterialTheme.typography.bodyLarge)
                            Text(
                                "使用移动数据时暂停自动同步",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                        Switch(checked = syncWifiOnly, onCheckedChange = null)
                    }
                    HorizontalDivider()
                    ExcludedWifiRow(
                        excludedWifis = excludedWifis,
                        onManage = { showExcludedWifis = true },
                        testTag = "settingsExcludedWifiRow",
                    )
                }
            }
        }
    }
}

@Composable
private fun SwitchTargetPcDialog(
    servers: List<MeshServerEntry>,
    currentFingerprint: String,
    switchingServerId: String?,
    onSelect: (MeshServerEntry) -> Unit,
    onDismiss: () -> Unit,
) {
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("选择目标电脑") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(
                    "同网络内的电脑已自动授权，点击即可切换当前连接与同步目标。",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                servers.forEachIndexed { index, peer ->
                    if (index > 0) HorizontalDivider()
                    val isCurrent = peer.fingerprint.equals(currentFingerprint, ignoreCase = true)
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable(enabled = !isCurrent && switchingServerId == null) { onSelect(peer) }
                            .padding(vertical = 6.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Row(
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(6.dp),
                            ) {
                                Text(
                                    peer.name,
                                    style = MaterialTheme.typography.titleSmall,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                                if (isCurrent) {
                                    SyncStatusPill(text = "当前", tone = SyncPillTone.INFO)
                                }
                            }
                            Text(
                                buildString {
                                    append(if (peer.syncEnabled) "允许同步" else "未开启同步")
                                    if (peer.allHosts.isNotEmpty()) {
                                        append(" · ")
                                        append(peer.allHosts.first())
                                    }
                                },
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                            )
                        }
                        if (!isCurrent) {
                            Text(
                                if (switchingServerId == peer.deviceId) "连接中…" else "切换",
                                style = MaterialTheme.typography.labelLarge,
                                color = MaterialTheme.colorScheme.primary,
                            )
                        }
                    }
                }
            }
        },
        confirmButton = {
            TextButton(onClick = onDismiss, enabled = switchingServerId == null) { Text("关闭") }
        },
    )
}

@Composable
private fun SyncCategoryToggleSection(
    title: String,
    subtitle: String,
    pcStatusText: String?,
    pcStatusIsError: Boolean,
    enabled: Boolean,
    direction: SyncDirection,
    switchTestTag: String,
    directionTestTagPrefix: String,
    onToggle: (Boolean) -> Unit,
    onSelectDirection: (SyncDirection) -> Unit,
) {
    Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .toggleable(value = enabled, onValueChange = onToggle)
                .padding(vertical = 2.dp)
                .testTag(switchTestTag),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Text(title, style = MaterialTheme.typography.bodyLarge)
                Text(
                    subtitle,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
            Switch(checked = enabled, onCheckedChange = null)
        }
        if (enabled) {
            pcStatusText?.let { status ->
                Text(
                    status,
                    style = MaterialTheme.typography.bodySmall,
                    color = if (pcStatusIsError) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.primary,
                )
            }
            SyncDirectionChips(
                direction = direction,
                onSelect = onSelectDirection,
                testTagPrefix = directionTestTagPrefix,
                showDescription = true,
            )
        }
    }
}

@Composable
internal fun SyncStatusPill(text: String, isWarning: Boolean) {
    SyncStatusPill(text = text, tone = if (isWarning) SyncPillTone.WARNING else SyncPillTone.NEUTRAL)
}

@Composable
internal fun SyncStatusPill(text: String, tone: SyncPillTone) {
    val (bg, fg) = when (tone) {
        SyncPillTone.NEUTRAL -> MaterialTheme.colorScheme.surfaceVariant to MaterialTheme.colorScheme.onSurfaceVariant
        SyncPillTone.INFO -> MaterialTheme.colorScheme.primaryContainer to MaterialTheme.colorScheme.onPrimaryContainer
        SyncPillTone.SUCCESS -> MaterialTheme.colorScheme.secondaryContainer to MaterialTheme.colorScheme.onSecondaryContainer
        SyncPillTone.WARNING -> MaterialTheme.colorScheme.errorContainer to MaterialTheme.colorScheme.onErrorContainer
    }
    Surface(
        shape = RoundedCornerShape(999.dp),
        color = bg,
    ) {
        Text(
            text = text,
            style = MaterialTheme.typography.labelSmall,
            color = fg,
            modifier = Modifier.padding(horizontal = 8.dp, vertical = 3.dp),
        )
    }
}

@Composable
private fun SyncAlertBox(
    text: String,
    actionLabel: String? = null,
    onAction: (() -> Unit)? = null,
    testTag: String? = null,
) {
    Surface(
        color = MaterialTheme.colorScheme.errorContainer,
        shape = RoundedCornerShape(10.dp),
        modifier = Modifier.fillMaxWidth().let { if (testTag != null) it.testTag(testTag) else it },
    ) {
        Row(
            modifier = Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 10.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text(
                text = text,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onErrorContainer,
                modifier = Modifier.weight(1f),
            )
            if (actionLabel != null && onAction != null) {
                TextButton(onClick = onAction) {
                    Text(actionLabel)
                }
            }
        }
    }
}

private fun describePcCategoryIssue(cat: SyncCategoryConfig?): String? = when {
    cat == null || !cat.configured -> "电脑端未设目录"
    !cat.directoryExists -> "电脑端目录不存在"
    !cat.markerValid -> "电脑端目录缺少 .stfolder 保护标记"
    else -> null
}
