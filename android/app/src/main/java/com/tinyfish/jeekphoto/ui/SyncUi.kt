package com.tinyfish.jeekphoto.ui

import android.app.Activity
import android.content.IntentSender
import android.net.Uri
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
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.selection.toggleable
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CheckCircleOutline
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.DeleteOutline
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.Sync
import androidx.compose.material.icons.filled.Wifi
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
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
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.data.SyncDirection
import com.tinyfish.jeekphoto.data.SyncRunState
import com.tinyfish.jeekphoto.data.SyncUiStatus
import com.tinyfish.jeekphoto.data.canManageMedia
import com.tinyfish.jeekphoto.data.deleteLocalPhotos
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
    var showDetailSheet by remember { mutableStateOf(false) }
    var showMeteredConfirm by remember { mutableStateOf(false) }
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
        if (syncWifiOnly && !app.isUnmetered()) {
            showMeteredConfirm = true
        } else {
            app.scheduleSyncIfEnabled(manual = true, allowMeteredOnce = false)
        }
    }

    if (showMeteredConfirm) {
        SyncMeteredConfirmDialog(
            onDismiss = { showMeteredConfirm = false },
            onSyncOnce = {
                showMeteredConfirm = false
                app.scheduleSyncIfEnabled(manual = true, allowMeteredOnce = true)
            },
            onWaitWifi = {
                showMeteredConfirm = false
                app.photoSync.markWaitingWifi()
                app.photoSync.triggerSync(wifiOnly = true, allowMeteredOnce = false, replace = false)
            },
        )
    }

    if (showDetailSheet) {
        ModalBottomSheet(onDismissRequest = { showDetailSheet = false }) {
            SyncDetailSheetContent(
                status = status,
                syncPhotos = syncPhotos,
                syncScreenshots = syncScreenshots,
                syncPhotosDirection = syncPhotosDirection,
                syncScreenshotsDirection = syncScreenshotsDirection,
                syncWifiOnly = syncWifiOnly,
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
                onSyncNow = { startSyncRequested() },
                onCancelSync = { app.photoSync.requestCancel() },
                onConfirmDeletes = { confirmPendingLocalDeletes() },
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
                                onClick = { showMeteredConfirm = true },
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
        status.state == SyncRunState.WAITING_WIFI -> SyncBannerModel(
            icon = Icons.Default.Wifi,
            title = "照片同步等待 Wi-Fi",
            subtitle = "已设为仅在 Wi-Fi 下同步，连上 Wi-Fi 后自动继续",
            progress = null,
            container = MaterialTheme.colorScheme.secondaryContainer,
            content = MaterialTheme.colorScheme.onSecondaryContainer,
        )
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

@Composable
internal fun SyncDirectionChips(
    direction: SyncDirection,
    onSelect: (SyncDirection) -> Unit,
    testTagPrefix: String,
) {
    Row(
        modifier = Modifier.fillMaxWidth().padding(bottom = 4.dp),
        horizontalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        val options = listOf(
            SyncDirection.SEND_RECEIVE to "双向同步",
            SyncDirection.SEND_ONLY to "仅上传备份",
            SyncDirection.RECEIVE_ONLY to "仅下载到手机",
        )
        for ((mode, label) in options) {
            FilterChip(
                selected = direction == mode,
                onClick = { onSelect(mode) },
                label = { Text(label, style = MaterialTheme.typography.labelMedium) },
                modifier = Modifier.testTag("${testTagPrefix}_${mode.name}"),
            )
        }
    }
}

@Composable
private fun SyncDetailSheetContent(
    status: SyncUiStatus,
    syncPhotos: Boolean,
    syncScreenshots: Boolean,
    syncPhotosDirection: SyncDirection,
    syncScreenshotsDirection: SyncDirection,
    syncWifiOnly: Boolean,
    onTogglePhotos: (Boolean) -> Unit,
    onToggleScreenshots: (Boolean) -> Unit,
    onChangePhotosDirection: (SyncDirection) -> Unit,
    onChangeScreenshotsDirection: (SyncDirection) -> Unit,
    onToggleWifiOnly: (Boolean) -> Unit,
    onSyncNow: () -> Unit,
    onCancelSync: () -> Unit,
    onConfirmDeletes: () -> Unit,
) {
    Column(
        modifier = Modifier.fillMaxWidth().padding(start = 20.dp, end = 20.dp, bottom = 28.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        Text("手机与电脑照片同步", style = MaterialTheme.typography.titleMedium)
        Text(
            buildString {
                if (status.isRunning) {
                    append(if (status.total > 0) "同步中：${status.done}/${status.total}" else status.phase.ifBlank { "正在扫描…" })
                    if (status.currentFile.isNotBlank()) append(" · ${status.currentFile}")
                } else if (status.lastSyncAt != null) {
                    val time = Instant.ofEpochMilli(status.lastSyncAt).atZone(ZoneId.systemDefault()).format(syncTimeFormatter)
                    append("上次同步：$time（${status.lastSummary ?: "已是最新"}）")
                } else {
                    append("支持双向同步、仅上传备份与仅下载模式，兼容 .stfolder / .stignore。")
                }
            },
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        Row(
            Modifier.fillMaxWidth().toggleable(value = syncPhotos, onValueChange = onTogglePhotos),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text("同步“照片”目录（DCIM/Camera）", Modifier.weight(1f))
            Switch(checked = syncPhotos, onCheckedChange = null)
        }
        if (syncPhotos) {
            SyncDirectionChips(syncPhotosDirection, onChangePhotosDirection, "sheetPhotosDir")
        }
        Row(
            Modifier.fillMaxWidth().toggleable(value = syncScreenshots, onValueChange = onToggleScreenshots),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text("同步“截图”目录", Modifier.weight(1f))
            Switch(checked = syncScreenshots, onCheckedChange = null)
        }
        if (syncScreenshots) {
            SyncDirectionChips(syncScreenshotsDirection, onChangeScreenshotsDirection, "sheetScreenshotsDir")
        }
        Row(
            Modifier.fillMaxWidth().toggleable(value = syncWifiOnly, onValueChange = onToggleWifiOnly),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text("仅在 Wi-Fi 下同步", Modifier.weight(1f))
            Switch(checked = syncWifiOnly, onCheckedChange = null)
        }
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
internal fun SyncMeteredConfirmDialog(
    onDismiss: () -> Unit,
    onSyncOnce: () -> Unit,
    onWaitWifi: () -> Unit,
) {
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("当前未使用 Wi-Fi") },
        text = { Text("照片同步已设为仅在 Wi-Fi 下进行。是否仅本次使用当前网络立即同步，或等连上 Wi-Fi 后再自动同步？") },
        confirmButton = {
            TextButton(onClick = onSyncOnce, modifier = Modifier.testTag("syncMeteredOnceConfirm")) {
                Text("仅本次立即同步")
            }
        },
        dismissButton = {
            Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                TextButton(onClick = onDismiss) { Text("取消") }
                TextButton(onClick = onWaitWifi, modifier = Modifier.testTag("syncWaitWifiConfirm")) {
                    Text("等连 Wi-Fi")
                }
            }
        },
    )
}
