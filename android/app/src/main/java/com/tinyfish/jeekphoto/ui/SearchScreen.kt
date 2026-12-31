package com.tinyfish.jeekphoto.ui

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Clear
import androidx.compose.material.icons.filled.Search
import androidx.compose.material3.AssistChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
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
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.api.models.SearchResult
import com.tinyfish.jeekphoto.net.ServerConnection
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

class SearchViewModel(private val connection: ServerConnection) : ViewModel() {
    var query by mutableStateOf("")
        private set
    var result by mutableStateOf<SearchResult?>(null)
        private set
    var searching by mutableStateOf(false)
        private set
    var error by mutableStateOf<String?>(null)
        private set
    private var job: Job? = null
    private var searchToken = 0

    fun onQueryChange(text: String) {
        query = text
        job?.cancel()
        searchToken++
        if (text.isBlank()) {
            searching = false
            result = null
            error = null
            return
        }
        job = viewModelScope.launch {
            delay(400)
            search(text)
        }
    }

    fun submit(text: String = query) {
        query = text
        job?.cancel()
        searchToken++
        if (text.isBlank()) {
            searching = false
            result = null
            error = null
            return
        }
        job = viewModelScope.launch {
            search(text)
            JeekPhotoApp.instance.settings.addRecentSearch(text)
        }
    }

    private suspend fun search(text: String) {
        val token = ++searchToken
        searching = true
        try {
            val response = connection.search.search(text.trim())
            if (token != searchToken) return
            if (response.isSuccessful) {
                result = response.body()
                error = null
            } else {
                val raw = runCatching { response.errorBody()?.string() }.getOrNull()
                error = ErrorDiagnostics.formatHttpFailure(
                    connection = connection,
                    operation = "搜索照片",
                    method = "GET",
                    path = "/api/v1/search",
                    code = response.code(),
                    rawErrorBody = raw,
                ).toCopyText()
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            if (token == searchToken) {
                error = ErrorDiagnostics.formatConnectionError(
                    connection = connection,
                    operation = "搜索照片",
                    error = e,
                ).toCopyText()
            }
        } finally {
            if (token == searchToken) searching = false
        }
    }
}

/** Compact search field placed inside the top bar in landscape to save vertical room. */
@Composable
fun CompactSearchBar(model: SearchViewModel, modifier: Modifier = Modifier) {
    val focus = LocalFocusManager.current
    Surface(
        shape = RoundedCornerShape(20.dp),
        color = MaterialTheme.colorScheme.surfaceContainerHighest,
        modifier = modifier.height(38.dp),
    ) {
        Row(
            modifier = Modifier.fillMaxSize().padding(start = 12.dp, end = 4.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Icon(
                Icons.Default.Search,
                contentDescription = null,
                tint = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.size(18.dp),
            )
            Box(
                modifier = Modifier.weight(1f).padding(horizontal = 8.dp),
                contentAlignment = Alignment.CenterStart,
            ) {
                if (model.query.isEmpty()) {
                    Text(
                        "人名、地点、日期，或描述画面：海边日落",
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                }
                BasicTextField(
                    value = model.query,
                    onValueChange = model::onQueryChange,
                    singleLine = true,
                    textStyle = MaterialTheme.typography.bodyMedium.copy(color = MaterialTheme.colorScheme.onSurface),
                    cursorBrush = SolidColor(MaterialTheme.colorScheme.primary),
                    keyboardOptions = KeyboardOptions(imeAction = ImeAction.Search),
                    keyboardActions = KeyboardActions(onSearch = {
                        model.submit()
                        focus.clearFocus()
                    }),
                    modifier = Modifier.fillMaxWidth().testTag("searchField"),
                )
            }
            if (model.query.isNotEmpty()) {
                IconButton(onClick = { model.onQueryChange("") }, modifier = Modifier.size(32.dp)) {
                    Icon(Icons.Default.Clear, contentDescription = "清除", modifier = Modifier.size(18.dp))
                }
            }
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun SearchContent(
    model: SearchViewModel,
    onOpenFolder: (Long) -> Unit,
    onOpenViewer: () -> Unit,
    onOpenPerson: (String, String) -> Unit,
    modifier: Modifier = Modifier,
    showSearchField: Boolean = true,
    bottomPadding: Dp = 0.dp,
) {
    val app = JeekPhotoApp.instance
    val recent by app.settings.recentSearches.collectAsState(initial = emptyList())
    val focus = LocalFocusManager.current
    val scope = rememberCoroutineScope()
    Column(modifier.fillMaxSize()) {
        if (showSearchField) {
            OutlinedTextField(
                value = model.query,
                onValueChange = model::onQueryChange,
                singleLine = true,
                placeholder = { Text("人名、地点、日期，或描述画面：海边日落") },
                leadingIcon = { Icon(Icons.Default.Search, contentDescription = null) },
                trailingIcon = {
                    if (model.query.isNotEmpty()) {
                        IconButton(onClick = { model.onQueryChange("") }) { Icon(Icons.Default.Clear, contentDescription = "清除") }
                    }
                },
                keyboardOptions = KeyboardOptions(imeAction = ImeAction.Search),
                keyboardActions = KeyboardActions(onSearch = {
                    model.submit()
                    focus.clearFocus()
                }),
                modifier = Modifier.fillMaxWidth().padding(12.dp).testTag("searchField"),
            )
        }
        if (model.searching) LinearProgressIndicator(Modifier.fillMaxWidth())
        model.error?.let { err ->
            val parts = err.split('\n', limit = 2)
            DiagnosticErrorCard(
                summary = parts[0],
                details = parts.getOrNull(1),
                modifier = Modifier.padding(12.dp),
            )
        }

        val result = model.result
        if (model.query.isBlank() || result == null) {
            if (recent.isNotEmpty()) {
                Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(bottom = bottomPadding)) {
                    Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp), verticalAlignment = Alignment.CenterVertically) {
                        Text("最近搜索", style = MaterialTheme.typography.titleSmall, modifier = Modifier.weight(1f))
                        TextButton(onClick = { scope.launch { app.settings.clearRecentSearches() } }) { Text("清除") }
                    }
                    FlowRow(Modifier.padding(horizontal = 12.dp)) {
                        recent.forEach { text ->
                            AssistChip(onClick = { model.submit(text) }, label = { Text(text) }, modifier = Modifier.padding(end = 8.dp))
                        }
                    }
                }
            }
            return@Column
        }

        val similar = result.similar.orEmpty()
        val people = result.people.orEmpty()
        if (result.folders.isEmpty() && result.media.isEmpty() && similar.isEmpty() && people.isEmpty()) {
            CenterMessage("没有找到“${model.query}”。")
            return@Column
        }

        androidx.compose.foundation.layout.BoxWithConstraints(Modifier.fillMaxSize()) {
            val grid = MixedGrid(maxWidth)
            val gridState = rememberLazyGridState()
            val sections = remember(result) { DaySections(result.media) }
            LazyVerticalGrid(
                columns = GridCells.Fixed(grid.columns),
                state = gridState,
                contentPadding = PaddingValues(bottom = bottomPadding),
                modifier = Modifier.fillMaxSize().testTag("searchResults").pinchToChangeColumns(),
            ) {
                if (people.isNotEmpty()) {
                    item(key = "peopleHeader", span = { GridItemSpan(maxLineSpan) }) { SectionHeader("人物  ${people.size}") }
                    items(people, key = { "p${it.id}" }, span = { GridItemSpan(grid.mediaSpan) }) { person ->
                        PersonAvatar(person, onClick = {
                            model.submit()
                            onOpenPerson("p:${person.id}", person.name)
                        })
                    }
                }
                if (result.folders.isNotEmpty()) {
                    item(key = "foldersHeader", span = { GridItemSpan(maxLineSpan) }) { SectionHeader("文件夹  ${result.folders.size}") }
                    items(result.folders, key = { "f${it.id}" }, span = { GridItemSpan(grid.folderSpan) }) { folder ->
                        FolderCard(folder, onClick = {
                            model.submit()
                            onOpenFolder(folder.id)
                        })
                    }
                }
                if (result.media.isNotEmpty()) {
                    item(key = "mediaHeader", span = { GridItemSpan(maxLineSpan) }) {
                        val shown = if (result.mediaTotal > result.media.size) "（显示最新 ${result.media.size} 项）" else ""
                        SectionHeader("照片和视频  ${result.mediaTotal}$shown")
                    }
                    daySections(sections, "m", grid.mediaSpan) { index ->
                        MediaCell(result.media[index], onClick = {
                            model.submit()
                            ViewerSession.source = ListMediaSource(result.media)
                            ViewerSession.startIndex = index
                            onOpenViewer()
                        })
                    }
                }
                if (similar.isNotEmpty()) {
                    // Content search: what the pictures show, best match first.
                    item(key = "similarHeader", span = { GridItemSpan(maxLineSpan) }) { SectionHeader("画面内容  ${similar.size}") }
                    items(similar.size, key = { "s${similar[it].id}" }, span = { GridItemSpan(grid.mediaSpan) }) { index ->
                        MediaCell(similar[index], onClick = {
                            model.submit()
                            ViewerSession.source = ListMediaSource(similar)
                            ViewerSession.startIndex = index
                            onOpenViewer()
                        })
                    }
                }
            }
            // Grid items before the first day of the photos: each section's header and entries.
            val firstDay = (if (people.isNotEmpty()) 1 + people.size else 0) + (if (result.folders.isNotEmpty()) 1 + result.folders.size else 0) + 1
            GridScrollbar(gridState, bottomPadding = bottomPadding) { index -> sections.dayAt(index - firstDay)?.let(::formatDay) }
        }
    }
}
