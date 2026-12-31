package com.tinyfish.jeekphoto.ui

import android.Manifest
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.CloudUpload
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.Info
import androidx.compose.material.icons.filled.PauseCircleOutline
import androidx.compose.material.icons.filled.TaskAlt
import androidx.compose.material.icons.filled.Wifi
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import com.tinyfish.jeekphoto.data.LocalPhoto
import com.tinyfish.jeekphoto.data.MoveFolderFormState
import com.tinyfish.jeekphoto.data.MoveJob
import com.tinyfish.jeekphoto.data.MoveJobStatus
import com.tinyfish.jeekphoto.data.canDeleteSilently
import com.tinyfish.jeekphoto.data.canManageMedia
import com.tinyfish.jeekphoto.data.defaultsForMove
import com.tinyfish.jeekphoto.data.openManageAllFilesSettings
import com.tinyfish.jeekphoto.data.samplePhotoCoordinates
import com.tinyfish.jeekphoto.data.supportsSilentMediaDelete
import com.tinyfish.jeekphoto.data.validateMoveFolderName
import com.tinyfish.jeekphoto.data.validateMoveYear
import com.tinyfish.jeekphoto.net.ServerConnection
import java.util.Locale

@Composable
internal fun MoveToPcConfirmDialog(
    photos: List<LocalPhoto>,
    albumId: String,
    mediaStore: Boolean,
    connection: ServerConnection,
    onDismiss: () -> Unit,
    onConfirm: (year: String, folderName: String) -> Unit,
) {
    val context = LocalContext.current
    val locale = LocalConfiguration.current.locales[0] ?: Locale.getDefault()
    val defaults = remember(photos) { defaultsForMove(photos) }

    var form by remember(photos) { mutableStateOf(MoveFolderFormState(defaults.datePrefix, defaults.year)) }

    var locationRevision by remember(photos) { mutableIntStateOf(0) }
    var locationPermissionNeeded by remember(photos) { mutableStateOf(false) }
    var lookingUpPlace by remember(photos) { mutableStateOf(true) }
    var detectedFullPlace by remember(photos) { mutableStateOf<String?>(null) }
    var manageMediaGranted by remember { mutableStateOf(canManageMedia()) }
    val silentDeleteReady = canDeleteSilently(context, mediaStore, albumId) || (mediaStore && manageMediaGranted)

    LifecycleEventEffect(Lifecycle.Event.ON_RESUME) {
        manageMediaGranted = canManageMedia()
    }

    val grantLocation = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (granted) locationRevision++
    }

    // Look up GPS coordinates from the day's photos and resolve a concise place name.
    LaunchedEffect(photos, locationRevision, locale) {
        lookingUpPlace = true
        val sample = samplePhotoCoordinates(context, photos)
        locationPermissionNeeded = sample.permissionNeeded
        val place = sample.coordinates?.let { lookupFolderPlace(context, it, locale) }
        detectedFullPlace = place?.fullPlace
        if (place != null) {
            form = form.onDetectedPlace(place.shortPlace)
        }
        lookingUpPlace = false
    }

    // Query existing PC folders under the chosen year matching this date, auto-selecting one if present.
    LaunchedEffect(form.year, defaults.datePrefix, connection) {
        val validYear = form.trimmedYear
        val prefix = defaults.datePrefix.take(4).takeIf { it.length == 4 && it.all(Char::isDigit) }
        if (validateMoveYear(validYear) != null || prefix == null) {
            form = form.onExistingFoldersLoaded(emptyList())
            return@LaunchedEffect
        }
        val fetched = runCatching {
            val response = connection.imports.getImportFolders(validYear, prefix)
            if (response.isSuccessful) response.body()?.existingFolders.orEmpty() else emptyList()
        }.getOrDefault(emptyList())
        form = form.onExistingFoldersLoaded(fetched)
    }

    val yearError = validateMoveYear(form.year)
    val folderError = validateMoveFolderName(form.folderName)
    val trimmedYear = form.trimmedYear
    val trimmedFolder = form.trimmedFolder
    val matchesExisting = form.matchesExisting

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("移动到电脑") },
        text = {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .verticalScroll(rememberScrollState())
                    .testTag("moveToPcDialog"),
                verticalArrangement = Arrangement.spacedBy(10.dp),
            ) {
                Text(
                    "${defaults.daySummary} · ${photos.size} 张照片",
                    style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )

                form.autoSelectedFolder?.let { selectedExisting ->
                    Surface(
                        color = MaterialTheme.colorScheme.primaryContainer,
                        shape = MaterialTheme.shapes.small,
                        modifier = Modifier.fillMaxWidth().testTag("moveAutoSelectedNotice"),
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth().padding(horizontal = 10.dp, vertical = 8.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            Icon(
                                Icons.Default.Info,
                                contentDescription = null,
                                tint = MaterialTheme.colorScheme.onPrimaryContainer,
                                modifier = Modifier.size(18.dp),
                            )
                            Text(
                                if (form.existingFolders.size > 1) {
                                    "电脑已有 ${form.existingFolders.size} 个该日期目录，已自动选择「$selectedExisting」，可点选切换或自行修改。"
                                } else {
                                    "电脑已有该日期目录，已自动选择「$selectedExisting」，也可自行修改。"
                                },
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onPrimaryContainer,
                            )
                        }
                    }
                }

                if (form.existingFolders.isNotEmpty()) {
                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Text(
                            when {
                                !matchesExisting -> "电脑已有同日目录（点击选用）"
                                form.existingFolders.size > 1 -> "电脑已有同日目录（点击切换）"
                                else -> "电脑已有同日目录"
                            },
                            style = MaterialTheme.typography.labelMedium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(6.dp),
                        ) {
                            form.existingFolders.forEach { existing ->
                                val isSelected = existing.equals(trimmedFolder, ignoreCase = true)
                                FilterChip(
                                    selected = isSelected,
                                    onClick = { form = form.onExistingFolderClicked(existing) },
                                    leadingIcon = if (isSelected) {
                                        { Icon(Icons.Default.Check, contentDescription = null, modifier = Modifier.size(16.dp)) }
                                    } else {
                                        null
                                    },
                                    label = { Text(existing, maxLines = 1, overflow = TextOverflow.Ellipsis) },
                                    modifier = Modifier.testTag("moveExistingFolder_$existing"),
                                )
                            }
                        }
                    }
                }

                if (locationPermissionNeeded) {
                    Surface(
                        color = MaterialTheme.colorScheme.secondaryContainer,
                        shape = MaterialTheme.shapes.small,
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth().padding(horizontal = 10.dp, vertical = 6.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.SpaceBetween,
                        ) {
                            Text(
                                "授权读取地点可自动识别地名并保留 GPS",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSecondaryContainer,
                                modifier = Modifier.weight(1f),
                            )
                            TextButton(
                                onClick = { grantLocation.launch(Manifest.permission.ACCESS_MEDIA_LOCATION) },
                                modifier = Modifier.testTag("moveGrantLocation"),
                            ) { Text("授权") }
                        }
                    }
                }

                if (mediaStore && supportsSilentMediaDelete() && !manageMediaGranted) {
                    Surface(
                        color = MaterialTheme.colorScheme.secondaryContainer,
                        shape = MaterialTheme.shapes.small,
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth().padding(horizontal = 10.dp, vertical = 6.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.SpaceBetween,
                        ) {
                            Text(
                                "开启所有文件访问权限，后台移完可自动免弹窗删除原图",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSecondaryContainer,
                                modifier = Modifier.weight(1f),
                            )
                            TextButton(
                                onClick = { openManageAllFilesSettings(context) },
                                modifier = Modifier.testTag("moveGrantManageMedia"),
                            ) { Text("去开启") }
                        }
                    }
                }

                OutlinedTextField(
                    value = form.location,
                    onValueChange = { form = form.onLocationChanged(it) },
                    label = { Text("地点") },
                    placeholder = { Text(if (lookingUpPlace) "正在识别拍摄地点…" else "可选，例如 成都") },
                    supportingText = detectedFullPlace?.let { full ->
                        { Text("识别到：$full", maxLines = 2, overflow = TextOverflow.Ellipsis) }
                    },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth().testTag("moveLocationInput"),
                )

                OutlinedTextField(
                    value = form.note,
                    onValueChange = { form = form.onNoteChanged(it) },
                    label = { Text("说明") },
                    placeholder = { Text("可选，例如 博物馆、爬山") },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth().testTag("moveNoteInput"),
                )

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    verticalAlignment = Alignment.Top,
                ) {
                    OutlinedTextField(
                        value = form.year,
                        onValueChange = { form = form.onYearChanged(it) },
                        label = { Text("年份") },
                        singleLine = true,
                        isError = yearError != null,
                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                        modifier = Modifier.width(88.dp).testTag("moveYearInput"),
                    )
                    OutlinedTextField(
                        value = form.folderName,
                        onValueChange = { form = form.onFolderNameChanged(it) },
                        label = { Text("最终目录名") },
                        singleLine = true,
                        isError = folderError != null,
                        modifier = Modifier.weight(1f).testTag("moveFolderNameInput"),
                    )
                }

                val validationError = yearError ?: folderError
                if (validationError != null) {
                    Text(
                        validationError,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.error,
                    )
                } else {
                    Text(
                        buildString {
                            append("目标目录：$trimmedYear/$trimmedFolder")
                            if (matchesExisting) append("（将加入已有目录）")
                        },
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.primary,
                        modifier = Modifier.testTag("moveTargetPreview"),
                    )
                }

                Text(
                    if (silentDeleteReady) "确认后将在后台队列移动并校验，完成后自动删除手机上的这 ${photos.size} 张原图。"
                    else "确认后将在后台队列上传并校验，完成后再提示确认删除手机上的这 ${photos.size} 张原图。",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
        },
        confirmButton = {
            TextButton(
                enabled = yearError == null && folderError == null && photos.isNotEmpty(),
                onClick = { onConfirm(trimmedYear, trimmedFolder) },
                modifier = Modifier.testTag("confirmMoveToPc"),
            ) { Text("移到电脑") }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) { Text("取消") }
        },
    )
}

@Composable
internal fun MoveNetworkChoiceDialog(
    targetPath: String,
    count: Int,
    cellular: Boolean,
    onDismiss: () -> Unit,
    onStartNow: () -> Unit,
    onWaitWifi: () -> Unit,
) {
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(if (cellular) "当前使用移动网络" else "当前未连接 Wi-Fi") },
        text = {
            Column(
                modifier = Modifier.fillMaxWidth().testTag("moveNetworkChoiceDialog"),
                verticalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                Text("目标目录：$targetPath（$count 张照片）")
                Text(
                    "要立即开始后台移动，还是先排入后台队列、等连接 Wi-Fi 后再自动开始？",
                    style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                Row(
                    modifier = Modifier.fillMaxWidth().padding(top = 4.dp),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    OutlinedButton(
                        onClick = onStartNow,
                        modifier = Modifier.weight(1f).testTag("moveStartNow"),
                    ) { Text("立即开始", maxLines = 1) }
                    OutlinedButton(
                        onClick = onWaitWifi,
                        modifier = Modifier.weight(1f).testTag("moveWaitWifi"),
                    ) { Text("等连 Wi-Fi", maxLines = 1) }
                }
            }
        },
        confirmButton = {},
        dismissButton = {
            TextButton(onClick = onDismiss) { Text("取消") }
        },
    )
}

@Composable
internal fun SilentDeletePermissionDialog(
    forMoveAction: Boolean,
    onOpenSettings: () -> Unit,
    onDismiss: () -> Unit,
) {
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("开启免弹窗删除原图权限") },
        text = {
            Column(
                modifier = Modifier.fillMaxWidth().testTag("silentDeletePermissionDialog"),
                verticalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                Text(
                    "将手机照片移到电脑后，后台需要权限自动删除手机原图。开启“所有文件访问权限”后，每次后台移动完成即可直接清理原图，不再反复弹出系统确认框。",
                    style = MaterialTheme.typography.bodyMedium,
                )
                Text(
                    "点击“去开启”将直接跳转到本应用的权限设置页，打开开关后返回即可。",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
        },
        confirmButton = {
            TextButton(
                onClick = onOpenSettings,
                modifier = Modifier.testTag("grantSilentDeleteNow"),
            ) { Text("去开启") }
        },
        dismissButton = {
            TextButton(
                onClick = onDismiss,
                modifier = Modifier.testTag("dismissSilentDeletePrompt"),
            ) { Text(if (forMoveAction) "先继续移动" else "暂不开启") }
        },
    )
}

@Composable
internal fun MoveQueueBanner(
    jobs: List<MoveJob>,
    paused: Boolean,
    canOfferSilentDeletePermission: Boolean,
    onOpenSheet: () -> Unit,
    onPause: () -> Unit,
    onResume: () -> Unit,
    onOpenSilentDeleteSettings: () -> Unit,
    onConfirmDelete: (MoveJob) -> Unit,
    onDismissCompleted: () -> Unit,
) {
    if (jobs.isEmpty()) return
    val backgroundJobs = jobs.filter { it.isInBackground }
    val running = jobs.firstOrNull { it.status == MoveJobStatus.RUNNING }
    val queuedCount = jobs.count { it.status == MoveJobStatus.QUEUED }
    val waitingWifiCount = jobs.count { it.status == MoveJobStatus.WAITING_WIFI }
    val awaitingDelete = jobs.firstOrNull { it.status == MoveJobStatus.AWAITING_DELETE }
    val failed = jobs.firstOrNull { it.status == MoveJobStatus.FAILED }
    val completed = jobs.filter { it.status == MoveJobStatus.COMPLETED }

    val (icon, title, subtitle, progress, containerColor, contentColor) = when {
        paused && backgroundJobs.isNotEmpty() -> {
            val first = backgroundJobs.first()
            BannerModel(
                icon = Icons.Default.PauseCircleOutline,
                title = if (backgroundJobs.size == 1) "后台移动已暂停：${first.targetPath}（${first.uploadedCount}/${first.totalCount}）"
                else "后台移动已暂停（共 ${backgroundJobs.size} 项）",
                subtitle = "点击“继续”恢复后台移动，或点击查看队列",
                progress = null,
                container = MaterialTheme.colorScheme.secondaryContainer,
                content = MaterialTheme.colorScheme.onSecondaryContainer,
            )
        }
        running != null -> {
            val extra = buildList {
                if (queuedCount > 0) add("另有 $queuedCount 项排队")
                if (waitingWifiCount > 0) add("$waitingWifiCount 项待 Wi-Fi")
            }.joinToString("，")
            BannerModel(
                icon = Icons.Default.CloudUpload,
                title = "后台移动中：${running.targetPath}（${running.uploadedCount}/${running.totalCount}）",
                subtitle = listOfNotNull(running.currentFile.takeIf { it.isNotBlank() }, extra.takeIf { it.isNotBlank() })
                    .joinToString(" · ").ifBlank { null },
                progress = if (running.totalCount > 0) running.uploadedCount.toFloat() / running.totalCount else 0f,
                container = MaterialTheme.colorScheme.primaryContainer,
                content = MaterialTheme.colorScheme.onPrimaryContainer,
            )
        }
        queuedCount > 0 -> {
            val first = jobs.first { it.status == MoveJobStatus.QUEUED }
            BannerModel(
                icon = Icons.Default.CloudUpload,
                title = "后台准备移动：${first.targetPath}" + if (queuedCount > 1) " 等 $queuedCount 项" else "",
                subtitle = first.error ?: if (waitingWifiCount > 0) "另有 $waitingWifiCount 项等待 Wi-Fi" else "正在排队连接电脑…",
                progress = null,
                container = MaterialTheme.colorScheme.primaryContainer,
                content = MaterialTheme.colorScheme.onPrimaryContainer,
            )
        }
        awaitingDelete != null -> {
            val count = jobs.count { it.status == MoveJobStatus.AWAITING_DELETE }
            BannerModel(
                icon = Icons.Default.TaskAlt,
                title = if (count == 1) "${awaitingDelete.targetPath} 已上传，等待删除手机原图"
                else "$count 个目录已上传到电脑，等待删除手机原图",
                subtitle = awaitingDelete.error ?: if (canOfferSilentDeletePermission) {
                    "开启所有文件访问权限后可自动删图，或点确认删除"
                } else {
                    "点右侧按钮确认删除手机原图"
                },
                progress = null,
                container = MaterialTheme.colorScheme.tertiaryContainer,
                content = MaterialTheme.colorScheme.onTertiaryContainer,
            )
        }
        waitingWifiCount > 0 -> {
            val first = jobs.first { it.status == MoveJobStatus.WAITING_WIFI }
            BannerModel(
                icon = Icons.Default.Wifi,
                title = if (waitingWifiCount == 1) "等待 Wi-Fi 移动：${first.targetPath}（${first.totalCount} 张）"
                else "后台队列有 $waitingWifiCount 项等待 Wi-Fi 自动移动",
                subtitle = "连上 Wi-Fi 后将自动开始，点击可查看或立即开始",
                progress = null,
                container = MaterialTheme.colorScheme.secondaryContainer,
                content = MaterialTheme.colorScheme.onSecondaryContainer,
            )
        }
        failed != null -> {
            BannerModel(
                icon = Icons.Default.ErrorOutline,
                title = "移动失败：${failed.targetPath}",
                subtitle = failed.error ?: "点击查看详情并重试",
                progress = null,
                container = MaterialTheme.colorScheme.errorContainer,
                content = MaterialTheme.colorScheme.onErrorContainer,
            )
        }
        completed.isNotEmpty() -> {
            val totalPhotos = completed.sumOf { it.totalCount }
            val totalFromSync = completed.sumOf { it.fromSyncCount }
            val titleText = if (completed.size == 1) {
                val item = completed.first()
                "后台已移动到电脑：${item.targetPath}（${item.totalCount} 张）"
            } else {
                "后台已完成 ${completed.size} 个目录移动（共 $totalPhotos 张）"
            }
            val syncNote = if (totalFromSync > 0) "已免传输直接整理 $totalFromSync 张已同步照片" else null
            val note = listOfNotNull(syncNote, completed.firstOrNull { !it.error.isNullOrBlank() }?.error)
                .joinToString(" · ")
                .ifBlank { null }
            BannerModel(
                icon = Icons.Default.TaskAlt,
                title = titleText,
                subtitle = note,
                progress = null,
                container = MaterialTheme.colorScheme.secondaryContainer,
                content = MaterialTheme.colorScheme.onSecondaryContainer,
            )
        }
        else -> return
    }

    Surface(
        color = containerColor,
        shape = MaterialTheme.shapes.small,
        modifier = Modifier
            .fillMaxWidth()
            .padding(horizontal = 12.dp, vertical = 4.dp)
            .clickable(onClick = onOpenSheet)
            .testTag("moveQueueBanner"),
    ) {
        if (failed != null) {
            val context = LocalContext.current
            val errLines = (failed.error ?: "点击查看详情并重试").split('\n', limit = 2)
            val errSummary = errLines[0]
            val errDetails = errLines.getOrNull(1)?.trim().orEmpty()
            val copyPayload = failed.error ?: title
            Column(
                Modifier
                    .fillMaxWidth()
                    .padding(start = 12.dp, end = 6.dp, top = 8.dp, bottom = 6.dp),
                verticalArrangement = Arrangement.spacedBy(4.dp),
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    Icon(icon, contentDescription = null, tint = contentColor, modifier = Modifier.size(18.dp))
                    Text(
                        title,
                        style = MaterialTheme.typography.titleSmall,
                        fontWeight = FontWeight.SemiBold,
                        color = contentColor,
                        modifier = Modifier.weight(1f),
                    )
                }
                Text(
                    errSummary,
                    style = MaterialTheme.typography.bodySmall,
                    color = contentColor,
                    modifier = Modifier.fillMaxWidth().padding(end = 6.dp),
                )
                if (errDetails.isNotEmpty()) {
                    SelectionContainer(Modifier.fillMaxWidth().padding(end = 6.dp, top = 2.dp)) {
                        Text(
                            errDetails,
                            style = MaterialTheme.typography.bodySmall.copy(
                                fontFamily = FontFamily.Monospace,
                                fontSize = 11.sp,
                                lineHeight = 15.sp,
                            ),
                            color = contentColor.copy(alpha = 0.88f),
                        )
                    }
                }
                Row(
                    modifier = Modifier.fillMaxWidth().padding(end = 4.dp),
                    horizontalArrangement = Arrangement.End,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    TextButton(
                        onClick = {
                            val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
                            cm?.setPrimaryClip(ClipData.newPlainText("JeekPhoto 移动诊断", copyPayload))
                            Toast.makeText(context, "已复制诊断信息", Toast.LENGTH_SHORT).show()
                        },
                        contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp),
                    ) {
                        Icon(Icons.Default.ContentCopy, contentDescription = null, modifier = Modifier.size(14.dp))
                        Text("复制", modifier = Modifier.padding(start = 4.dp))
                    }
                    TextButton(
                        onClick = onOpenSheet,
                        contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp),
                        modifier = Modifier.testTag("moveBannerOpenQueue"),
                    ) { Text("查看队列") }
                }
            }
        } else {
            Column(Modifier.fillMaxWidth().padding(start = 12.dp, end = 6.dp, top = 8.dp, bottom = 8.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                    Icon(icon, contentDescription = null, tint = contentColor, modifier = Modifier.size(18.dp))
                    Column(Modifier.weight(1f).padding(start = 4.dp)) {
                        Text(title, style = MaterialTheme.typography.bodySmall, color = contentColor, maxLines = 2, overflow = TextOverflow.Ellipsis)
                        subtitle?.let {
                            Text(it, style = MaterialTheme.typography.labelSmall, color = contentColor.copy(alpha = 0.85f), maxLines = 2, overflow = TextOverflow.Ellipsis)
                        }
                    }
                    when {
                        paused && backgroundJobs.isNotEmpty() -> {
                            TextButton(
                                onClick = onResume,
                                modifier = Modifier.testTag("resumeMoveQueue"),
                            ) { Text("继续") }
                            TextButton(
                                onClick = onOpenSheet,
                                modifier = Modifier.testTag("moveBannerOpenQueue"),
                            ) { Text("队列") }
                        }
                        running != null || queuedCount > 0 -> {
                            TextButton(
                                onClick = onPause,
                                modifier = Modifier.testTag("pauseMoveQueue"),
                            ) { Text("暂停") }
                            TextButton(
                                onClick = onOpenSheet,
                                modifier = Modifier.testTag("moveBannerOpenQueue"),
                            ) { Text("队列") }
                        }
                        awaitingDelete != null -> {
                            if (canOfferSilentDeletePermission) {
                                TextButton(
                                    onClick = onOpenSilentDeleteSettings,
                                    modifier = Modifier.testTag("moveBannerGrantSilentDelete"),
                                ) { Text("去开启") }
                            }
                            TextButton(
                                onClick = { onConfirmDelete(awaitingDelete) },
                                modifier = Modifier.testTag("moveBannerConfirmDelete"),
                            ) { Text("确认删除") }
                        }
                        waitingWifiCount > 0 -> {
                            TextButton(
                                onClick = onPause,
                                modifier = Modifier.testTag("pauseMoveQueue"),
                            ) { Text("暂停") }
                            TextButton(
                                onClick = onOpenSheet,
                                modifier = Modifier.testTag("moveBannerOpenQueue"),
                            ) { Text("队列") }
                        }
                        else -> IconButton(
                            onClick = onDismissCompleted,
                            modifier = Modifier.size(32.dp).testTag("dismissCompletedMoves"),
                        ) {
                            Icon(Icons.Default.Close, "关闭提示", tint = contentColor, modifier = Modifier.size(16.dp))
                        }
                    }
                }
                if (progress != null) {
                    LinearProgressIndicator(
                        progress = { progress.coerceIn(0f, 1f) },
                        modifier = Modifier.fillMaxWidth().padding(top = 6.dp, end = 6.dp),
                    )
                }
            }
        }
    }
}

private data class BannerModel(
    val icon: androidx.compose.ui.graphics.vector.ImageVector,
    val title: String,
    val subtitle: String?,
    val progress: Float?,
    val container: androidx.compose.ui.graphics.Color,
    val content: androidx.compose.ui.graphics.Color,
)

@Composable
internal fun MoveQueueSheetContent(
    jobs: List<MoveJob>,
    paused: Boolean,
    canOfferSilentDeletePermission: Boolean,
    onPause: () -> Unit,
    onResume: () -> Unit,
    onOpenSilentDeleteSettings: () -> Unit,
    onStartNow: (MoveJob) -> Unit,
    onRetry: (MoveJob) -> Unit,
    onCancel: (MoveJob) -> Unit,
    onConfirmDelete: (MoveJob) -> Unit,
    onKeepOriginals: (MoveJob) -> Unit,
    onDismissCompleted: () -> Unit,
) {
    Column(
        modifier = Modifier
            .fillMaxWidth()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = 20.dp)
            .navigationBarsPadding()
            .padding(bottom = 24.dp)
            .testTag("moveQueueSheet"),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween,
        ) {
            Text("后台移动队列", style = MaterialTheme.typography.titleLarge)
            Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                if (jobs.any { it.isInBackground }) {
                    TextButton(
                        onClick = if (paused) onResume else onPause,
                        modifier = Modifier.testTag("sheetTogglePauseMoveQueue"),
                    ) { Text(if (paused) "继续" else "暂停") }
                }
                if (jobs.any { it.status == MoveJobStatus.COMPLETED }) {
                    TextButton(onClick = onDismissCompleted) { Text("清除已完成") }
                }
            }
        }
        if (jobs.isEmpty()) {
            Text("当前没有后台移动任务。", color = MaterialTheme.colorScheme.onSurfaceVariant)
            return@Column
        }
        jobs.forEachIndexed { index, job ->
            if (index > 0) HorizontalDivider()
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween,
                ) {
                    Text(
                        job.targetPath,
                        style = MaterialTheme.typography.titleSmall,
                        modifier = Modifier.weight(1f),
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                    Text(
                        if (paused && job.isInBackground) "已暂停" else statusLabel(job.status),
                        style = MaterialTheme.typography.labelMedium,
                        color = if (job.status == MoveJobStatus.FAILED) MaterialTheme.colorScheme.error
                        else MaterialTheme.colorScheme.primary,
                    )
                }
                Text(
                    buildString {
                        append("已上传 ${job.uploadedCount} / ${job.totalCount} 张")
                        if (job.deletedCount > 0) append(" · 已清理 ${job.deletedCount} 张")
                        if (job.currentFile.isNotBlank()) append(" · ${job.currentFile}")
                    },
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                job.error?.let { errText ->
                    if (job.status == MoveJobStatus.FAILED || '\n' in errText) {
                        val lines = errText.split('\n', limit = 2)
                        DiagnosticErrorCard(
                            summary = lines[0],
                            details = lines.getOrNull(1),
                        )
                    } else {
                        Text(
                            errText,
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                }
                if (job.status == MoveJobStatus.RUNNING && job.totalCount > 0) {
                    LinearProgressIndicator(
                        progress = { (job.uploadedCount.toFloat() / job.totalCount).coerceIn(0f, 1f) },
                        modifier = Modifier.fillMaxWidth().padding(top = 2.dp),
                    )
                }
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    when (job.status) {
                        MoveJobStatus.WAITING_WIFI -> {
                            TextButton(onClick = { onStartNow(job) }, modifier = Modifier.testTag("queueStartNow_${job.id}")) { Text("立即开始") }
                            TextButton(onClick = { onCancel(job) }) { Text("取消") }
                        }
                        MoveJobStatus.QUEUED, MoveJobStatus.RUNNING -> {
                            TextButton(onClick = { onCancel(job) }) { Text("取消") }
                        }
                        MoveJobStatus.AWAITING_DELETE -> {
                            if (canOfferSilentDeletePermission) {
                                TextButton(onClick = onOpenSilentDeleteSettings) { Text("去开启权限") }
                            }
                            TextButton(onClick = { onConfirmDelete(job) }) { Text("确认删除原图") }
                            TextButton(onClick = { onKeepOriginals(job) }) { Text("保留手机原图") }
                        }
                        MoveJobStatus.FAILED -> {
                            TextButton(onClick = { onRetry(job) }) { Text("重试") }
                            TextButton(onClick = { onCancel(job) }) { Text("取消") }
                        }
                        MoveJobStatus.COMPLETED -> {
                            TextButton(onClick = { onCancel(job) }) { Text("移除") }
                        }
                    }
                }
            }
        }
    }
}

private fun statusLabel(status: MoveJobStatus): String = when (status) {
    MoveJobStatus.WAITING_WIFI -> "等待 Wi-Fi"
    MoveJobStatus.QUEUED -> "排队中"
    MoveJobStatus.RUNNING -> "移动中"
    MoveJobStatus.AWAITING_DELETE -> "待删除原图"
    MoveJobStatus.FAILED -> "失败"
    MoveJobStatus.COMPLETED -> "已完成"
}
