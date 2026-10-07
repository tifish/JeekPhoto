package com.tinyfish.jeekphoto.ui

import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Scaffold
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
import androidx.compose.ui.unit.dp
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.net.ConnectionState
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

private val CacheSizes = listOf(512, 1024, 2048, 4096, 8192)

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SettingsScreen(onBack: () -> Unit) {
    val app = JeekPhotoApp.instance
    val connection = LocalConnection.current
    val loader = LocalImageLoader.current
    val state by connection.state.collectAsState()
    val cacheMb by app.settings.cacheSizeMb.collectAsState(initial = 0)
    val scope = rememberCoroutineScope()
    var usedBytes by remember { mutableLongStateOf(0L) }
    var confirmUnpair by remember { mutableStateOf(false) }

    LaunchedEffect(cacheMb) { usedBytes = loader.diskCache?.size ?: 0 }

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text("设置") },
                navigationIcon = { IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回") } },
            )
        },
    ) { padding ->
        Column(Modifier.fillMaxSize().padding(padding).verticalScroll(rememberScrollState()).padding(16.dp)) {
            Text("服务器", style = MaterialTheme.typography.titleMedium)
            Text("名称：${connection.config.serverName}")
            Text(
                when (val s = state) {
                    is ConnectionState.Connected -> "已连接：${s.host}"
                    is ConnectionState.Offline -> s.reason
                    ConnectionState.Connecting -> "正在连接…"
                },
                modifier = Modifier.testTag("connectionText"),
            )
            Text("地址：${connection.config.hosts.joinToString("、")}", color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text("证书指纹：${connection.config.fingerprint.take(16)}…", color = MaterialTheme.colorScheme.onSurfaceVariant)

            HorizontalDivider(Modifier.padding(vertical = 16.dp))
            Text("自动缓存", style = MaterialTheme.typography.titleMedium)
            Text("看过的缩略图和大图保存在手机上，超过上限时先删最久没看的。已用 ${usedBytes / 1024 / 1024} MB。",
                color = MaterialTheme.colorScheme.onSurfaceVariant)
            CacheSizes.forEach { size ->
                Row(
                    Modifier.fillMaxWidth().selectable(selected = cacheMb == size, onClick = {
                        scope.launch {
                            app.settings.setCacheSizeMb(size)
                            app.rebuildImageLoader(size)
                        }
                    }),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    RadioButton(selected = cacheMb == size, onClick = null)
                    Text(if (size >= 1024) "${size / 1024} GB" else "$size MB", Modifier.padding(start = 8.dp))
                }
            }
            OutlinedButton(onClick = {
                scope.launch {
                    withContext(Dispatchers.IO) { loader.diskCache?.clear() }
                    loader.memoryCache?.clear()
                    usedBytes = 0
                }
            }) { Text("清空自动缓存") }

            HorizontalDivider(Modifier.padding(vertical = 16.dp))
            Text("配对", style = MaterialTheme.typography.titleMedium)
            Text("设备编号：${connection.config.deviceId}", color = MaterialTheme.colorScheme.onSurfaceVariant)
            OutlinedButton(onClick = { confirmUnpair = true }, modifier = Modifier.testTag("unpairButton")) { Text("取消配对") }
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
