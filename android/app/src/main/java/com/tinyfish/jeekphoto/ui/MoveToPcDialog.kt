package com.tinyfish.jeekphoto.ui

import android.Manifest
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.SuggestionChip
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
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.tinyfish.jeekphoto.data.LocalPhoto
import com.tinyfish.jeekphoto.data.buildMoveFolderName
import com.tinyfish.jeekphoto.data.defaultsForMove
import com.tinyfish.jeekphoto.data.samplePhotoCoordinates
import com.tinyfish.jeekphoto.data.validateMoveFolderName
import com.tinyfish.jeekphoto.data.validateMoveYear
import com.tinyfish.jeekphoto.net.ServerConnection
import java.util.Locale

internal data class MoveProgressState(
    val done: Int,
    val total: Int,
    val currentFile: String,
    val targetPath: String,
)

@Composable
internal fun MoveToPcConfirmDialog(
    photos: List<LocalPhoto>,
    connection: ServerConnection,
    onDismiss: () -> Unit,
    onConfirm: (year: String, folderName: String) -> Unit,
) {
    val context = LocalContext.current
    val locale = LocalConfiguration.current.locales[0] ?: Locale.getDefault()
    val defaults = remember(photos) { defaultsForMove(photos) }

    var year by remember(photos) { mutableStateOf(defaults.year) }
    var location by remember(photos) { mutableStateOf("") }
    var note by remember(photos) { mutableStateOf("") }
    var folderName by remember(photos) { mutableStateOf(buildMoveFolderName(defaults.datePrefix, "", "")) }
    var locationEdited by remember(photos) { mutableStateOf(false) }
    var folderEdited by remember(photos) { mutableStateOf(false) }

    var locationRevision by remember(photos) { mutableIntStateOf(0) }
    var locationPermissionNeeded by remember(photos) { mutableStateOf(false) }
    var lookingUpPlace by remember(photos) { mutableStateOf(true) }
    var detectedFullPlace by remember(photos) { mutableStateOf<String?>(null) }
    var existingFolders by remember(photos) { mutableStateOf<List<String>>(emptyList()) }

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
        if (place != null && !locationEdited && !folderEdited) {
            location = place.shortPlace
            folderName = buildMoveFolderName(defaults.datePrefix, place.shortPlace, note)
        }
        lookingUpPlace = false
    }

    // Query existing PC folders under the chosen year matching this date prefix.
    LaunchedEffect(year, defaults.datePrefix, connection) {
        val validYear = year.trim()
        if (validateMoveYear(validYear) != null) {
            existingFolders = emptyList()
            return@LaunchedEffect
        }
        val prefix = defaults.datePrefix.take(4).takeIf { it.length == 4 && it.all(Char::isDigit) }
        existingFolders = runCatching {
            val response = connection.imports.getImportFolders(validYear, prefix)
            if (response.isSuccessful) response.body()?.existingFolders.orEmpty() else emptyList()
        }.getOrDefault(emptyList())
    }

    val yearError = validateMoveYear(year)
    val folderError = validateMoveFolderName(folderName)
    val trimmedYear = year.trim()
    val trimmedFolder = folderName.trim()
    val matchesExisting = existingFolders.any { it.equals(trimmedFolder, ignoreCase = true) }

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

                if (existingFolders.isNotEmpty()) {
                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Text(
                            "电脑已有同日目录（点击选用）",
                            style = MaterialTheme.typography.labelMedium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(6.dp),
                        ) {
                            existingFolders.forEach { existing ->
                                SuggestionChip(
                                    onClick = {
                                        folderName = existing
                                        folderEdited = true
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

                OutlinedTextField(
                    value = location,
                    onValueChange = {
                        location = it
                        locationEdited = true
                        folderName = buildMoveFolderName(defaults.datePrefix, it, note)
                    },
                    label = { Text("地点") },
                    placeholder = { Text(if (lookingUpPlace) "正在识别拍摄地点…" else "可选，例如 成都") },
                    supportingText = detectedFullPlace?.let { full ->
                        { Text("识别到：$full", maxLines = 2, overflow = TextOverflow.Ellipsis) }
                    },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth().testTag("moveLocationInput"),
                )

                OutlinedTextField(
                    value = note,
                    onValueChange = {
                        note = it
                        folderName = buildMoveFolderName(defaults.datePrefix, location, it)
                    },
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
                        value = year,
                        onValueChange = { if (it.length <= 4) year = it },
                        label = { Text("年份") },
                        singleLine = true,
                        isError = yearError != null,
                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                        modifier = Modifier.width(88.dp).testTag("moveYearInput"),
                    )
                    OutlinedTextField(
                        value = folderName,
                        onValueChange = {
                            folderName = it
                            folderEdited = true
                        },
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
                    "上传并校验完成后，将删除手机上的这 ${photos.size} 张原图。",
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
internal fun MoveToPcProgressDialog(
    progress: MoveProgressState,
    onCancel: () -> Unit,
) {
    AlertDialog(
        onDismissRequest = {},
        title = { Text("正在移动到电脑…") },
        text = {
            Column(
                modifier = Modifier.fillMaxWidth().testTag("moveToPcProgress"),
                verticalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                Text(
                    "目标目录：${progress.targetPath}",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis,
                )
                val fraction = if (progress.total > 0) (progress.done.toFloat() / progress.total).coerceIn(0f, 1f) else 0f
                LinearProgressIndicator(progress = { fraction }, modifier = Modifier.fillMaxWidth())
                Text(
                    "${progress.done} / ${progress.total}",
                    style = MaterialTheme.typography.bodyMedium,
                )
                if (progress.currentFile.isNotBlank()) {
                    Text(
                        progress.currentFile,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                }
            }
        },
        confirmButton = {},
        dismissButton = {
            TextButton(onClick = onCancel, modifier = Modifier.testTag("cancelMoveToPc")) { Text("取消") }
        },
    )
}
