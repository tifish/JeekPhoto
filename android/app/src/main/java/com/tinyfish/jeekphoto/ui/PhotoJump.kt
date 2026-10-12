package com.tinyfish.jeekphoto.ui

import android.widget.Toast
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.runtime.staticCompositionLocalOf
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.data.HomeTab
import com.tinyfish.jeekphoto.net.ServerConnection
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

/** Where a long-pressed photo can be shown among its neighbours. */
enum class JumpTarget { FOLDER, TIMELINE }

/** Opens the folder or the timeline at a photo; provided by the app root. */
val LocalPhotoJump = staticCompositionLocalOf<(MediaItem, JumpTarget) -> Unit> { { _, _ -> } }

/**
 * A photo to show in the folder or timeline being opened. The grid scrolls to it once its items
 * are loaded, [take]s it, and the cell is marked for a moment so the eye finds it.
 */
object PhotoJump {
    var pending by mutableStateOf<Pair<MediaItem, JumpTarget>?>(null)
        private set

    /** The photo just jumped to, marked in its grid for a moment. */
    var highlight by mutableStateOf<Long?>(null)
        private set

    fun pendingFor(target: JumpTarget): MediaItem? = pending?.takeIf { it.second == target }?.first

    fun take(item: MediaItem) {
        if (pending?.first?.id != item.id) return
        pending = null
        highlight = item.id
        JeekPhotoApp.instance.scope.launch(Dispatchers.Main) {
            delay(2000)
            if (highlight == item.id) highlight = null
        }
    }

    /**
     * Folder: looks up the photo's folder, then [openFolder]. Timeline: switches to the timeline
     * tab and [goHome]. Either way the favorites filter is turned off when it would hide the photo.
     */
    fun start(item: MediaItem, target: JumpTarget, connection: ServerConnection, openFolder: (Long) -> Unit, goHome: () -> Unit) {
        val app = JeekPhotoApp.instance
        app.scope.launch(Dispatchers.Main) {
            when (target) {
                JumpTarget.FOLDER -> {
                    val detail = runCatching { connection.media.getMedia(item.id).body() }.getOrNull()
                    if (detail == null) {
                        Toast.makeText(app, "找不到这张照片所在的文件夹", Toast.LENGTH_SHORT).show()
                        return@launch
                    }
                    if (Favorites.only && !Favorites.isFavorite(item)) Favorites.only = false
                    pending = item to target
                    openFolder(detail.folderId)
                }
                JumpTarget.TIMELINE -> {
                    if (Favorites.only && !Favorites.isFavorite(item)) Favorites.only = false
                    pending = item to target
                    app.settings.setLastTab(HomeTab.TIMELINE)
                    goHome()
                }
            }
        }
    }
}
