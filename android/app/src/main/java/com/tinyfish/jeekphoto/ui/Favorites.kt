package com.tinyfish.jeekphoto.ui

import android.widget.Toast
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.FavoriteRequest
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.net.ServerConnection
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch

/**
 * Favorites are kept on the server, shared by every phone. Lists loaded before a change still
 * hold the old flag, so the changes made in this session override it; lists showing only
 * favorites reload when [changes] moved on since they were loaded.
 */
object Favorites {
    /** Folders and the timeline show only favorites (for this run of the app). */
    var only by mutableStateOf(false)

    /** Counts the changes made in this session. */
    var changes by mutableIntStateOf(0)
        private set

    private val marks = mutableStateMapOf<Long, Boolean>()

    fun clear() {
        marks.clear()
        only = false
        changes++
    }

    fun isFavorite(item: MediaItem): Boolean = marks[item.id] ?: item.favorite

    /** Marks or unmarks at once, then tells the server; goes back and says so when that fails. */
    fun set(item: MediaItem, favorite: Boolean, connection: ServerConnection) {
        val before = isFavorite(item)
        marks[item.id] = favorite
        changes++
        JeekPhotoApp.instance.scope.launch(Dispatchers.Main) {
            val response = runCatching { connection.media.setFavorite(item.id, FavoriteRequest(favorite)) }.getOrNull()
            val updated = response?.takeIf { it.isSuccessful }?.body()
            if (updated == null) {
                marks[item.id] = before
                changes++
                val message = if (response == null) "收藏失败：连不上服务器" else "收藏失败"
                Toast.makeText(JeekPhotoApp.instance, message, Toast.LENGTH_SHORT).show()
            } else {
                JeekPhotoApp.instance.offline.update(listOf(updated))
            }
        }
    }
}
