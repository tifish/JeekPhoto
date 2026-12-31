package com.tinyfish.jeekphoto.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.runtime.remember
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.platform.testTag
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.clickable
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.PlayCircle
import androidx.compose.material.icons.filled.Star
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.compositionLocalOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import coil3.ImageLoader
import coil3.compose.AsyncImage
import com.tinyfish.jeekphoto.api.models.FolderSummary
import com.tinyfish.jeekphoto.api.models.MediaItem
import com.tinyfish.jeekphoto.api.models.MediaKind
import com.tinyfish.jeekphoto.net.ServerConnection

/** Previews and originals. */
val LocalImageLoader = compositionLocalOf<ImageLoader> { error("No image loader") }

/** Grid thumbnails, cached apart from large images so those never evict them. */
val LocalThumbLoader = compositionLocalOf<ImageLoader> { error("No image loader") }
val LocalConnection = compositionLocalOf<ServerConnection> { error("Not paired") }

/** The "缩略图显示 HDR" setting: HDR photos show their Ultra HDR thumbnail, and the window stays in HDR mode. */
val LocalHdrThumbs = compositionLocalOf { false }

/** Thumbnail URL of an item as the grid shows it; the viewer uses the same one as its placeholder. */
@Composable
fun ServerConnection.thumbUrlOf(item: MediaItem) = thumbUrl(item.id, item.version, item.hdr && LocalHdrThumbs.current, item.imageRev)

/** The items a viewer pages through: a folder, the whole timeline or search results. */
interface MediaSource {
    val count: Int

    /** The item at [index], or null while its page of data is still loading. */
    fun itemAt(index: Int): MediaItem?
}

class ListMediaSource(private val items: List<MediaItem>) : MediaSource {
    override val count get() = items.size
    override fun itemAt(index: Int) = items.getOrNull(index)
}

/**
 * Items this phone changed on the server (rotated) in this session. Lists loaded before still
 * hold the old version; showing the newer state keeps their thumbnails right without reloading.
 */
object MediaUpdates {
    private val items = mutableStateMapOf<Long, MediaItem>()

    fun put(item: MediaItem) {
        items[item.id] = item
    }

    fun clear() {
        items.clear()
    }

    /** [item], or the newer state of it this phone got from the server. */
    fun latest(item: MediaItem): MediaItem {
        val newer = items[item.id] ?: return item
        return if (newer.version > item.version || (newer.version == item.version && newer.imageRev > item.imageRev)) newer else item
    }

    /** A folder whose cover was rotated shows the new thumbnail. */
    fun latestCover(folder: FolderSummary): FolderSummary {
        val newer = folder.coverId?.let { items[it] } ?: return folder
        return if (newer.version > folder.coverVersion || (newer.version == folder.coverVersion && newer.imageRev > folder.coverImageRev))
            folder.copy(coverVersion = newer.version, coverImageRev = newer.imageRev, coverHdr = newer.hdr)
        else folder
    }
}

/** Hands the clicked list to the viewer screen. */
object ViewerSession {
    var source: MediaSource = ListMediaSource(emptyList())
    var startIndex by mutableIntStateOf(0)
}

/** "2026-08-08T10:11:12" → "2026年8月8日 10:11". */
fun formatTaken(takenAt: String): String {
    if (takenAt.length < 10) return takenAt
    val year = takenAt.substring(0, 4)
    val month = takenAt.substring(5, 7).trimStart('0')
    val day = takenAt.substring(8, 10).trimStart('0')
    val time = if (takenAt.length >= 16) " " + takenAt.substring(11, 16) else ""
    return "${year}年${month}月${day}日$time"
}

/** "2026-08-12" → "8月12日 周三", with the year when it is not this year. */
fun formatDay(day: String): String {
    val date = runCatching { java.time.LocalDate.parse(day) }.getOrNull() ?: return day
    val weekday = "一二三四五六日"[date.dayOfWeek.value - 1]
    val year = if (date.year == java.time.LocalDate.now().year) "" else "${date.year}年"
    return "$year${date.monthValue}月${date.dayOfMonth}日 周$weekday"
}

/** "2026-08" → "2026年8月". */
fun formatMonth(month: String): String =
    if (month.length >= 7) "${month.substring(0, 4)}年${month.substring(5, 7).trimStart('0')}月" else month

/** Folder date "2005", "2005-10" or "2005-10-02" in Chinese. */
fun formatFolderDate(date: String): String = when (date.length) {
    4 -> "${date}年"
    7 -> formatMonth(date)
    10 -> formatTaken(date)
    else -> ""
}

fun formatDuration(ms: Long): String {
    val seconds = ms / 1000
    return if (seconds >= 3600) "%d:%02d:%02d".format(seconds / 3600, seconds / 60 % 60, seconds % 60)
    else "%d:%02d".format(seconds / 60, seconds % 60)
}

/** The star of favorites. */
val FavoriteColor = Color(0xFFFFC107)

/**
 * One square cell of a photo grid; videos show their length, favorites a star. A long press
 * calls [onLongClick] when given (while picking several), otherwise opens a menu to show the
 * photo in its folder or the timeline ([jumps], less the grid it is in), and to start picking
 * when [onSelect] is given.
 */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun MediaCell(
    item: MediaItem?,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    selected: Boolean = false,
    selecting: Boolean = false,
    onLongClick: (() -> Unit)? = null,
    onSelect: (() -> Unit)? = null,
    onRename: ((MediaItem) -> Unit)? = null,
    onMove: ((MediaItem) -> Unit)? = null,
    onDelete: ((MediaItem) -> Unit)? = null,
    jumps: Set<JumpTarget> = JumpTarget.entries.toSet(),
) {
    val item = item?.let(MediaUpdates::latest)
    val connection = LocalConnection.current
    val jump = LocalPhotoJump.current
    var menu by remember { mutableStateOf(false) }
    val highlighted = item != null && PhotoJump.highlight == item.id
    val clickModifier = if (selecting) {
        Modifier.clickable(enabled = item != null, onClick = onClick)
    } else {
        Modifier.combinedClickable(enabled = item != null, onClick = onClick, onLongClick = onLongClick ?: { menu = true })
    }
    Box(
        modifier
            .aspectRatio(1f)
            .padding(if (selected) 6.dp else 1.dp)
            .background(MaterialTheme.colorScheme.surfaceVariant)
            .then(clickModifier)
    ) {
        if (item != null) {
            DropdownMenu(expanded = menu, onDismissRequest = { menu = false }) {
                if (JumpTarget.FOLDER in jumps) {
                    DropdownMenuItem(text = { Text("在文件夹中显示") }, onClick = { menu = false; jump(item, JumpTarget.FOLDER) },
                        modifier = Modifier.testTag("jumpToFolder"))
                }
                if (JumpTarget.TIMELINE in jumps) {
                    DropdownMenuItem(text = { Text("在时间线中显示") }, onClick = { menu = false; jump(item, JumpTarget.TIMELINE) },
                        modifier = Modifier.testTag("jumpToTimeline"))
                }
                if (onSelect != null) {
                    DropdownMenuItem(text = { Text("选择") }, onClick = { menu = false; onSelect() }, modifier = Modifier.testTag("selectMedia"))
                }
                if (onRename != null) {
                    DropdownMenuItem(text = { Text("重命名…") }, onClick = { menu = false; onRename(item) }, modifier = Modifier.testTag("renameMediaMenu"))
                }
                if (onMove != null) {
                    DropdownMenuItem(text = { Text("移动到…") }, onClick = { menu = false; onMove(item) }, modifier = Modifier.testTag("moveMediaMenu"))
                }
                if (onDelete != null) {
                    DropdownMenuItem(text = { Text("移入回收站…") }, onClick = { menu = false; onDelete(item) }, modifier = Modifier.testTag("deleteMediaMenu"))
                }
            }
            AsyncImage(
                model = connection.thumbUrlOf(item),
                imageLoader = LocalThumbLoader.current,
                onSuccess = if (com.tinyfish.jeekphoto.BuildConfig.DEBUG && item.hdr) { state -> logGainmap(item.id, state.result) } else null,
                contentDescription = null,
                contentScale = ContentScale.Crop,
                modifier = Modifier.fillMaxSize(),
            )
            if (selected) {
                Icon(
                    Icons.Default.CheckCircle,
                    contentDescription = "已选",
                    tint = MaterialTheme.colorScheme.primary,
                    modifier = Modifier.align(Alignment.TopStart).padding(4.dp).background(Color.White, CircleShape),
                )
            }
            if (Favorites.isFavorite(item)) {
                Icon(
                    Icons.Default.Star,
                    contentDescription = "已收藏",
                    tint = FavoriteColor,
                    modifier = Modifier.align(Alignment.BottomStart).padding(3.dp).size(16.dp),
                )
            }
            if (item.kind == MediaKind.VIDEO) {
                Text(
                    formatDuration(item.durationMs),
                    color = Color.White,
                    fontSize = 11.sp,
                    modifier = Modifier
                        .align(Alignment.BottomEnd)
                        .padding(4.dp)
                        .background(Color(0x88000000), RoundedCornerShape(4.dp))
                        .padding(horizontal = 4.dp, vertical = 1.dp),
                )
                Icon(
                    Icons.Default.PlayCircle,
                    contentDescription = null,
                    tint = Color.White.copy(alpha = 0.85f),
                    modifier = Modifier.align(Alignment.Center).size(28.dp),
                )
            }
            if (highlighted) {
                Box(Modifier.fillMaxSize().border(3.dp, MaterialTheme.colorScheme.primary))
            }
        }
    }
}

/** Narrowest folder card: two in portrait, more on wider screens. */
private val FolderCardMinWidth = 150.dp

/**
 * Columns of a grid of folder cards followed by photo cells, for a [width]. The grid has a
 * multiple of both counts, so cards and cells each fill a row evenly; on a phone held upright
 * with 3 photo columns that is 6 columns, cards spanning 3 and cells 2.
 */
class MixedGrid(width: Dp) {
    private val folderColumns = (width / FolderCardMinWidth).toInt().coerceAtLeast(2)
    private val mediaColumns = GridColumns.forWidth(width)
    val columns = folderColumns * mediaColumns / gcd(folderColumns, mediaColumns)
    val folderSpan = columns / folderColumns
    val mediaSpan = columns / mediaColumns

    private companion object {
        tailrec fun gcd(a: Int, b: Int): Int = if (b == 0) a else gcd(b, a % b)
    }
}

/** An album card: cover, the full folder name (wrapping when long) and number of items. */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun FolderCard(
    folder: FolderSummary,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    onRename: ((FolderSummary) -> Unit)? = null,
    onMove: ((FolderSummary) -> Unit)? = null,
    onDelete: ((FolderSummary) -> Unit)? = null,
) {
    val folder = MediaUpdates.latestCover(folder)
    val connection = LocalConnection.current
    var menu by remember { mutableStateOf(false) }
    val hasMenu = folder.id > 0 && (onRename != null || onMove != null || onDelete != null)
    Box(modifier) {
        Column(
            Modifier
                .padding(6.dp)
                .combinedClickable(
                    onClick = onClick,
                    onLongClick = if (hasMenu) ({ menu = true }) else null,
                ),
        ) {
            Box(
                Modifier
                    .fillMaxWidth()
                    .aspectRatio(4f / 3f)
                    .clip(RoundedCornerShape(10.dp))
                    .background(MaterialTheme.colorScheme.surfaceVariant)
            ) {
                folder.coverId?.let { coverId ->
                    AsyncImage(
                        model = connection.thumbUrl(coverId, folder.coverVersion, folder.coverHdr && LocalHdrThumbs.current, folder.coverImageRev),
                        imageLoader = LocalThumbLoader.current,
                        onSuccess = if (com.tinyfish.jeekphoto.BuildConfig.DEBUG && folder.coverHdr) { state -> logGainmap(coverId, state.result) } else null,
                        contentDescription = null,
                        contentScale = ContentScale.Crop,
                        modifier = Modifier.fillMaxSize(),
                    )
                }
            }
            Text(
                folder.name,
                style = MaterialTheme.typography.titleSmall,
                fontWeight = FontWeight.SemiBold,
                modifier = Modifier.padding(top = 6.dp),
            )
            Text(
                "${folder.totalCount} 项",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                maxLines = 1,
            )
        }
        if (hasMenu) {
            DropdownMenu(expanded = menu, onDismissRequest = { menu = false }) {
                onRename?.let {
                    DropdownMenuItem(text = { Text("重命名文件夹…") }, onClick = { menu = false; it(folder) }, modifier = Modifier.testTag("renameFolderMenu"))
                }
                onMove?.let {
                    DropdownMenuItem(text = { Text("移动文件夹…") }, onClick = { menu = false; it(folder) }, modifier = Modifier.testTag("moveFolderMenu"))
                }
                onDelete?.let {
                    DropdownMenuItem(text = { Text("移入回收站…") }, onClick = { menu = false; it(folder) }, modifier = Modifier.testTag("deleteFolderMenu"))
                }
            }
        }
    }
}

@Composable
fun SectionHeader(text: String, modifier: Modifier = Modifier) {
    val compact = isCompactLandscape()
    Text(
        text,
        style = MaterialTheme.typography.titleSmall,
        fontWeight = FontWeight.SemiBold,
        modifier = modifier.padding(
            start = 12.dp,
            end = 12.dp,
            top = if (compact) 8.dp else 16.dp,
            bottom = if (compact) 4.dp else 8.dp,
        ),
    )
}

@Composable
fun CenterMessage(text: String, modifier: Modifier = Modifier) {
    Box(modifier.fillMaxSize().padding(24.dp), contentAlignment = Alignment.Center) {
        if ("\n时间：" in text) {
            val parts = text.split('\n', limit = 2)
            DiagnosticErrorCard(
                summary = parts[0],
                details = parts.getOrNull(1),
                summaryTestTag = "centerErrorSummary",
                detailsTestTag = "centerErrorDetails",
                copyTestTag = "centerErrorCopy",
            )
        } else {
            Text(text, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}
