package com.tinyfish.jeekphoto.ui

import android.widget.Toast
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.LifecycleResumeEffect
import com.tinyfish.jeekphoto.update.AppUpdater
import com.tinyfish.jeekphoto.update.UpdateState
import kotlinx.coroutines.launch

/** Checks for an app update once per run and walks the user through installing it. */
@Composable
fun UpdatePrompt() {
    val context = LocalContext.current
    val connection = LocalConnection.current
    val state by AppUpdater.state.collectAsState()
    val scope = rememberCoroutineScope()

    // At start and whenever the app comes back to the foreground (throttled in check()).
    LifecycleResumeEffect(connection) {
        val job = scope.launch { AppUpdater.check(context, connection, manual = false) }
        onPauseOrDispose { job.cancel() }
    }

    when (val s = state) {
        is UpdateState.Available -> AlertDialog(
            onDismissRequest = AppUpdater::dismiss,
            title = { Text("发现新版本") },
            text = {
                Text("发现新版本 v${s.release.versionCode}（当前 v${AppUpdater.currentVersion}），" +
                    "大小 ${"%.1f".format(s.release.propertySize / 1024.0 / 1024.0)} MB。现在更新吗？" +
                    "更新后应用可能关闭，请重新打开。")
            },
            confirmButton = {
                TextButton(onClick = { scope.launch { AppUpdater.download(context, connection, s.release) } }) { Text("更新") }
            },
            dismissButton = { TextButton(onClick = AppUpdater::dismiss) { Text("以后") } },
        )
        is UpdateState.Downloading -> AlertDialog(
            onDismissRequest = {},
            title = { Text("正在下载新版本") },
            text = {
                Column {
                    LinearProgressIndicator(progress = { s.progress }, modifier = Modifier.fillMaxWidth())
                    Text("${(s.progress * 100).toInt()}%", modifier = Modifier.padding(top = 8.dp))
                }
            },
            confirmButton = {},
        )
        is UpdateState.NeedsPermission -> AlertDialog(
            onDismissRequest = AppUpdater::dismiss,
            title = { Text("需要安装权限") },
            text = { Text("请在打开的设置页里允许 JeekPhoto 安装应用，然后回来点“安装”。") },
            confirmButton = { TextButton(onClick = { scope.launch { AppUpdater.install(context, s.file) } }) { Text("安装") } },
            dismissButton = { TextButton(onClick = AppUpdater::dismiss) { Text("取消") } },
        )
        is UpdateState.Installing -> AlertDialog(
            onDismissRequest = {},
            title = { Text(if (s.awaitingConfirmation) "等待系统安装确认" else "正在安装更新") },
            text = { Text("更新后应用可能关闭，请重新打开。系统要求确认时，请在安装界面继续。") },
            confirmButton = {},
            dismissButton = {
                if (s.sessionId != null) {
                    TextButton(onClick = { AppUpdater.cancelInstall(context) }) { Text("取消更新") }
                }
            },
        )
        is UpdateState.Failed -> AlertDialog(
            onDismissRequest = AppUpdater::dismiss,
            title = { Text("更新失败") },
            text = {
                if (!s.details.isNullOrBlank()) {
                    DiagnosticErrorCard(
                        summary = s.message,
                        details = s.details,
                        summaryTestTag = "updateErrorSummary",
                        detailsTestTag = "updateErrorDetails",
                        copyTestTag = "updateErrorCopy",
                    )
                } else {
                    Text(s.message)
                }
            },
            confirmButton = { TextButton(onClick = AppUpdater::dismiss) { Text("确定") } },
        )
        UpdateState.UpToDate -> LaunchedEffect(Unit) {
            Toast.makeText(context, "已是最新版本 ${AppUpdater.currentVersion}", Toast.LENGTH_SHORT).show()
            AppUpdater.dismiss()
        }
        UpdateState.Idle, UpdateState.Checking -> Unit
    }
}
