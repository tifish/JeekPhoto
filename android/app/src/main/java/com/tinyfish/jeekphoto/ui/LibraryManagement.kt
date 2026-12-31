package com.tinyfish.jeekphoto.ui

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import com.tinyfish.jeekphoto.api.models.DeleteFolderResponse
import com.tinyfish.jeekphoto.api.models.DeleteMediaRequest
import com.tinyfish.jeekphoto.api.models.DeleteMediaResponse
import com.tinyfish.jeekphoto.api.models.FolderOption
import com.tinyfish.jeekphoto.api.models.FolderSummary
import com.tinyfish.jeekphoto.api.models.MoveFolderRequest
import com.tinyfish.jeekphoto.api.models.MoveMediaRequest
import com.tinyfish.jeekphoto.api.models.MoveMediaResponse
import com.tinyfish.jeekphoto.api.models.RenameFolderRequest
import com.tinyfish.jeekphoto.api.models.RenameMediaRequest
import com.tinyfish.jeekphoto.api.models.RenameMediaResponse
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import com.tinyfish.jeekphoto.util.HttpStatusException
import kotlinx.coroutines.CancellationException
import retrofit2.Response

/** Increments whenever a library rename, move, or delete succeeds so open lists reload. */
object LibraryChanges {
    var version by mutableIntStateOf(0)
        private set

    fun notifyChanged() {
        version++
    }
}

sealed interface LibraryResult<out T> {
    data class Ok<T>(val value: T) : LibraryResult<T>
    data class Error(val message: String, val details: String? = null) : LibraryResult<Nothing>
}

private fun <T> parseResponse(
    connection: ServerConnection,
    response: Response<T>,
    operation: String,
    method: String,
    path: String,
): LibraryResult<T> {
    if (response.isSuccessful) {
        val body = response.body()
        if (body != null) return LibraryResult.Ok(body)
    }
    val errText = runCatching { response.errorBody()?.string() }.getOrNull()
    val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail(errText)
    val ex = HttpStatusException(
        method = method,
        path = path,
        host = connection.activeHost,
        code = response.code(),
        serverDetail = detail,
        bodySnippet = snippet,
    )
    val diag = ErrorDiagnostics.format(
        operation = operation,
        error = ex,
        targetName = connection.config.serverName,
        host = connection.activeHost,
        network = connection.currentNetworkDescription(),
    )
    return LibraryResult.Error(diag.toCompactReport(320), diag.details)
}

private fun formatLibraryException(
    connection: ServerConnection,
    operation: String,
    e: Exception,
): LibraryResult.Error {
    val diag = ErrorDiagnostics.format(
        operation = operation,
        error = e,
        targetName = connection.config.serverName,
        host = connection.activeHost,
        network = connection.currentNetworkDescription(),
    )
    return LibraryResult.Error(diag.toCompactReport(320), diag.details)
}

suspend fun renameMediaOnServer(connection: ServerConnection, id: Long, newName: String): LibraryResult<RenameMediaResponse> = try {
    val result = parseResponse(connection, connection.media.renameMedia(id, RenameMediaRequest(newName)), "重命名媒体 #$id", "POST", "/api/v1/media/$id/rename")
    if (result is LibraryResult.Ok) {
        MediaUpdates.put(result.value.item)
        LibraryChanges.notifyChanged()
    }
    result
} catch (e: CancellationException) {
    throw e
} catch (e: Exception) {
    formatLibraryException(connection, "重命名媒体 #$id", e)
}

suspend fun moveMediaOnServer(
    connection: ServerConnection,
    ids: List<Long>,
    targetFolderId: Long?,
    targetRelativePath: String?,
): LibraryResult<MoveMediaResponse> = try {
    val result = parseResponse(
        connection,
        connection.media.moveMedia(MoveMediaRequest(ids = ids, targetFolderId = targetFolderId, targetRelativePath = targetRelativePath)),
        "移动 ${ids.size} 项媒体",
        "POST",
        "/api/v1/media/move",
    )
    if (result is LibraryResult.Ok) LibraryChanges.notifyChanged()
    result
} catch (e: CancellationException) {
    throw e
} catch (e: Exception) {
    formatLibraryException(connection, "移动 ${ids.size} 项媒体", e)
}

suspend fun deleteMediaOnServer(connection: ServerConnection, ids: List<Long>): LibraryResult<DeleteMediaResponse> = try {
    val result = parseResponse(connection, connection.media.deleteMedia(DeleteMediaRequest(ids = ids)), "删除 ${ids.size} 项媒体", "POST", "/api/v1/media/delete")
    if (result is LibraryResult.Ok) LibraryChanges.notifyChanged()
    result
} catch (e: CancellationException) {
    throw e
} catch (e: Exception) {
    formatLibraryException(connection, "删除 ${ids.size} 项媒体", e)
}

suspend fun renameFolderOnServer(connection: ServerConnection, id: Long, newName: String): LibraryResult<FolderSummary> = try {
    val result = parseResponse(connection, connection.folders.renameFolder(id, RenameFolderRequest(newName)), "重命名文件夹 #$id", "POST", "/api/v1/folders/$id/rename")
    if (result is LibraryResult.Ok) LibraryChanges.notifyChanged()
    result
} catch (e: CancellationException) {
    throw e
} catch (e: Exception) {
    formatLibraryException(connection, "重命名文件夹 #$id", e)
}

suspend fun moveFolderOnServer(
    connection: ServerConnection,
    id: Long,
    targetParentFolderId: Long?,
    targetParentPath: String?,
): LibraryResult<FolderSummary> = try {
    val result = parseResponse(
        connection,
        connection.folders.moveFolder(id, MoveFolderRequest(targetParentFolderId = targetParentFolderId, targetParentPath = targetParentPath)),
        "移动文件夹 #$id",
        "POST",
        "/api/v1/folders/$id/move",
    )
    if (result is LibraryResult.Ok) LibraryChanges.notifyChanged()
    result
} catch (e: CancellationException) {
    throw e
} catch (e: Exception) {
    formatLibraryException(connection, "移动文件夹 #$id", e)
}

suspend fun deleteFolderOnServer(connection: ServerConnection, id: Long): LibraryResult<DeleteFolderResponse> = try {
    val result = parseResponse(connection, connection.folders.deleteFolder(id), "删除文件夹 #$id", "DELETE", "/api/v1/folders/$id")
    if (result is LibraryResult.Ok) LibraryChanges.notifyChanged()
    result
} catch (e: CancellationException) {
    throw e
} catch (e: Exception) {
    formatLibraryException(connection, "删除文件夹 #$id", e)
}

@Composable
fun RenameDialog(
    title: String,
    label: String,
    initial: String,
    onDismiss: () -> Unit,
    onConfirm: (String) -> Unit,
) {
    var text by remember(initial) { mutableStateOf(initial) }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(title) },
        text = {
            OutlinedTextField(
                value = text,
                onValueChange = { text = it },
                label = { Text(label) },
                singleLine = true,
                modifier = Modifier.fillMaxWidth().testTag("renameInput"),
            )
        },
        confirmButton = {
            TextButton(
                onClick = { onConfirm(text.trim()) },
                enabled = text.isNotBlank() && text.trim() != initial,
                modifier = Modifier.testTag("confirmRename"),
            ) { Text("确定") }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text("取消") } },
    )
}

@Composable
fun DeleteConfirmDialog(
    title: String,
    message: String,
    onDismiss: () -> Unit,
    onConfirm: () -> Unit,
) {
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(title) },
        text = { Text(message) },
        confirmButton = {
            TextButton(onClick = onConfirm, modifier = Modifier.testTag("confirmLibraryDelete")) {
                Text("移入回收站", color = MaterialTheme.colorScheme.error)
            }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text("取消") } },
    )
}

@Composable
fun MoveFolderPickerDialog(
    title: String,
    connection: ServerConnection,
    initialPath: String = "",
    excludeSubtreeId: Long? = null,
    onDismiss: () -> Unit,
    onConfirm: (targetFolderId: Long?, targetRelativePath: String?) -> Unit,
) {
    val allFolders by produceState<List<FolderOption>?>(null, connection) {
        value = runCatching { connection.folders.listAllFolders().body()?.folders }.getOrNull() ?: emptyList()
    }
    var pathInput by remember(initialPath) { mutableStateOf(initialPath) }
    var filter by remember { mutableStateOf("") }

    val available = remember(allFolders, excludeSubtreeId) {
        val list = allFolders ?: return@remember emptyList()
        if (excludeSubtreeId == null) return@remember list
        val byParent = list.groupBy { it.parentId }
        val excluded = HashSet<Long>()
        val stack = ArrayDeque<Long>()
        stack.add(excludeSubtreeId)
        while (stack.isNotEmpty()) {
            val id = stack.removeLast()
            if (excluded.add(id)) {
                byParent[id]?.forEach { stack.add(it.id) }
            }
        }
        list.filter { it.id !in excluded }
    }
    val filtered = remember(available, filter) {
        val q = filter.trim()
        if (q.isEmpty()) available
        else available.filter {
            it.relPath.contains(q, ignoreCase = true) || it.name.contains(q, ignoreCase = true) || it.title.contains(q, ignoreCase = true)
        }
    }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(title) },
        text = {
            Column(Modifier.fillMaxWidth()) {
                OutlinedTextField(
                    value = pathInput,
                    onValueChange = { pathInput = it },
                    label = { Text("目标路径（留空为根目录）") },
                    placeholder = { Text("例如 2026/0808.旅行") },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth().testTag("moveTargetPathInput"),
                )
                OutlinedTextField(
                    value = filter,
                    onValueChange = { filter = it },
                    label = { Text("筛选已有文件夹") },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth().padding(top = 8.dp),
                )
                if (allFolders == null) {
                    CircularProgressIndicator(Modifier.padding(16.dp))
                } else {
                    LazyColumn(Modifier.fillMaxWidth().heightIn(max = 240.dp).padding(top = 8.dp)) {
                        items(filtered, key = { it.id }) { folder ->
                            val display = folder.relPath.ifEmpty { "（根目录）" }
                            Text(
                                text = display,
                                style = MaterialTheme.typography.bodyMedium,
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .clickable { pathInput = folder.relPath }
                                    .padding(vertical = 10.dp, horizontal = 4.dp),
                            )
                            HorizontalDivider()
                        }
                    }
                }
            }
        },
        confirmButton = {
            TextButton(
                onClick = {
                    val normalized = pathInput.trim().replace('\\', '/').trim('/')
                    val exact = available.firstOrNull { it.relPath.equals(normalized, ignoreCase = true) }
                    if (exact != null) onConfirm(exact.id, null)
                    else onConfirm(null, normalized)
                },
                modifier = Modifier.testTag("confirmMove"),
            ) { Text("移动") }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text("取消") } },
    )
}
