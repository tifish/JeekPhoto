package com.tinyfish.jeekphoto.ui

import android.Manifest
import android.app.Activity
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.IntentSender
import android.net.Uri
import android.net.wifi.WifiManager
import android.os.Build
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CheckCircleOutline
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.DeleteOutline
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Sync
import androidx.compose.material.icons.filled.Wifi
import androidx.compose.material.icons.filled.WifiOff
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Checkbox
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.InputChip
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.data.SyncDirection
import com.tinyfish.jeekphoto.data.SyncNetworkBlock
import com.tinyfish.jeekphoto.data.SyncRunState
import com.tinyfish.jeekphoto.data.SyncUiStatus
import com.tinyfish.jeekphoto.data.WifiCandidate
import com.tinyfish.jeekphoto.data.WifiSyncHelper
import com.tinyfish.jeekphoto.data.canManageMedia
import com.tinyfish.jeekphoto.data.deleteLocalPhotos
import com.tinyfish.jeekphoto.data.isWifiSsidExcluded
import com.tinyfish.jeekphoto.data.normalizeWifiSsid
import com.tinyfish.jeekphoto.data.openManageAllFilesSettings
import com.tinyfish.jeekphoto.data.supportsSilentMediaDelete
import com.tinyfish.jeekphoto.net.ServerConnection
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.launch

private val syncTimeFormatter: DateTimeFormatter = DateTimeFormatter.ofPattern("MM-dd HH:mm")

private data class SyncBannerModel(
    val icon: ImageVector,
    val title: String,
    val subtitle: String?,
    val progress: Float?, // null = none, < 0 = indeterminate, 0..1 = determinate
    val container: Color,
    val content: Color,
)

/**
 * Compact progress and status banner shown on the main screen while syncing photos/screenshots,
 * waiting for Wi-Fi, awaiting local deletion confirmation, or reporting completion/errors.
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SyncProgressBanner(
    connection: ServerConnection?,
    modifier: Modifier = Modifier,
    onOpenSyncSettings: (() -> Unit)? = null,
) {
    if (connection == null) return
    val app = JeekPhotoApp.instance
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val status by app.photoSync.status.collectAsState()
    val syncPhotos by app.settings.syncPhotos.collectAsState(initial = false)
    val syncScreenshots by app.settings.syncScreenshots.collectAsState(initial = false)
    val syncPhotosDirection by app.settings.syncPhotosDirection.collectAsState(initial = SyncDirection.SEND_RECEIVE)
    val syncScreenshotsDirection by app.settings.syncScreenshotsDirection.collectAsState(initial = SyncDirection.SEND_RECEIVE)
    val syncWifiOnly by app.settings.syncWifiOnly.collectAsState(initial = true)
    val excludedWifis by app.settings.syncExcludedWifis.collectAsState(initial = emptyList())
    val knownWifis by app.settings.knownWifiSsids.collectAsState(initial = emptyList())
    var showDetailSheet by remember { mutableStateOf(false) }
    var showMeteredConfirm by remember { mutableStateOf(false) }
    var meteredBlockedSsid by remember { mutableStateOf<String?>(null) }
    var showExcludedWifis by remember { mutableStateOf(false) }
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
        val targets = status.pendingLocalDeletes.mapTo(HashSet()) { Uri.parse(it.uri) }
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

    fun startSyncRequested() {
        if (!syncPhotos && !syncScreenshots) {
            Toast.makeText(context, "请先开启要同步的目录（照片或截图）", Toast.LENGTH_SHORT).show()
            return
        }
        when (val block = app.syncNetworkBlock(wifiOnly = syncWifiOnly, allowMeteredOnce = false, excludedWifiSsids = excludedWifis)) {
            SyncNetworkBlock.None -> app.scheduleSyncIfEnabled(manual = true, allowMeteredOnce = false)
            SyncNetworkBlock.WaitingWifi -> {
                meteredBlockedSsid = null
                showMeteredConfirm = true
            }
            is SyncNetworkBlock.ExcludedWifi -> {
                meteredBlockedSsid = block.ssid
                showMeteredConfirm = true
            }
        }
    }

    if (showMeteredConfirm) {
        SyncMeteredConfirmDialog(
            blockedWifiSsid = meteredBlockedSsid,
            onDismiss = { showMeteredConfirm = false },
            onSyncOnce = {
                showMeteredConfirm = false
                app.scheduleSyncIfEnabled(manual = true, allowMeteredOnce = true)
            },
            onWaitWifi = {
                val blocked = meteredBlockedSsid
                showMeteredConfirm = false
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

    if (showDetailSheet) {
        ModalBottomSheet(onDismissRequest = { showDetailSheet = false }) {
            SyncDetailSheetContent(
                serverName = connection.config.serverName,
                status = status,
                syncPhotos = syncPhotos,
                syncScreenshots = syncScreenshots,
                syncPhotosDirection = syncPhotosDirection,
                syncScreenshotsDirection = syncScreenshotsDirection,
                syncWifiOnly = syncWifiOnly,
                excludedWifis = excludedWifis,
                onTogglePhotos = { enabled ->
                    scope.launch {
                        app.settings.setSyncPhotos(enabled)
                        app.refreshSyncSchedule(triggerImmediate = enabled)
                    }
                },
                onToggleScreenshots = { enabled ->
                    scope.launch {
                        app.settings.setSyncScreenshots(enabled)
                        app.refreshSyncSchedule(triggerImmediate = enabled)
                    }
                },
                onChangePhotosDirection = { dir ->
                    scope.launch {
                        app.settings.setSyncPhotosDirection(dir)
                        app.refreshSyncSchedule(triggerImmediate = syncPhotos)
                    }
                },
                onChangeScreenshotsDirection = { dir ->
                    scope.launch {
                        app.settings.setSyncScreenshotsDirection(dir)
                        app.refreshSyncSchedule(triggerImmediate = syncScreenshots)
                    }
                },
                onToggleWifiOnly = { wifiOnly ->
                    scope.launch {
                        app.settings.setSyncWifiOnly(wifiOnly)
                        app.refreshSyncSchedule(triggerImmediate = false)
                    }
                },
                onManageExcludedWifis = { showExcludedWifis = true },
                onSyncNow = { startSyncRequested() },
                onCancelSync = { app.photoSync.requestCancel() },
                onConfirmDeletes = { confirmPendingLocalDeletes() },
                onOpenFullSettings = onOpenSyncSettings?.let { open ->
                    {
                        showDetailSheet = false
                        open()
                    }
                },
            )
        }
    }

    val liveModel = if (status.hasBanner) buildBannerModel(status) else null
    var lastModel by remember { mutableStateOf<SyncBannerModel?>(null) }
    var lastStatus by remember { mutableStateOf(status) }
    if (liveModel != null) {
        lastModel = liveModel
        lastStatus = status
    }

    val visible = status.hasBanner && liveModel != null
    val canOfferSilentDelete = supportsSilentMediaDelete() && !canManageMedia()

    AnimatedVisibility(
        visible = visible,
        enter = fadeIn() + expandVertically(),
        exit = fadeOut() + shrinkVertically(),
    ) {
        val model = liveModel ?: lastModel ?: return@AnimatedVisibility
        val shownStatus = if (visible) status else lastStatus
        Surface(
            color = model.container,
            shape = MaterialTheme.shapes.small,
            modifier = modifier
                .fillMaxWidth()
                .padding(horizontal = 12.dp, vertical = 4.dp)
                .clickable { showDetailSheet = true }
                .testTag("syncProgressBanner"),
        ) {
            Column(Modifier.fillMaxWidth().padding(start = 12.dp, end = 6.dp, top = 8.dp, bottom = 8.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    Icon(model.icon, contentDescription = null, tint = model.content, modifier = Modifier.size(18.dp))
                    Column(Modifier.weight(1f)) {
                        Text(
                            model.title,
                            style = MaterialTheme.typography.bodySmall,
                            color = model.content,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.testTag("syncBannerTitle"),
                        )
                        model.subtitle?.let { sub ->
                            Text(
                                sub,
                                style = MaterialTheme.typography.labelSmall,
                                color = model.content.copy(alpha = 0.85f),
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.testTag("syncBannerSubtitle"),
                            )
                        }
                    }
                    when {
                        shownStatus.isRunning -> {
                            IconButton(
                                onClick = { app.photoSync.requestCancel() },
                                modifier = Modifier.size(32.dp).testTag("cancelSyncButton"),
                            ) {
                                Icon(Icons.Default.Close, contentDescription = "停止同步", tint = model.content, modifier = Modifier.size(16.dp))
                            }
                        }
                        shownStatus.pendingLocalDeletes.isNotEmpty() -> {
                            if (canOfferSilentDelete) {
                                TextButton(
                                    onClick = { openManageAllFilesSettings(context) },
                                    modifier = Modifier.testTag("syncBannerGrantSilentDelete"),
                                ) { Text("去开启") }
                            }
                            TextButton(
                                onClick = { confirmPendingLocalDeletes() },
                                modifier = Modifier.testTag("syncBannerConfirmDelete"),
                            ) { Text("确认删除") }
                        }
                        shownStatus.state == SyncRunState.WAITING_WIFI -> {
                            TextButton(
                                onClick = {
                                    meteredBlockedSsid = shownStatus.blockedWifiSsid
                                    showMeteredConfirm = true
                                },
                                modifier = Modifier.testTag("syncBannerStartNow"),
                            ) { Text("立即同步") }
                            IconButton(
                                onClick = { app.photoSync.dismissBanner() },
                                modifier = Modifier.size(32.dp).testTag("dismissSyncBanner"),
                            ) {
                                Icon(Icons.Default.Close, contentDescription = "关闭", tint = model.content, modifier = Modifier.size(16.dp))
                            }
                        }
                        shownStatus.state == SyncRunState.ERROR -> {
                            TextButton(
                                onClick = { startSyncRequested() },
                                modifier = Modifier.testTag("syncBannerRetry"),
                            ) { Text("重试") }
                            IconButton(
                                onClick = { app.photoSync.dismissBanner() },
                                modifier = Modifier.size(32.dp).testTag("dismissSyncBanner"),
                            ) {
                                Icon(Icons.Default.Close, contentDescription = "关闭", tint = model.content, modifier = Modifier.size(16.dp))
                            }
                        }
                        // Completion notice auto-dismisses after a short delay; no manual close button needed.
                        else -> Unit
                    }
                }
                if (model.progress != null) {
                    if (model.progress < 0f) {
                        LinearProgressIndicator(
                            modifier = Modifier.fillMaxWidth().padding(top = 6.dp),
                            color = model.content,
                        )
                    } else {
                        LinearProgressIndicator(
                            progress = { model.progress.coerceIn(0f, 1f) },
                            modifier = Modifier.fillMaxWidth().padding(top = 6.dp),
                            color = model.content,
                        )
                    }
                }
            }
        }
    }
}

@Composable
private fun buildBannerModel(status: SyncUiStatus): SyncBannerModel? {
    val catLabel = when (status.activeCategory) {
        SyncCategory.PHOTOS -> "照片"
        SyncCategory.SCREENSHOTS -> "截图"
        null -> "照片"
    }
    return when {
        status.state == SyncRunState.SCANNING -> SyncBannerModel(
            icon = Icons.Default.Sync,
            title = status.phase.ifBlank { "正在扫描手机与电脑照片…" },
            subtitle = "正在比对文件大小与修改时间",
            progress = -1f,
            container = MaterialTheme.colorScheme.primaryContainer,
            content = MaterialTheme.colorScheme.onPrimaryContainer,
        )
        status.state == SyncRunState.SYNCING -> {
            val counts = buildList {
                if (status.uploaded > 0) add("上传 ${status.uploaded}")
                if (status.downloaded > 0) add("下载 ${status.downloaded}")
                if (status.deletedRemote + status.deletedLocal > 0) add("删除 ${status.deletedRemote + status.deletedLocal}")
            }.joinToString(" · ")
            val subtitle = listOfNotNull(
                status.phase.takeIf { it.isNotBlank() },
                status.currentFile.takeIf { it.isNotBlank() },
                counts.takeIf { it.isNotBlank() },
            ).joinToString(" · ").ifBlank { null }
            SyncBannerModel(
                icon = Icons.Default.Sync,
                title = if (status.total > 0) "正在同步$catLabel（${status.done}/${status.total}）" else "正在同步$catLabel…",
                subtitle = subtitle,
                progress = if (status.total > 0) status.done.toFloat() / status.total else -1f,
                container = MaterialTheme.colorScheme.primaryContainer,
                content = MaterialTheme.colorScheme.onPrimaryContainer,
            )
        }
        status.pendingLocalDeletes.isNotEmpty() -> SyncBannerModel(
            icon = Icons.Default.DeleteOutline,
            title = "有 ${status.pendingLocalDeletes.size} 个已在电脑删除的文件待从手机删除",
            subtitle = "点击确认删除，或开启所有文件访问权限自动同步删除",
            progress = null,
            container = MaterialTheme.colorScheme.tertiaryContainer,
            content = MaterialTheme.colorScheme.onTertiaryContainer,
        )
        status.state == SyncRunState.WAITING_WIFI -> {
            val blocked = status.blockedWifiSsid
            if (!blocked.isNullOrBlank()) {
                SyncBannerModel(
                    icon = Icons.Default.WifiOff,
                    title = "当前 Wi-Fi「$blocked」已设为不同步",
                    subtitle = "切换到其他允许的 Wi-Fi 后自动继续",
                    progress = null,
                    container = MaterialTheme.colorScheme.secondaryContainer,
                    content = MaterialTheme.colorScheme.onSecondaryContainer,
                )
            } else {
                SyncBannerModel(
                    icon = Icons.Default.Wifi,
                    title = "照片同步等待 Wi-Fi",
                    subtitle = "已设为仅在 Wi-Fi 下同步，连上 Wi-Fi 后自动继续",
                    progress = null,
                    container = MaterialTheme.colorScheme.secondaryContainer,
                    content = MaterialTheme.colorScheme.onSecondaryContainer,
                )
            }
        }
        status.state == SyncRunState.ERROR -> SyncBannerModel(
            icon = Icons.Default.ErrorOutline,
            title = "照片同步出错",
            subtitle = status.error ?: "请检查网络或电脑同步目录",
            progress = null,
            container = MaterialTheme.colorScheme.errorContainer,
            content = MaterialTheme.colorScheme.onErrorContainer,
        )
        status.showCompletionBanner -> SyncBannerModel(
            icon = Icons.Default.CheckCircleOutline,
            title = "照片同步完成",
            subtitle = status.lastSummary ?: "已是最新",
            progress = null,
            container = MaterialTheme.colorScheme.secondaryContainer,
            content = MaterialTheme.colorScheme.onSecondaryContainer,
        )
        else -> null
    }
}

internal fun syncDirectionLabel(direction: SyncDirection): String = when (direction) {
    SyncDirection.SEND_RECEIVE -> "双向同步"
    SyncDirection.SEND_ONLY -> "仅上传备份"
    SyncDirection.RECEIVE_ONLY -> "仅下载到手机"
}

internal fun syncDirectionDescription(direction: SyncDirection): String = when (direction) {
    SyncDirection.SEND_RECEIVE -> "手机和电脑的新增与删除会互相保持一致。"
    SyncDirection.SEND_ONLY -> "仅将手机新增文件备份到电脑；在电脑删除不会删手机原图。"
    SyncDirection.RECEIVE_ONLY -> "仅将电脑同步目录中的文件下载到手机，不上传手机文件。"
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun SyncDirectionChips(
    direction: SyncDirection,
    onSelect: (SyncDirection) -> Unit,
    testTagPrefix: String,
    showDescription: Boolean = true,
) {
    Column(
        modifier = Modifier.fillMaxWidth().padding(bottom = 4.dp),
        verticalArrangement = Arrangement.spacedBy(4.dp),
    ) {
        FlowRow(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
            verticalArrangement = Arrangement.spacedBy(4.dp),
        ) {
            val options = listOf(
                SyncDirection.SEND_RECEIVE,
                SyncDirection.SEND_ONLY,
                SyncDirection.RECEIVE_ONLY,
            )
            for (mode in options) {
                FilterChip(
                    selected = direction == mode,
                    onClick = { onSelect(mode) },
                    label = { Text(syncDirectionLabel(mode), style = MaterialTheme.typography.labelMedium) },
                    modifier = Modifier.testTag("${testTagPrefix}_${mode.name}"),
                )
            }
        }
        if (showDescription) {
            Text(
                syncDirectionDescription(direction),
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
    }
}

@Composable
private fun SyncDetailSheetContent(
    serverName: String,
    status: SyncUiStatus,
    syncPhotos: Boolean,
    syncScreenshots: Boolean,
    syncPhotosDirection: SyncDirection,
    syncScreenshotsDirection: SyncDirection,
    syncWifiOnly: Boolean,
    excludedWifis: List<String>,
    onTogglePhotos: (Boolean) -> Unit,
    onToggleScreenshots: (Boolean) -> Unit,
    onChangePhotosDirection: (SyncDirection) -> Unit,
    onChangeScreenshotsDirection: (SyncDirection) -> Unit,
    onToggleWifiOnly: (Boolean) -> Unit,
    onManageExcludedWifis: () -> Unit,
    onSyncNow: () -> Unit,
    onCancelSync: () -> Unit,
    onConfirmDeletes: () -> Unit,
    onOpenFullSettings: (() -> Unit)?,
) {
    Column(
        modifier = Modifier.fillMaxWidth().padding(start = 20.dp, end = 20.dp, bottom = 28.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(Modifier.weight(1f)) {
                Text("照片同步", style = MaterialTheme.typography.titleMedium)
                Text(
                    "目标电脑：$serverName",
                    style = MaterialTheme.typography.labelMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
            if (onOpenFullSettings != null) {
                TextButton(
                    onClick = onOpenFullSettings,
                    modifier = Modifier.testTag("sheetOpenSyncSettings"),
                ) { Text("完整设置") }
            }
        }
        Text(
            buildString {
                if (status.isRunning) {
                    append(if (status.total > 0) "正在同步：${status.done}/${status.total}" else status.phase.ifBlank { "正在扫描…" })
                    if (status.currentFile.isNotBlank()) append(" · ${status.currentFile}")
                } else if (!status.error.isNullOrBlank()) {
                    append("上次出错：${status.error}")
                } else if (status.lastSyncAt != null) {
                    val time = Instant.ofEpochMilli(status.lastSyncAt).atZone(ZoneId.systemDefault()).format(syncTimeFormatter)
                    append("最近同步：$time（${status.lastSummary ?: "已是最新"}）")
                } else {
                    append("开启下方目录后，手机与电脑会自动保持同步。")
                }
            },
            style = MaterialTheme.typography.bodySmall,
            color = if (!status.error.isNullOrBlank()) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant,
        )
        HorizontalDivider()
        Row(
            Modifier.fillMaxWidth().toggleable(value = syncPhotos, onValueChange = onTogglePhotos),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(Modifier.weight(1f)) {
                Text("照片（相机相册）")
                Text("DCIM/Camera", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            Switch(checked = syncPhotos, onCheckedChange = null)
        }
        if (syncPhotos) {
            SyncDirectionChips(syncPhotosDirection, onChangePhotosDirection, "sheetPhotosDir")
        }
        Row(
            Modifier.fillMaxWidth().toggleable(value = syncScreenshots, onValueChange = onToggleScreenshots),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(Modifier.weight(1f)) {
                Text("截图与录屏")
                Text("Screenshots", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            Switch(checked = syncScreenshots, onCheckedChange = null)
        }
        if (syncScreenshots) {
            SyncDirectionChips(syncScreenshotsDirection, onChangeScreenshotsDirection, "sheetScreenshotsDir")
        }
        HorizontalDivider()
        Row(
            Modifier.fillMaxWidth().toggleable(value = syncWifiOnly, onValueChange = onToggleWifiOnly),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text("仅在 Wi-Fi 下同步", Modifier.weight(1f))
            Switch(checked = syncWifiOnly, onCheckedChange = null)
        }
        ExcludedWifiRow(
            excludedWifis = excludedWifis,
            onManage = onManageExcludedWifis,
            testTag = "sheetExcludedWifiRow",
        )
        Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            if (status.isRunning) {
                OutlinedButton(onClick = onCancelSync) { Text("停止同步") }
            } else {
                OutlinedButton(
                    onClick = onSyncNow,
                    enabled = syncPhotos || syncScreenshots,
                ) { Text("立即同步") }
            }
            if (status.pendingLocalDeletes.isNotEmpty()) {
                OutlinedButton(onClick = onConfirmDeletes) {
                    Text("确认删除 ${status.pendingLocalDeletes.size} 项")
                }
            }
        }
    }
}

@Composable
internal fun ExcludedWifiRow(
    excludedWifis: List<String>,
    onManage: () -> Unit,
    testTag: String = "excludedWifiRow",
) {
    val context = LocalContext.current
    var hasPermission by remember { mutableStateOf(WifiSyncHelper.hasWifiSsidPermission(context)) }
    LifecycleEventEffect(Lifecycle.Event.ON_RESUME) {
        hasPermission = WifiSyncHelper.hasWifiSsidPermission(context)
    }
    val summary = when {
        excludedWifis.isEmpty() -> "未设置（点击可手工输入或从 Wi-Fi 列表选取）"
        excludedWifis.size <= 2 -> "已排除：${excludedWifis.joinToString("、")}"
        else -> "已排除 ${excludedWifis.size} 个：${excludedWifis.take(2).joinToString("、")} 等"
    }
    Column(Modifier.fillMaxWidth()) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .clickable(onClick = onManage)
                .padding(vertical = 6.dp)
                .testTag(testTag),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Column(Modifier.weight(1f)) {
                Text("不同步的 Wi-Fi")
                Text(
                    summary,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis,
                )
            }
            TextButton(onClick = onManage) { Text("管理") }
        }
        if (excludedWifis.isNotEmpty() && !hasPermission) {
            Text(
                "尚未授予位置权限，系统无法读取当前 Wi-Fi 名称，排除列表暂不生效；请点击“管理”授权。",
                style = MaterialTheme.typography.labelSmall,
                color = MaterialTheme.colorScheme.error,
                modifier = Modifier.padding(bottom = 4.dp),
            )
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun ExcludedWifiDialog(
    excludedWifis: List<String>,
    knownWifis: List<String>,
    onAddWifi: (String) -> Unit,
    onRemoveWifi: (String) -> Unit,
    onToggleWifi: (String) -> Unit,
    onDismiss: () -> Unit,
) {
    val app = JeekPhotoApp.instance
    val context = LocalContext.current
    var manualInput by remember { mutableStateOf("") }
    var hasFineLocation by remember { mutableStateOf(WifiSyncHelper.hasWifiSsidPermission(context)) }
    var hasBgLocation by remember { mutableStateOf(WifiSyncHelper.hasBackgroundWifiPermission(context)) }
    var locationEnabled by remember { mutableStateOf(WifiSyncHelper.isLocationServiceEnabled(context)) }
    var candidates by remember { mutableStateOf<List<WifiCandidate>>(emptyList()) }

    fun reloadCandidates(triggerScan: Boolean) {
        hasFineLocation = WifiSyncHelper.hasWifiSsidPermission(context)
        hasBgLocation = WifiSyncHelper.hasBackgroundWifiPermission(context)
        locationEnabled = WifiSyncHelper.isLocationServiceEnabled(context)
        val currentSsid = app.currentWifiSsid()
        candidates = WifiSyncHelper.collectAvailableWifiCandidates(
            context = context,
            currentSsid = currentSsid,
            knownSsids = knownWifis,
            triggerScan = triggerScan,
        )
    }

    val permissionLauncher = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        hasFineLocation = granted || WifiSyncHelper.hasWifiSsidPermission(context)
        reloadCandidates(triggerScan = true)
    }

    LifecycleEventEffect(Lifecycle.Event.ON_RESUME) {
        reloadCandidates(triggerScan = true)
    }

    DisposableEffect(context, knownWifis) {
        reloadCandidates(triggerScan = true)
        val receiver = object : BroadcastReceiver() {
            override fun onReceive(ctx: Context?, intent: Intent?) {
                reloadCandidates(triggerScan = false)
            }
        }
        val filter = IntentFilter(WifiManager.SCAN_RESULTS_AVAILABLE_ACTION)
        runCatching {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                context.registerReceiver(receiver, filter, Context.RECEIVER_NOT_EXPORTED)
            } else {
                @Suppress("DEPRECATION")
                context.registerReceiver(receiver, filter)
            }
        }
        onDispose {
            runCatching { context.unregisterReceiver(receiver) }
        }
    }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("不同步的 Wi-Fi") },
        text = {
            Column(
                modifier = Modifier.fillMaxWidth().heightIn(max = 460.dp).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(10.dp),
            ) {
                Text(
                    "连接下列指定 Wi-Fi 时不会自动同步照片（例如公司 Wi-Fi、手机热点或公共网络）。可手工输入名称，也可直接从下方已有/附近 Wi-Fi 列表中勾选。",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    OutlinedTextField(
                        value = manualInput,
                        onValueChange = { manualInput = it },
                        placeholder = { Text("输入 Wi-Fi 名称（SSID）") },
                        singleLine = true,
                        modifier = Modifier.weight(1f).testTag("excludedWifiInput"),
                    )
                    OutlinedButton(
                        onClick = {
                            val normalized = normalizeWifiSsid(manualInput)
                            if (normalized == null) {
                                Toast.makeText(context, "请输入有效的 Wi-Fi 名称", Toast.LENGTH_SHORT).show()
                            } else if (isWifiSsidExcluded(normalized, excludedWifis)) {
                                Toast.makeText(context, "该 Wi-Fi 已在列表中", Toast.LENGTH_SHORT).show()
                            } else {
                                onAddWifi(normalized)
                                manualInput = ""
                            }
                        },
                        enabled = manualInput.isNotBlank(),
                        modifier = Modifier.testTag("excludedWifiAddButton"),
                    ) { Text("添加") }
                }

                if (excludedWifis.isNotEmpty()) {
                    Text("已排除（点击移除）", style = MaterialTheme.typography.labelMedium)
                    FlowRow(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(6.dp),
                        verticalArrangement = Arrangement.spacedBy(4.dp),
                    ) {
                        for (ssid in excludedWifis) {
                            InputChip(
                                selected = true,
                                onClick = { onRemoveWifi(ssid) },
                                label = { Text(ssid, maxLines = 1, overflow = TextOverflow.Ellipsis) },
                                trailingIcon = {
                                    Icon(Icons.Default.Close, contentDescription = "移除 $ssid", modifier = Modifier.size(16.dp))
                                },
                                modifier = Modifier.testTag("excludedWifiChip_$ssid"),
                            )
                        }
                    }
                }

                HorizontalDivider()
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text("从已有 / 附近 Wi-Fi 选取", style = MaterialTheme.typography.labelMedium, modifier = Modifier.weight(1f))
                    TextButton(
                        onClick = {
                            if (!hasFineLocation) {
                                permissionLauncher.launch(Manifest.permission.ACCESS_FINE_LOCATION)
                            } else {
                                reloadCandidates(triggerScan = true)
                            }
                        },
                        modifier = Modifier.testTag("refreshWifiListButton"),
                    ) {
                        Icon(Icons.Default.Refresh, contentDescription = null, modifier = Modifier.size(16.dp))
                        Text("刷新", modifier = Modifier.padding(start = 4.dp))
                    }
                }

                if (!hasFineLocation) {
                    Surface(
                        color = MaterialTheme.colorScheme.secondaryContainer,
                        shape = MaterialTheme.shapes.small,
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Column(Modifier.padding(10.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            Text(
                                "Android 需要位置权限才能读取当前连接的 Wi-Fi 名称及附近 Wi-Fi 列表。",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSecondaryContainer,
                            )
                            TextButton(
                                onClick = { permissionLauncher.launch(Manifest.permission.ACCESS_FINE_LOCATION) },
                                modifier = Modifier.testTag("grantWifiLocationPermission"),
                            ) { Text("授予位置权限") }
                        }
                    }
                } else if (!locationEnabled) {
                    Surface(
                        color = MaterialTheme.colorScheme.secondaryContainer,
                        shape = MaterialTheme.shapes.small,
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Row(
                            Modifier.fillMaxWidth().padding(10.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Text(
                                "系统“位置信息”开关未开启，暂无法读取当前与附近 Wi-Fi。",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSecondaryContainer,
                                modifier = Modifier.weight(1f),
                            )
                            TextButton(onClick = { WifiSyncHelper.openLocationSettings(context) }) { Text("去开启") }
                        }
                    }
                } else if (excludedWifis.isNotEmpty() && !hasBgLocation && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text(
                            "如需后台同步也能准确识别 Wi-Fi，建议将定位权限设为“始终允许”。",
                            style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.weight(1f),
                        )
                        TextButton(onClick = { WifiSyncHelper.openAppPermissionSettings(context) }) { Text("去设置") }
                    }
                }

                if (candidates.isEmpty()) {
                    Text(
                        "暂无可选 Wi-Fi，可授予位置权限后点“刷新”，或直接在上方手工输入。",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                } else {
                    for (candidate in candidates) {
                        val excluded = isWifiSsidExcluded(candidate.ssid, excludedWifis)
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .toggleable(value = excluded, onValueChange = { onToggleWifi(candidate.ssid) })
                                .padding(vertical = 4.dp)
                                .testTag("wifiCandidate_${candidate.ssid}"),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Checkbox(checked = excluded, onCheckedChange = null)
                            Column(Modifier.weight(1f).padding(start = 8.dp)) {
                                Text(candidate.ssid, maxLines = 1, overflow = TextOverflow.Ellipsis)
                                Text(
                                    candidate.source.label,
                                    style = MaterialTheme.typography.labelSmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                        }
                    }
                }
            }
        },
        confirmButton = {
            TextButton(onClick = onDismiss, modifier = Modifier.testTag("excludedWifiDoneButton")) {
                Text("完成")
            }
        },
    )
}

@Composable
internal fun SyncMeteredConfirmDialog(
    blockedWifiSsid: String? = null,
    onDismiss: () -> Unit,
    onSyncOnce: () -> Unit,
    onWaitWifi: () -> Unit,
) {
    val isExcludedWifi = !blockedWifiSsid.isNullOrBlank()
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(if (isExcludedWifi) "当前 Wi-Fi 已设为不同步" else "当前未使用 Wi-Fi") },
        text = {
            Text(
                if (isExcludedWifi) {
                    "当前连接的 Wi-Fi「$blockedWifiSsid」已加入不同步列表。是否仅本次强制立即同步，或等切换到其他 Wi-Fi 后再自动同步？"
                } else {
                    "照片同步已设为仅在 Wi-Fi 下进行。是否仅本次使用当前网络立即同步，或等连上 Wi-Fi 后再自动同步？"
                },
            )
        },
        confirmButton = {
            TextButton(onClick = onSyncOnce, modifier = Modifier.testTag("syncMeteredOnceConfirm")) {
                Text("仅本次立即同步")
            }
        },
        dismissButton = {
            Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                TextButton(onClick = onDismiss) { Text("取消") }
                TextButton(onClick = onWaitWifi, modifier = Modifier.testTag("syncWaitWifiConfirm")) {
                    Text(if (isExcludedWifi) "等切换 Wi-Fi" else "等连 Wi-Fi")
                }
            }
        },
    )
}
