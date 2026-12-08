package com.tinyfish.jeekphoto.ui

import android.app.Activity
import android.content.IntentSender
import android.net.Uri
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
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

    val currentPeer = meshServers.firstOrNull { it.fingerprint.equals(connection.config.fingerprint, ignoreCase = true) }
    val activePeerSyncEnabled = currentPeer?.syncEnabled ?: true
    val pcAllowsSync = pcSyncConfig?.syncEnabled ?: true
    val photosCat = pcSyncConfig?.categories?.firstOrNull { it.category == SyncCategory.PHOTOS }
    val screenshotsCat = pcSyncConfig?.categories?.firstOrNull { it.category == SyncCategory.SCREENSHOTS }
    val anyCategoryEnabled = syncPhotos || syncScreenshots

    val pcFolderIssueText = remember(pcSyncConfig, syncPhotos, syncScreenshots) {
        if (pcSyncConfig == null) return@remember null
        val issues = buildList {
            if (syncPhotos) describePcCategoryIssue("照片", photosCat)?.let(::add)
            if (syncScreenshots) describePcCategoryIssue("截图", screenshotsCat)?.let(::add)
        }
        if (issues.isEmpty()) null else issues.joinToString("；") + "。请在电脑管理窗口的「同步」页设置目录。"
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
            // Card 1: Overview & Status
            val (badgeText, badgeIsError) = when {
                syncStatus.isRunning -> "同步中" to false
                !anyCategoryEnabled -> "未开启" to false
                !activePeerSyncEnabled -> "本机已暂停" to true
                !pcAllowsSync -> "电脑已暂停" to true
                pcFolderIssueText != null -> "需配置电脑" to true
                syncStatus.state == SyncRunState.ERROR -> "出错" to true
                syncStatus.state == SyncRunState.WAITING_WIFI -> "等待 Wi-Fi" to false
                connState !is ConnectionState.Connected -> "未连接电脑" to false
                else -> "已就绪" to false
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
                        Column(Modifier.weight(1f)) {
                            Text("目标电脑：${connection.config.serverName}", style = MaterialTheme.typography.titleMedium)
                            Text(
                                when (val s = connState) {
                                    is ConnectionState.Connected -> "已通过${if (s.isLan) "内网" else "外网"}连接"
                                    ConnectionState.Connecting -> "正在连接电脑…"
                                    is ConnectionState.Offline -> "当前离线（连上电脑后自动同步）"
                                },
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                        SyncStatusPill(text = badgeText, isWarning = badgeIsError)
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

                    val hasBlockerAlert = (currentPeer != null && !currentPeer.syncEnabled) || !pcAllowsSync || pcFolderIssueText != null
                    val syncSummaryText = remember(syncStatus, hasBlockerAlert) {
                        when {
                            syncStatus.isRunning -> if (syncStatus.total > 0) {
                                "正在同步：${syncStatus.done}/${syncStatus.total} ${syncStatus.currentFile}".trim()
                            } else {
                                syncStatus.phase.ifBlank { "正在扫描…" }
                            }
                            !syncStatus.error.isNullOrBlank() && !hasBlockerAlert -> "上次出错：${syncStatus.error}"
                            syncStatus.lastSyncAt != null -> {
                                val time = Instant.ofEpochMilli(syncStatus.lastSyncAt!!)
                                    .atZone(ZoneId.systemDefault())
                                    .format(syncSettingsTimeFormatter)
                                "最近同步：$time（${syncStatus.lastSummary ?: "已是最新"}）"
                            }
                            else -> if (hasBlockerAlert) null else "尚未同步"
                        }
                    }
                    syncSummaryText?.let { summary ->
                        Text(
                            summary,
                            style = MaterialTheme.typography.bodySmall,
                            color = if (!syncStatus.error.isNullOrBlank() && !hasBlockerAlert) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.testTag("syncStatusText"),
                        )
                    }

                    if (currentPeer != null && !currentPeer.syncEnabled) {
                        SyncAlertBox(
                            text = "你已关闭与「${currentPeer.name}」的照片同步，自动与手动同步均已暂停。",
                            actionLabel = "重新开启",
                            onAction = {
                                scope.launch {
                                    app.settings.setMeshServerSyncEnabled(currentPeer.deviceId, true)
                                    app.refreshSyncSchedule(triggerImmediate = true)
                                }
                            },
                        )
                    } else if (!pcAllowsSync) {
                        SyncAlertBox(
                            text = "电脑端已暂停此手机的同步。请在电脑管理窗口的「同步」页打开「允许同步」。",
                        )
                    } else if (pcFolderIssueText != null) {
                        SyncAlertBox(
                            text = pcFolderIssueText,
                            testTag = "syncPcConfigStatus",
                        )
                    }

                    if (syncStatus.pendingLocalDeletes.isNotEmpty()) {
                        SyncAlertBox(
                            text = "有 ${syncStatus.pendingLocalDeletes.size} 个在电脑端已删除的文件等待从手机删除。",
                            actionLabel = "确认删除",
                            onAction = ::confirmPendingLocalDeletes,
                        )
                    }

                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        val canSyncNow = syncStatus.isRunning || (anyCategoryEnabled && activePeerSyncEnabled && pcAllowsSync)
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
                        if (connState is ConnectionState.Connected) {
                            TextButton(onClick = { configRefreshTick++ }) {
                                Text("刷新状态")
                            }
                        }
                    }
                }
            }

            // Card 2: Folders & Modes
            Surface(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(14.dp),
                tonalElevation = 1.dp,
            ) {
                Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                        Text("同步内容与方式", style = MaterialTheme.typography.titleMedium)
                        Text(
                            "开启需要同步的手机目录，并选择同步方向。已同步的照片在“移到电脑”时免重复上传。",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }

                    SyncCategoryToggleSection(
                        title = "照片（相机相册）",
                        subtitle = "手机 DCIM/Camera 目录",
                        pcConfig = photosCat,
                        connected = connState is ConnectionState.Connected,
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
                        subtitle = "手机 Screenshots 及录屏目录",
                        pcConfig = screenshotsCat,
                        connected = connState is ConnectionState.Connected,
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

                    val needsLocalDelete = (syncPhotos && syncPhotosDirection != SyncDirection.SEND_ONLY) ||
                        (syncScreenshots && syncScreenshotsDirection != SyncDirection.SEND_ONLY)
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
                                    "开启所有文件访问权限后，电脑删除照片时手机可自动同步删除，无需每次确认。",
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
                                "使用移动数据时暂停，避免消耗手机流量",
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

            // Card 4: Multi-PC Target Switch & Per-PC Sync Toggle (only when multiple PCs exist)
            if (meshServers.size > 1) {
                Surface(
                    modifier = Modifier.fillMaxWidth(),
                    shape = RoundedCornerShape(14.dp),
                    tonalElevation = 1.dp,
                ) {
                    Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                        Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text("多台电脑同步控制", style = MaterialTheme.typography.titleMedium)
                            Text(
                                "同网络内的电脑已自动授权，可随时切换当前连接，并为每台电脑单独开关照片同步。",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                        meshSwitchMessage?.let { msg ->
                            Text(msg, color = MaterialTheme.colorScheme.primary, style = MaterialTheme.typography.bodySmall)
                        }
                        meshServers.forEachIndexed { index, peer ->
                            if (index > 0) HorizontalDivider()
                            val isCurrent = peer.fingerprint.equals(connection.config.fingerprint, ignoreCase = true)
                            Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    verticalAlignment = Alignment.CenterVertically,
                                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                                ) {
                                    Column(Modifier.weight(1f)) {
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
                                                SyncStatusPill(text = "当前连接", isWarning = false)
                                            }
                                        }
                                        if (peer.allHosts.isNotEmpty()) {
                                            Text(
                                                peer.allHosts.joinToString("、"),
                                                style = MaterialTheme.typography.bodySmall,
                                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis,
                                            )
                                        }
                                    }
                                    if (!isCurrent) {
                                        OutlinedButton(
                                            enabled = switchingServerId == null,
                                            onClick = {
                                                switchingServerId = peer.deviceId
                                                meshSwitchMessage = "正在切换到 ${peer.name}…"
                                                scope.launch {
                                                    runCatching { app.switchToMeshServer(peer) }
                                                        .onSuccess { meshSwitchMessage = "已切换到 ${peer.name}。" }
                                                        .onFailure { meshSwitchMessage = "切换失败：${it.message}" }
                                                    switchingServerId = null
                                                }
                                            },
                                        ) {
                                            Text(if (switchingServerId == peer.deviceId) "连接中…" else "切换")
                                        }
                                    }
                                }
                                Row(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .toggleable(value = peer.syncEnabled, onValueChange = { enabled ->
                                            scope.launch {
                                                app.settings.setMeshServerSyncEnabled(peer.deviceId, enabled)
                                                if (isCurrent) app.refreshSyncSchedule(triggerImmediate = enabled)
                                            }
                                        }),
                                    verticalAlignment = Alignment.CenterVertically,
                                ) {
                                    Text(
                                        "允许与「${peer.name}」同步照片",
                                        style = MaterialTheme.typography.bodyMedium,
                                        modifier = Modifier.weight(1f),
                                    )
                                    Switch(checked = peer.syncEnabled, onCheckedChange = null)
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun SyncCategoryToggleSection(
    title: String,
    subtitle: String,
    pcConfig: SyncCategoryConfig?,
    connected: Boolean,
    enabled: Boolean,
    direction: SyncDirection,
    switchTestTag: String,
    directionTestTagPrefix: String,
    onToggle: (Boolean) -> Unit,
    onSelectDirection: (SyncDirection) -> Unit,
) {
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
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
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    Text(title, style = MaterialTheme.typography.bodyLarge)
                    if (connected && pcConfig != null) {
                        val (label, warn) = formatPcCategoryBadge(pcConfig)
                        SyncStatusPill(text = label, isWarning = warn)
                    }
                }
                Text(
                    subtitle,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
            Switch(checked = enabled, onCheckedChange = null)
        }
        if (enabled) {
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
    Surface(
        shape = RoundedCornerShape(999.dp),
        color = if (isWarning) MaterialTheme.colorScheme.errorContainer else MaterialTheme.colorScheme.secondaryContainer,
    ) {
        Text(
            text = text,
            style = MaterialTheme.typography.labelSmall,
            color = if (isWarning) MaterialTheme.colorScheme.onErrorContainer else MaterialTheme.colorScheme.onSecondaryContainer,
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

private fun formatPcCategoryBadge(cat: SyncCategoryConfig): Pair<String, Boolean> = when {
    !cat.configured -> "电脑未设目录" to true
    !cat.directoryExists -> "目录不存在" to true
    !cat.markerValid -> "目录标记异常" to true
    else -> "电脑已就绪" to false
}

private fun describePcCategoryIssue(label: String, cat: SyncCategoryConfig?): String? = when {
    cat == null || !cat.configured -> "电脑尚未配置「$label」目录"
    !cat.directoryExists -> "电脑「$label」同步目录不存在"
    !cat.markerValid -> "电脑「$label」目录缺少同步保护标记（.stfolder）"
    else -> null
}
