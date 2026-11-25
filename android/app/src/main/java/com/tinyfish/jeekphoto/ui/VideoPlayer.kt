package com.tinyfish.jeekphoto.ui

import android.net.Uri
import android.view.LayoutInflater
import androidx.annotation.OptIn
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.media3.common.MediaItem as ExoMediaItem
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.okhttp.OkHttpDataSource
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory
import androidx.media3.ui.PlayerView
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.R
import com.tinyfish.jeekphoto.api.infrastructure.Serializer
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.api.models.VideoState
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import okhttp3.Request

private sealed interface VideoStatus {
    data object Checking : VideoStatus
    data class Converting(val progress: Double) : VideoStatus
    data object Ready : VideoStatus
    data class OfflineReady(val uri: Uri) : VideoStatus
    data class Failed(val message: String) : VideoStatus
}

/**
 * Plays a video from the offline store when kept on the phone, otherwise through the shared OkHttp
 * client (same pinned HTTP/2 connection and token). Videos the server has to convert first report
 * progress until they are ready.
 */
@OptIn(UnstableApi::class)
@Composable
fun VideoPlayer(item: MediaItem, modifier: Modifier = Modifier) {
    val connection = LocalConnection.current
    val context = LocalContext.current
    val offlineFile = remember(item.id, item.version) {
        JeekPhotoApp.instance.offline.videoFile(item.id, item.version)
    }
    val url = connection.videoUrl(item.id, item.version)
    var status by remember(item.id, item.version) {
        mutableStateOf<VideoStatus>(
            if (offlineFile.exists()) VideoStatus.OfflineReady(Uri.fromFile(offlineFile)) else VideoStatus.Checking,
        )
    }

    LaunchedEffect(item.id, item.version) {
        if (offlineFile.exists()) {
            status = VideoStatus.OfflineReady(Uri.fromFile(offlineFile))
            return@LaunchedEffect
        }
        while (true) {
            status = withContext(Dispatchers.IO) { check(connection.client, url) }
            if (status !is VideoStatus.Converting) break
            delay(2000)
        }
    }

    Box(modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
        when (val s = status) {
            VideoStatus.Checking -> CircularProgressIndicator()
            is VideoStatus.Converting -> Column(horizontalAlignment = Alignment.CenterHorizontally) {
                CircularProgressIndicator()
                Text("服务器正在转换视频格式… ${(s.progress * 100).toInt()}%", color = Color.White, modifier = Modifier.padding(top = 12.dp))
            }
            is VideoStatus.Failed -> Text("无法播放：${s.message}", color = Color.White, modifier = Modifier.padding(24.dp))
            is VideoStatus.OfflineReady -> {
                val player = remember(s.uri) {
                    ExoPlayer.Builder(context)
                        .build()
                        .apply {
                            setMediaItem(ExoMediaItem.fromUri(s.uri))
                            prepare()
                            playWhenReady = true
                        }
                }
                DisposableEffect(player) { onDispose { player.release() } }
                AndroidView(
                    factory = { (LayoutInflater.from(it).inflate(R.layout.player_view, null) as PlayerView).apply { this.player = player } },
                    modifier = Modifier.fillMaxSize().testTag("videoPlayer"),
                )
            }
            VideoStatus.Ready -> {
                val player = remember(item.id, item.version) {
                    ExoPlayer.Builder(context)
                        .setMediaSourceFactory(DefaultMediaSourceFactory(OkHttpDataSource.Factory(connection.client)))
                        .build()
                        .apply {
                            setMediaItem(ExoMediaItem.fromUri(url))
                            prepare()
                            playWhenReady = true
                        }
                }
                DisposableEffect(player) { onDispose { player.release() } }
                AndroidView(
                    factory = { (LayoutInflater.from(it).inflate(R.layout.player_view, null) as PlayerView).apply { this.player = player } },
                    modifier = Modifier.fillMaxSize().testTag("videoPlayer"),
                )
            }
        }
    }
}

/** Plays a local video URI (MediaStore or SAF document) inside the local gallery viewer. */
@OptIn(UnstableApi::class)
@Composable
fun LocalVideoPlayer(
    uri: Uri,
    isCurrent: Boolean,
    onControllerVisibilityChanged: (Boolean) -> Unit = {},
    modifier: Modifier = Modifier,
) {
    val context = LocalContext.current
    val player = remember(uri) {
        ExoPlayer.Builder(context)
            .build()
            .apply {
                setMediaItem(ExoMediaItem.fromUri(uri))
                prepare()
                playWhenReady = isCurrent
            }
    }
    LaunchedEffect(isCurrent) {
        if (!isCurrent && player.isPlaying) player.pause()
    }
    DisposableEffect(player) { onDispose { player.release() } }
    AndroidView(
        factory = {
            (LayoutInflater.from(it).inflate(R.layout.player_view, null) as PlayerView).apply {
                this.player = player
                setControllerVisibilityListener(PlayerView.ControllerVisibilityListener { visibility ->
                    onControllerVisibilityChanged(visibility == android.view.View.VISIBLE)
                })
            }
        },
        modifier = modifier.fillMaxSize().testTag("localVideoPlayer"),
    )
}

private fun check(client: okhttp3.OkHttpClient, url: String): VideoStatus = try {
    val request = Request.Builder().url(url).header("Range", "bytes=0-0").build()
    client.newCall(request).execute().use { response ->
        when (response.code) {
            200, 206 -> VideoStatus.Ready
            202 -> {
                val state = Serializer.kotlinxSerializationJson.decodeFromString(VideoState.serializer(), response.body.string())
                if (state.status.startsWith("failed")) VideoStatus.Failed(state.status.removePrefix("failed: "))
                else VideoStatus.Converting(state.progress)
            }
            else -> VideoStatus.Failed("HTTP ${response.code}")
        }
    }
} catch (e: Exception) {
    VideoStatus.Failed(e.message ?: e.toString())
}
