package com.tinyfish.jeekphoto.ui

import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.size
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Image
import androidx.compose.material.icons.filled.PhotoLibrary
import androidx.compose.material.icons.filled.QrCodeScanner
import androidx.compose.material.icons.filled.WifiFind
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Scaffold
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
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextAlign
import com.tinyfish.jeekphoto.R
import androidx.compose.ui.unit.dp
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import com.tinyfish.jeekphoto.data.QrImageDecoder
import com.tinyfish.jeekphoto.net.LOCAL_NETWORK_PERMISSION
import com.tinyfish.jeekphoto.net.hasLocalNetworkPermission
import com.tinyfish.jeekphoto.util.DiagnosticError
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/** Pairs by scanning the QR code with the camera, or by reading it from a picture (a forwarded screenshot). */
@Composable
fun PairScreen(busy: Boolean, error: DiagnosticError?, onScanned: (String) -> Unit, onOpenLocalPhotos: () -> Unit) {
    val app = com.tinyfish.jeekphoto.JeekPhotoApp.instance
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val ignoredServers by app.settings.ignoredLanServers.collectAsState(initial = emptyList())
    val lanScanning by app.lanPairing.isScanning.collectAsState()
    val lanScanMessage by app.lanPairing.lastScanMessage.collectAsState()
    var reading by remember { mutableStateOf(false) }
    var imageError by remember { mutableStateOf<String?>(null) }

    val scanner = rememberLauncherForActivityResult(ScanContract()) { result ->
        result.contents?.let(onScanned)
    }
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.PickVisualMedia()) { uri ->
        if (uri == null) return@rememberLauncherForActivityResult
        reading = true
        imageError = null
        scope.launch {
            val text = withContext(Dispatchers.Default) { runCatching { QrImageDecoder.decode(context, uri) }.getOrNull() }
            reading = false
            if (text == null) imageError = "没有在这张图片里找到二维码，请换一张更清晰的截图。" else onScanned(text)
        }
    }

    Scaffold(bottomBar = {
        Box(
            Modifier.fillMaxWidth().navigationBarsPadding().padding(16.dp),
            contentAlignment = Alignment.Center,
        ) {
            OutlinedButton(onClick = onOpenLocalPhotos, modifier = Modifier.testTag("openLocalPhotos")) {
                Icon(Icons.Default.PhotoLibrary, contentDescription = null)
                Text("  手机照片")
            }
        }
    }) { padding ->
        Column(
            Modifier.fillMaxSize().padding(padding).padding(32.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.Center,
        ) {
            Icon(Icons.Default.PhotoLibrary, contentDescription = null, modifier = Modifier.size(72.dp), tint = MaterialTheme.colorScheme.primary)
            Spacer(Modifier.height(16.dp))
            Text(stringResource(R.string.app_name), style = MaterialTheme.typography.headlineMedium)
            Spacer(Modifier.height(8.dp))
            Text(
                "在电脑的极客相册托盘菜单里选“配对手机”，然后扫描显示的二维码；也可以选一张二维码的截图。",
                textAlign = TextAlign.Center,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            Spacer(Modifier.height(32.dp))
            if (busy || reading) {
                CircularProgressIndicator()
                Spacer(Modifier.height(8.dp))
                Text(if (reading) "正在识别图片…" else "正在配对…")
            } else {
                Button(onClick = {
                    scanner.launch(
                        ScanOptions()
                            .setDesiredBarcodeFormats(ScanOptions.QR_CODE)
                            .setPrompt("扫描电脑上显示的配对二维码")
                            .setBeepEnabled(false)
                            .setOrientationLocked(false)
                    )
                }, modifier = Modifier.testTag("scanButton")) {
                    Icon(Icons.Default.QrCodeScanner, contentDescription = null)
                    Text("  扫码配对")
                }
                Spacer(Modifier.height(12.dp))
                OutlinedButton(
                    onClick = { picker.launch(PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageOnly)) },
                    modifier = Modifier.testTag("pickImageButton"),
                ) {
                    Icon(Icons.Default.Image, contentDescription = null)
                    Text("  从图片识别")
                }
                Spacer(Modifier.height(12.dp))
                var pendingLanAction by remember { mutableStateOf<(() -> Unit)?>(null) }
                val localNetworkLauncher = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
                    val action = pendingLanAction
                    pendingLanAction = null
                    if (allowed || hasLocalNetworkPermission(context)) {
                        action?.invoke()
                    }
                }
                fun runWithLocalNetworkPermission(action: () -> Unit) {
                    if (hasLocalNetworkPermission(context)) {
                        action()
                    } else {
                        pendingLanAction = action
                        localNetworkLauncher.launch(LOCAL_NETWORK_PERMISSION)
                    }
                }
                TextButton(
                    enabled = !lanScanning,
                    onClick = { runWithLocalNetworkPermission { app.lanPairing.scanManually() } },
                    modifier = Modifier.testTag("pairScreenScanLan"),
                ) {
                    Icon(Icons.Default.WifiFind, contentDescription = null)
                    Text(if (lanScanning) "  正在搜索局域网电脑…" else "  搜索局域网电脑")
                }
                if (ignoredServers.isNotEmpty()) {
                    TextButton(
                        enabled = !lanScanning,
                        onClick = { runWithLocalNetworkPermission { app.lanPairing.resetIgnoredAndRescan() } },
                        modifier = Modifier.testTag("pairScreenResetIgnored"),
                    ) {
                        Text("已忽略 ${ignoredServers.size} 台电脑 · 重新询问")
                    }
                }
            }
            val imgErr = imageError
            when {
                imgErr != null -> {
                    Spacer(Modifier.height(16.dp))
                    Text(imgErr, color = MaterialTheme.colorScheme.error, textAlign = TextAlign.Center)
                }
                error != null -> {
                    Spacer(Modifier.height(16.dp))
                    DiagnosticErrorCard(
                        summary = error.summary,
                        details = error.details,
                        summaryTestTag = "pairErrorSummary",
                        detailsTestTag = "pairErrorDetails",
                        copyTestTag = "pairErrorCopy",
                    )
                }
                lanScanMessage != null -> {
                    Spacer(Modifier.height(16.dp))
                    val lines = lanScanMessage!!.split('\n', limit = 2)
                    if (lines.size == 2) {
                        DiagnosticErrorCard(summary = lines[0], details = lines[1])
                    } else {
                        Text(lanScanMessage!!, color = MaterialTheme.colorScheme.error, textAlign = TextAlign.Center)
                    }
                }
            }
        }
    }
}
