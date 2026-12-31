package com.tinyfish.jeekphoto.ui

import android.content.Intent
import android.net.Uri
import android.os.StatFs
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.RadioButton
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
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.api.models.SyncConfigResponse
import com.tinyfish.jeekphoto.data.SyncDirection
import com.tinyfish.jeekphoto.data.SyncRunState
import com.tinyfish.jeekphoto.data.canManageMedia
import com.tinyfish.jeekphoto.data.openManageAllFilesSettings
import com.tinyfish.jeekphoto.data.supportsSilentMediaDelete
import com.tinyfish.jeekphoto.net.ConnectionState
import com.tinyfish.jeekphoto.net.LOCAL_NETWORK_PERMISSION
import com.tinyfish.jeekphoto.net.hasLocalNetworkPermission
import com.tinyfish.jeekphoto.net.isLocalNetworkPermissionRequired
import com.tinyfish.jeekphoto.update.AppUpdater
import com.tinyfish.jeekphoto.util.DiagnosticError
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import kotlin.math.roundToInt
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

private val CacheSizes = listOf(512, 1024, 2048, 4096, 8192)
private val settingsTimeFormatter: DateTimeFormatter = DateTimeFormatter.ofPattern("MM-dd HH:mm")

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SettingsScreen(
    onOpenSyncSettings: () -> Unit,
    onOpenOfflineManager: () -> Unit,
    onBack: () -> Unit,
) {
    val app = JeekPhotoApp.instance
    val connection = LocalConnection.current
    val loader = LocalImageLoader.current
    val thumbLoader = LocalThumbLoader.current
    val context = androidx.compose.ui.platform.LocalContext.current
    val state by connection.state.collectAsState()
    val cacheMb by app.settings.cacheSizeMb.collectAsState(initial = 0)
    val syncPhotos by app.settings.syncPhotos.collectAsState(initial = false)
    val syncScreenshots by app.settings.syncScreenshots.collectAsState(initial = false)
    val syncPhotosDirection by app.settings.syncPhotosDirection.collectAsState(initial = SyncDirection.SEND_RECEIVE)
    val syncScreenshotsDirection by app.settings.syncScreenshotsDirection.collectAsState(initial = SyncDirection.SEND_RECEIVE)
    val syncWifiOnly by app.settings.syncWifiOnly.collectAsState(initial = true)
    val meshServers by app.settings.meshServers.collectAsState(initial = emptyList())
    val ignoredLanServers by app.settings.ignoredLanServers.collectAsState(initial = emptyList())
    val lanScanning by app.lanPairing.isScanning.collectAsState()
    val lanScanMessage by app.lanPairing.lastScanMessage.collectAsState()
    val syncStatus by app.photoSync.status.collectAsState()
    var switchingServerId by remember { mutableStateOf<String?>(null) }
    var meshSwitchMessage by remember { mutableStateOf<String?>(null) }
    var meshSwitchError by remember { mutableStateOf<DiagnosticError?>(null) }
    var pcSyncConfig by remember { mutableStateOf<SyncConfigResponse?>(null) }
    val hdrThumbs = LocalHdrThumbs.current
    val scope = rememberCoroutineScope()
    var usedBytes by remember { mutableLongStateOf(0L) }
    var thumbBytes by remember { mutableLongStateOf(0L) }
    var confirmUnpair by remember { mutableStateOf(false) }

    var editingCustom by remember { mutableStateOf(false) }
    var editingHost by remember { mutableStateOf(false) }
    var manageMediaGranted by remember { mutableStateOf(canManageMedia()) }
    var localNetworkGranted by remember { mutableStateOf(hasLocalNetworkPermission(context)) }
    var pendingLanScanAction by remember { mutableStateOf<(() -> Unit)?>(null) }
    val localNetworkLauncher = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        val nowGranted = allowed || hasLocalNetworkPermission(context)
        localNetworkGranted = nowGranted
        val action = pendingLanScanAction
        pendingLanScanAction = null
        if (nowGranted) {
            connection.preferLanIfAvailable()
            action?.invoke()
        }
    }
    fun runWithLocalNetworkPermission(action: () -> Unit) {
        if (hasLocalNetworkPermission(context)) {
            action()
        } else {
            pendingLanScanAction = action
            localNetworkLauncher.launch(LOCAL_NETWORK_PERMISSION)
        }
    }
    LifecycleEventEffect(Lifecycle.Event.ON_RESUME) {
        val granted = canManageMedia()
        if (granted && !manageMediaGranted) {
            app.moveQueue.schedulePendingWork(canSilentDeleteAwaiting = true)
        }
        manageMediaGranted = granted
        val lanGranted = hasLocalNetworkPermission(context)
        if (lanGranted && !localNetworkGranted) {
            connection.preferLanIfAvailable()
        }
        localNetworkGranted = lanGranted
    }

    LaunchedEffect(cacheMb) {
        withContext(Dispatchers.IO) {
            thumbBytes = thumbLoader.diskCache?.size ?: 0
            usedBytes = thumbBytes + (loader.diskCache?.size ?: 0)
        }
    }
    val liveConfigVersion by app.photoSync.liveConfigVersion.collectAsState()
    LaunchedEffect(state is ConnectionState.Connected, connection.config.fingerprint, liveConfigVersion) {
        if (state is ConnectionState.Connected) {
            pcSyncConfig = withContext(Dispatchers.IO) {
                runCatching { connection.sync.getSyncConfig().takeIf { it.isSuccessful }?.body() }.getOrNull()
            }
        } else {
            pcSyncConfig = null
        }
    }

    suspend fun applyCacheSize(sizeMb: Int) {
        app.settings.setCacheSizeMb(sizeMb)
        app.rebuildImageLoader(sizeMb)
    }

    if (editingCustom) {
        CustomCacheSizeDialog(
            currentMb = cacheMb,
            usedBytes = usedBytes,
            onDismiss = { editingCustom = false },
            onConfirm = { sizeMb ->
                editingCustom = false
                scope.launch { applyCacheSize(sizeMb) }
            },
        )
    }

    if (editingHost) {
        ManualHostDialog(
            current = connection.config.manualHost,
            defaultPort = connection.config.hosts.lastOrNull()?.substringAfterLast(':', "") ?: "",
            onDismiss = { editingHost = false },
            onConfirm = { host ->
                editingHost = false
                scope.launch { app.setManualHost(host) }
            },
        )
    }

    val anySyncCategory = syncPhotos || syncScreenshots
    val photosCat = pcSyncConfig?.categories?.firstOrNull { it.category == SyncCategory.PHOTOS }
    val screenshotsCat = pcSyncConfig?.categories?.firstOrNull { it.category == SyncCategory.SCREENSHOTS }
    val pcAllowsPhoneSync = pcSyncConfig?.phoneSyncEnabled ?: true
    val photosPcState = if (syncPhotos && pcSyncConfig != null && pcAllowsPhoneSync) inspectPcCategory(photosCat) else null
    val screenshotsPcState = if (syncScreenshots && pcSyncConfig != null && pcAllowsPhoneSync) inspectPcCategory(screenshotsCat) else null
    val hasReadyCategory = (syncPhotos && photosPcState?.kind == PcCategoryStateKind.READY) ||
        (syncScreenshots && screenshotsPcState?.kind == PcCategoryStateKind.READY)
    val allEnabledBlocked = anySyncCategory && pcSyncConfig != null && pcAllowsPhoneSync && !hasReadyCategory
    val anyEnabledError = photosPcState?.kind == PcCategoryStateKind.ERROR || screenshotsPcState?.kind == PcCategoryStateKind.ERROR
    val anyEnabledUnconfigured = photosPcState?.kind == PcCategoryStateKind.UNCONFIGURED || screenshotsPcState?.kind == PcCategoryStateKind.UNCONFIGURED
    val allEnabledUnconfigured = allEnabledBlocked && !anyEnabledError

    val (syncPillText, syncPillTone) = when {
        syncStatus.isRunning -> "同步中" to SyncPillTone.INFO
        !anySyncCategory -> "未开启" to SyncPillTone.NEUTRAL
        state is ConnectionState.Offline -> "离线" to SyncPillTone.NEUTRAL
        !pcAllowsPhoneSync -> "电脑已关闭" to SyncPillTone.NEUTRAL
        allEnabledUnconfigured -> "未设目录" to SyncPillTone.NEUTRAL
        allEnabledBlocked -> "目录异常" to SyncPillTone.WARNING
        syncStatus.state == SyncRunState.WAITING_WIFI -> "等待 Wi-Fi" to SyncPillTone.NEUTRAL
        syncStatus.state == SyncRunState.ERROR -> "上次出错" to SyncPillTone.WARNING
        anyEnabledError -> "目录异常" to SyncPillTone.WARNING
        anyEnabledUnconfigured -> "部分同步" to SyncPillTone.INFO
        else -> "已开启" to SyncPillTone.SUCCESS
    }
    val syncPillWarning = syncPillTone == SyncPillTone.WARNING

    val syncRowSubtitle = remember(
        syncStatus,
        syncPhotos,
        syncScreenshots,
        syncPhotosDirection,
        syncScreenshotsDirection,
        syncWifiOnly,
        pcAllowsPhoneSync,
        allEnabledBlocked,
        allEnabledUnconfigured,
        anyEnabledError,
        anyEnabledUnconfigured,
    ) {
        when {
            syncStatus.isRunning -> if (syncStatus.total > 0) {
                "正在同步 ${syncStatus.done}/${syncStatus.total}…"
            } else {
                syncStatus.phase.ifBlank { "正在扫描…" }
            }
            !pcAllowsPhoneSync -> "电脑端已关闭手机目录同步 · 点击查看详情"
            !anySyncCategory -> "同步手机「照片」和「截图」到电脑"
            allEnabledUnconfigured -> "电脑未设置此手机的同步目录 · 点击查看详情"
            allEnabledBlocked -> "电脑端同步目录不可用 · 点击查看详情"
            !syncStatus.error.isNullOrBlank() -> "上次出错：${syncStatus.error}"
            anyEnabledError -> "部分电脑端同步目录不可用 · 点击查看详情"
            anyEnabledUnconfigured -> "部分目录未在电脑端设置（将跳过）"
            else -> buildList {
                if (syncPhotos) add("照片（${syncDirectionLabel(syncPhotosDirection)}）")
                if (syncScreenshots) add("截图（${syncDirectionLabel(syncScreenshotsDirection)}）")
                if (syncWifiOnly) add("仅 Wi-Fi")
                syncStatus.lastSyncAt?.let { lastAt ->
                    val time = Instant.ofEpochMilli(lastAt).atZone(ZoneId.systemDefault()).format(settingsTimeFormatter)
                    add("最近 $time")
                }
            }.joinToString(" · ")
        }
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
                        "设置",
                        style = if (compactLandscape) MaterialTheme.typography.titleMedium else androidx.compose.material3.LocalTextStyle.current,
                    )
                },
                navigationIcon = { IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回") } },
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
            // Card 1: Server & Connection
            Surface(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(14.dp),
                tonalElevation = 1.dp,
            ) {
                Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Text("电脑服务器", style = MaterialTheme.typography.titleMedium, modifier = Modifier.weight(1f))
                        val (connBadge, connWarn) = when (val s = state) {
                            is ConnectionState.Connected -> (if (s.isLan) "内网直连" else "外网连接") to false
                            ConnectionState.Connecting -> "连接中" to false
                            is ConnectionState.Offline -> "离线" to true
                        }
                        SyncStatusPill(text = connBadge, isWarning = connWarn)
                    }
                    Text("名称：${connection.config.serverName}", style = MaterialTheme.typography.bodyMedium)
                    when (val s = state) {
                        is ConnectionState.Offline -> {
                            DiagnosticErrorCard(
                                summary = s.reason,
                                details = s.details,
                                summaryTestTag = "connectionText",
                                detailsTestTag = "connectionErrorDetails",
                                copyTestTag = "connectionErrorCopy",
                            )
                        }
                        is ConnectionState.Connected -> {
                            Text(
                                "已连接（${if (s.isLan) "内网" else "外网"}）：${s.host}",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier.testTag("connectionText"),
                            )
                        }
                        ConnectionState.Connecting -> {
                            Text(
                                "正在连接…",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier.testTag("connectionText"),
                            )
                        }
                    }
                    if (!localNetworkGranted && isLocalNetworkPermissionRequired()) {
                        LocalNetworkPermissionCard(
                            onRequestPermission = { localNetworkLauncher.launch(LOCAL_NETWORK_PERMISSION) },
                            onOpenAppSettings = {
                                context.startActivity(
                                    Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:${context.packageName}")),
                                )
                            },
                        )
                    }
                    val advertisedLan = connection.config.lanHosts.ifEmpty {
                        connection.config.hosts.filter { com.tinyfish.jeekphoto.net.isLanHost(it) }
                    }
                    val advertisedPublic = connection.config.publicHost.ifBlank {
                        connection.config.hosts.firstOrNull { !com.tinyfish.jeekphoto.net.isLanHost(it) }.orEmpty()
                    }
                    Text(
                        "内网地址：${if (advertisedLan.isEmpty()) "无" else advertisedLan.joinToString("、")}",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.testTag("lanHostsText"),
                    )
                    Text(
                        "外网地址：${advertisedPublic.ifBlank { "未配置" }}",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.testTag("publicHostText"),
                    )
                    Text(
                        "手动地址：${connection.config.manualHost.ifBlank { "未设置" }}",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.testTag("manualHostText"),
                    )
                    Text(
                        "证书指纹：${connection.config.fingerprint.take(16)}…",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    OutlinedButton(onClick = { editingHost = true }, modifier = Modifier.testTag("manualHostButton")) {
                        Text("设置域名和端口")
                    }

                    val otherServers = meshServers.filterNot { it.fingerprint.equals(connection.config.fingerprint, ignoreCase = true) }
                    if (otherServers.isNotEmpty()) {
                        HorizontalDivider(Modifier.padding(top = 4.dp))
                        Text("可切换的其他电脑", style = MaterialTheme.typography.titleSmall)
                        Text(
                            "同网络内的电脑已自动共享授权，点击即可免扫码切换。",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        meshSwitchMessage?.let { msg ->
                            Text(msg, color = MaterialTheme.colorScheme.primary, style = MaterialTheme.typography.bodySmall)
                        }
                        meshSwitchError?.let { err ->
                            DiagnosticErrorCard(
                                summary = "切换失败：${err.summary}",
                                details = err.details,
                            )
                        }
                        otherServers.forEach { peer ->
                            Row(
                                modifier = Modifier.fillMaxWidth().padding(vertical = 2.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                            ) {
                                Column(Modifier.weight(1f)) {
                                    Text(peer.name, style = MaterialTheme.typography.bodyMedium)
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
                                OutlinedButton(
                                    enabled = switchingServerId == null,
                                    onClick = {
                                        switchingServerId = peer.deviceId
                                        meshSwitchMessage = "正在切换到 ${peer.name}…"
                                        meshSwitchError = null
                                        scope.launch {
                                            runCatching { app.switchToMeshServer(peer) }
                                                .onSuccess {
                                                    meshSwitchMessage = "已切换到 ${peer.name}。"
                                                    meshSwitchError = null
                                                }
                                                .onFailure {
                                                    meshSwitchMessage = null
                                                    meshSwitchError = ErrorDiagnostics.format(
                                                        operation = "切换目标电脑",
                                                        error = it,
                                                        targetName = peer.name,
                                                        network = connection.currentNetworkDescription(),
                                                    )
                                                }
                                            switchingServerId = null
                                        }
                                    },
                                ) {
                                    Text(if (switchingServerId == peer.deviceId) "连接中…" else "切换")
                                }
                            }
                        }
                    }
                }
            }

            // Card 1.5: LAN Discovery & Re-prompt Ignored Servers
            Surface(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(14.dp),
                tonalElevation = 1.dp,
            ) {
                Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text("局域网自动发现", style = MaterialTheme.typography.titleMedium)
                    Text(
                        if (ignoredLanServers.isEmpty()) {
                            "已配对时回前台不再自动搜索局域网，可点击下方按钮手动扫描其他未配对电脑。"
                        } else {
                            val names = ignoredLanServers.mapNotNull { it.name.takeIf(String::isNotBlank) }.distinct()
                            val summary = if (names.isEmpty()) "" else "（${names.joinToString("、")}）"
                            "已忽略 ${ignoredLanServers.size} 台局域网电脑$summary，不再弹出连接询问。"
                        },
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.testTag("ignoredLanServersText"),
                    )
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        if (ignoredLanServers.isNotEmpty()) {
                            Button(
                                enabled = !lanScanning,
                                onClick = { runWithLocalNetworkPermission { app.lanPairing.resetIgnoredAndRescan() } },
                                modifier = Modifier.testTag("resetIgnoredLanServersButton"),
                            ) {
                                Text(if (lanScanning) "正在搜索…" else "重新发起询问")
                            }
                        }
                        OutlinedButton(
                            enabled = !lanScanning,
                            onClick = { runWithLocalNetworkPermission { app.lanPairing.scanManually() } },
                            modifier = Modifier.testTag("scanLanServersButton"),
                        ) {
                            Text(if (lanScanning) "正在扫描…" else "扫描局域网电脑")
                        }
                    }
                    if (!lanScanMessage.isNullOrBlank()) {
                        Text(
                            lanScanMessage!!,
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.testTag("lanScanMessageText"),
                        )
                    }
                }
            }

            // Card 2: Sync & Offline (Clean entry points to dedicated screens)
            Surface(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(14.dp),
                tonalElevation = 1.dp,
            ) {
                Column(Modifier.fillMaxWidth()) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable(onClick = onOpenSyncSettings)
                            .padding(horizontal = 16.dp, vertical = 14.dp)
                            .testTag("openSyncSettingsRow"),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(10.dp),
                    ) {
                        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(3.dp)) {
                            Row(
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                            ) {
                                Text("照片同步", style = MaterialTheme.typography.titleMedium)
                                SyncStatusPill(text = syncPillText, tone = syncPillTone)
                            }
                            Text(
                                syncRowSubtitle,
                                style = MaterialTheme.typography.bodySmall,
                                color = if (syncPillWarning) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = if (syncPillWarning) 4 else 2,
                                overflow = TextOverflow.Ellipsis,
                            )
                        }
                        Icon(
                            Icons.AutoMirrored.Filled.KeyboardArrowRight,
                            contentDescription = "进入照片同步设置",
                            tint = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }

                    HorizontalDivider(Modifier.padding(horizontal = 16.dp))

                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable(onClick = onOpenOfflineManager)
                            .padding(horizontal = 16.dp, vertical = 14.dp)
                            .testTag("offlineManagerButton"),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(10.dp),
                    ) {
                        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(3.dp)) {
                            Text("离线内容", style = MaterialTheme.typography.titleMedium)
                            Text(
                                "管理下载到手机本地的相册与照片",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                        Icon(
                            Icons.AutoMirrored.Filled.KeyboardArrowRight,
                            contentDescription = "管理离线内容",
                            tint = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                }
            }

            // Card 3: Local Photos Permission
            if (supportsSilentMediaDelete()) {
                Surface(
                    modifier = Modifier.fillMaxWidth(),
                    shape = RoundedCornerShape(14.dp),
                    tonalElevation = 1.dp,
                ) {
                    Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            Text("手机本地照片", style = MaterialTheme.typography.titleMedium, modifier = Modifier.weight(1f))
                            SyncStatusPill(text = if (manageMediaGranted) "已开启" else "未开启", isWarning = false)
                        }
                        Text(
                            if (manageMediaGranted) "已授予所有文件访问权限：整理移动或同步删除时可自动删除手机原图，不再弹出系统确认。"
                            else "授予所有文件访问权限后，整理移动或同步删除时可自动删除手机原图，不再每次弹出系统确认。",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.testTag("manageMediaStatus"),
                        )
                        OutlinedButton(
                            onClick = { openManageAllFilesSettings(context) },
                            modifier = Modifier.testTag("manageMediaButton"),
                        ) { Text(if (manageMediaGranted) "管理文件访问权限" else "开启免弹窗删除权限") }
                    }
                }
            }

            // Card 4: Cache & Display
            Surface(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(14.dp),
                tonalElevation = 1.dp,
            ) {
                Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text("自动缓存", style = MaterialTheme.typography.titleMedium)
                    Text(
                        "看过的缩略图、大图和原图保存在手机上，超过上限时先删最久没看的。缩略图优先保留，不会被大图挤掉。",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    Text(
                        "已用：缩略图 ${thumbBytes / 1024 / 1024} MB，大图和原图 ${(usedBytes - thumbBytes) / 1024 / 1024} MB",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.testTag("cacheUsage"),
                    )
                    CacheSizes.forEach { size ->
                        Row(
                            Modifier.fillMaxWidth().selectable(selected = cacheMb == size, onClick = { scope.launch { applyCacheSize(size) } }),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            RadioButton(selected = cacheMb == size, onClick = null)
                            Text(formatCacheSize(size), Modifier.padding(start = 8.dp))
                        }
                    }
                    val custom = cacheMb > 0 && cacheMb !in CacheSizes
                    Row(
                        Modifier.fillMaxWidth().selectable(selected = custom, onClick = { editingCustom = true }).testTag("customCacheSize"),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        RadioButton(selected = custom, onClick = null)
                        Text(if (custom) "自定义：${formatCacheSize(cacheMb)}" else "自定义…", Modifier.padding(start = 8.dp))
                    }
                    OutlinedButton(onClick = {
                        scope.launch {
                            withContext(Dispatchers.IO) {
                                loader.diskCache?.clear()
                                thumbLoader.diskCache?.clear()
                            }
                            loader.memoryCache?.clear()
                            usedBytes = 0
                            thumbBytes = 0
                        }
                    }) { Text("清空自动缓存") }

                    HorizontalDivider(Modifier.padding(vertical = 4.dp))
                    Text("HDR 显示", style = MaterialTheme.typography.titleMedium)
                    Row(
                        Modifier.fillMaxWidth().toggleable(value = hdrThumbs, onValueChange = { scope.launch { app.settings.setHdrThumbnails(it) } })
                            .testTag("hdrThumbsSwitch"),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text("缩略图显示 HDR", Modifier.weight(1f))
                        Switch(checked = hdrThumbs, onCheckedChange = null)
                    }
                    Text(
                        "HDR 照片在网格里也显示 HDR，打开时不会再“亮一下”。开启后更耗电，部分手机会压暗其他内容；查看大图始终支持 HDR。",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }
            }

            // Card 5: Version & Pairing
            Surface(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(14.dp),
                tonalElevation = 1.dp,
            ) {
                Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text("版本与配对", style = MaterialTheme.typography.titleMedium)
                    Text(
                        "当前版本 v${AppUpdater.currentVersion}；启动时自动检查已配对电脑上的最新版本。",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    Text(
                        "设备编号：${connection.config.deviceId}",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        OutlinedButton(
                            onClick = { scope.launch { AppUpdater.check(context, connection, manual = true) } },
                            modifier = Modifier.testTag("checkUpdateButton"),
                        ) { Text("检查更新") }
                        OutlinedButton(
                            onClick = { confirmUnpair = true },
                            modifier = Modifier.testTag("unpairButton"),
                        ) { Text("取消配对") }
                    }
                }
            }
        }
    }

    if (confirmUnpair) {
        AlertDialog(
            onDismissRequest = { confirmUnpair = false },
            title = { Text("取消配对") },
            text = { Text("取消后需要重新扫码才能访问照片，手机上的缓存也会清空。") },
            confirmButton = {
                TextButton(onClick = {
                    confirmUnpair = false
                    scope.launch { app.unpair() }
                }) { Text("取消配对") }
            },
            dismissButton = { TextButton(onClick = { confirmUnpair = false }) { Text("返回") } },
        )
    }
}

private fun formatCacheSize(sizeMb: Int): String = when {
    sizeMb < 1024 -> "$sizeMb MB"
    sizeMb % 1024 == 0 -> "${sizeMb / 1024} GB"
    else -> "%.1f GB".format(sizeMb / 1024.0)
}

/** Any cache limit in GB, from 0.1 GB up to what the phone's storage can hold. */
@Composable
private fun CustomCacheSizeDialog(currentMb: Int, usedBytes: Long, onDismiss: () -> Unit, onConfirm: (Int) -> Unit) {
    val freeBytes = remember { StatFs(JeekPhotoApp.instance.cacheDir.path).availableBytes }
    val maxMb = ((freeBytes + usedBytes) / 1024 / 1024).toInt().coerceAtLeast(MinCustomMb)
    var text by remember { mutableStateOf(if (currentMb > 0) "%.1f".format(currentMb / 1024.0).removeSuffix(".0") else "") }
    val sizeMb = text.trim().replace('，', '.').toDoubleOrNull()?.let { (it * 1024).roundToInt() }
    val error = when {
        sizeMb == null -> "请输入数字"
        sizeMb < MinCustomMb -> "至少 0.1 GB"
        sizeMb > maxMb -> "手机最多还能用 ${formatCacheSize(maxMb)}"
        else -> null
    }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("自定义缓存上限") },
        text = {
            Column {
                OutlinedTextField(
                    value = text,
                    onValueChange = { text = it },
                    singleLine = true,
                    suffix = { Text("GB") },
                    isError = text.isNotBlank() && error != null,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal),
                    modifier = Modifier.testTag("customCacheField"),
                )
                Text(
                    if (text.isNotBlank() && error != null) error else "手机剩余空间 ${formatCacheSize((freeBytes / 1024 / 1024).toInt())}",
                    style = MaterialTheme.typography.bodySmall,
                    color = if (text.isNotBlank() && error != null) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant,
                    modifier = Modifier.padding(top = 8.dp),
                )
            }
        },
        confirmButton = {
            TextButton(onClick = { sizeMb?.let(onConfirm) }, enabled = error == null) { Text("确定") }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text("取消") } },
    )
}

private const val MinCustomMb = 100

/**
 * The server's address from outside, e.g. a DDNS name and the router's public port, for when
 * the paired addresses do not work (the domain was set up after pairing, or the port changed).
 */
@Composable
private fun ManualHostDialog(current: String, defaultPort: String, onDismiss: () -> Unit, onConfirm: (String) -> Unit) {
    val (initialHost, initialPort) = remember(current, defaultPort) {
        val trimmed = current.trim()
        when {
            trimmed.isEmpty() -> "" to defaultPort
            trimmed.startsWith("[") -> {
                val close = trimmed.indexOf(']')
                if (close > 1) {
                    val h = trimmed.substring(1, close)
                    val rest = trimmed.substring(close + 1)
                    val p = if (rest.startsWith(":")) rest.drop(1) else defaultPort
                    h to p
                } else {
                    trimmed to defaultPort
                }
            }
            trimmed.count { it == ':' } == 1 -> trimmed.substringBefore(':') to trimmed.substringAfter(':')
            else -> trimmed to defaultPort
        }
    }
    var host by remember { mutableStateOf(initialHost) }
    var port by remember { mutableStateOf(initialPort) }
    // Supports "name:port", "[ipv6]:port", "[ipv6]", bare IPv6, or hostname/IPv4 + separate port field.
    val trimmedHost = host.trim()
    val bracketedWithPort = trimmedHost.startsWith("[") && trimmedHost.contains("]:")
    val singleColonPort = !trimmedHost.startsWith("[") && trimmedHost.count { it == ':' } == 1
    val hostHasPort = bracketedWithPort || singleColonPort
    val hostPart = when {
        bracketedWithPort -> trimmedHost.substring(1, trimmedHost.indexOf("]:"))
        trimmedHost.startsWith("[") && trimmedHost.endsWith("]") && trimmedHost.length > 2 ->
            trimmedHost.substring(1, trimmedHost.length - 1)
        singleColonPort -> trimmedHost.substringBefore(':')
        else -> trimmedHost
    }
    val portText = when {
        bracketedWithPort -> trimmedHost.substringAfter("]:")
        singleColonPort -> trimmedHost.substringAfter(':')
        else -> port.trim()
    }
    val isIpv6 = hostPart.contains(':')
    val portNumber = portText.toIntOrNull()
    val error = when {
        hostPart.isEmpty() -> null
        isIpv6 && !isValidIpv6Literal(hostPart) -> "请输入有效的 IPv6 地址"
        !isIpv6 && !Regex("^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$").matches(hostPart) -> "域名或 IP 只能包含字母、数字、点和横线"
        portNumber == null || portNumber !in 1..65535 -> "端口是 1～65535 的数字"
        else -> null
    }
    val formattedTarget = when {
        hostPart.isEmpty() -> ""
        isIpv6 -> "[${hostPart.lowercase()}]:$portNumber"
        else -> "${hostPart.lowercase()}:$portNumber"
    }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("设置域名和端口") },
        text = {
            Column {
                Text(
                    "在外面通过这个地址连接电脑，例如动态域名和路由器映射的外网端口（支持 IPv6）。会和配对时的地址一起尝试，哪个先连上用哪个。留空则删除。",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                OutlinedTextField(
                    value = host,
                    onValueChange = { host = it },
                    label = { Text("域名或 IP") },
                    singleLine = true,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri),
                    modifier = Modifier.fillMaxWidth().padding(top = 8.dp).testTag("manualHostField"),
                )
                OutlinedTextField(
                    value = port,
                    onValueChange = { port = it },
                    label = { Text("端口") },
                    singleLine = true,
                    enabled = !hostHasPort,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                    modifier = Modifier.fillMaxWidth().padding(top = 8.dp).testTag("manualPortField"),
                )
                Text(
                    when {
                        error != null -> error
                        hostPart.isEmpty() -> "将删除手动地址"
                        else -> "将连接 $formattedTarget"
                    },
                    style = MaterialTheme.typography.bodySmall,
                    color = if (error != null) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant,
                    modifier = Modifier.padding(top = 8.dp),
                )
            }
        },
        confirmButton = {
            TextButton(
                onClick = { onConfirm(formattedTarget) },
                enabled = error == null,
            ) { Text("确定") }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text("取消") } },
    )
}

private fun isValidIpv6Literal(host: String): Boolean {
    if (host.length < 2 || host.length > 45) return false
    if (!Regex("^[0-9A-Fa-f:.]+$").matches(host)) return false
    if (host.contains(":::")) return false
    val doubleColonCount = Regex("::").findAll(host).count()
    if (doubleColonCount > 1) return false
    val parts = host.split(':')
    if (doubleColonCount == 0 && parts.size != 8) return false
    if (doubleColonCount == 1 && parts.size > 8) return false
    return parts.all { part ->
        part.isEmpty() ||
            Regex("^[0-9A-Fa-f]{1,4}$").matches(part) ||
            Regex("^((25[0-5]|2[0-4]\\d|1\\d\\d|[1-9]?\\d)\\.){3}(25[0-5]|2[0-4]\\d|1\\d\\d|[1-9]?\\d)$").matches(part)
    }
}

@Composable
internal fun LocalNetworkPermissionCard(
    onRequestPermission: () -> Unit,
    onOpenAppSettings: () -> Unit,
) {
    Surface(
        modifier = Modifier.fillMaxWidth().padding(vertical = 4.dp).testTag("localNetworkPermissionCard"),
        shape = RoundedCornerShape(12.dp),
        color = MaterialTheme.colorScheme.errorContainer,
    ) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text(
                "需要“本地网络”权限",
                style = MaterialTheme.typography.titleSmall,
                color = MaterialTheme.colorScheme.onErrorContainer,
            )
            Text(
                "Android 17 默认拦截局域网直连，未授权时只能回退外网。授予权限后即可自动切回内网高速直连。",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onErrorContainer,
            )
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Button(onClick = onRequestPermission) {
                    Text("授予权限")
                }
                OutlinedButton(onClick = onOpenAppSettings) {
                    Text("应用设置")
                }
            }
        }
    }
}
