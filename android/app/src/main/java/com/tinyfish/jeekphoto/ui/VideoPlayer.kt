package com.tinyfish.jeekphoto.ui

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
import com.tinyfish.jeekphoto.R
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.api.models.VideoState
import com.tinyfish.jeekphoto.api.infrastructure.Serializer
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import okhttp3.Request

private sealed interface VideoStatus {
    data object Checking : VideoStatus
    data class Converting(val progress: Double) : VideoStatus
    data object Ready : VideoStatus
    data class Failed(val message: String) : VideoStatus
}

/**
 * Plays a video through the shared OkHttp client (same pinned HTTP/2 connection and token).
 * Videos the server has to convert first report progress until they are ready.
 */
@OptIn(UnstableApi::class)
@Composable
fun VideoPlayer(item: MediaItem, modifier: Modifier = Modifier) {
    val connection = LocalConnection.current
    val context = LocalContext.current
    val url = connection.videoUrl(item.id, item.version)
    var status by remember(item.id) { mutableStateOf<VideoStatus>(VideoStatus.Checking) }

    LaunchedEffect(item.id) {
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
            VideoStatus.Ready -> {
                val player = remember(item.id) {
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
