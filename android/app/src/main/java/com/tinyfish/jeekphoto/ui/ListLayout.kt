package com.tinyfish.jeekphoto.ui

import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.WindowInsetsSides
import androidx.compose.foundation.layout.calculateEndPadding
import androidx.compose.foundation.layout.calculateStartPadding
import androidx.compose.foundation.layout.displayCutout
import androidx.compose.foundation.layout.only
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.systemBars
import androidx.compose.foundation.layout.union
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.material3.TopAppBarScrollBehavior
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp

/** True on phones held sideways: plenty of width, little vertical room for stacked bars. */
@Composable
fun isCompactLandscape(): Boolean {
    val config = LocalConfiguration.current
    return config.screenWidthDp > config.screenHeightDp && config.screenHeightDp < 600 && config.screenWidthDp >= 480
}

/** System bars plus display cutout (e.g. camera punch-hole on the side in landscape), excluding IME. */
@Composable
fun safeBarInsets(): WindowInsets = WindowInsets.systemBars.union(WindowInsets.displayCutout)

@Composable
fun listTopBarInsets(hasStartRail: Boolean = false): WindowInsets {
    val sides = if (hasStartRail) WindowInsetsSides.Top + WindowInsetsSides.End
    else WindowInsetsSides.Top + WindowInsetsSides.Horizontal
    return safeBarInsets().only(sides)
}

@Composable
fun listScaffoldInsets(hasStartRail: Boolean = false): WindowInsets {
    val sides = if (hasStartRail) WindowInsetsSides.Vertical + WindowInsetsSides.End
    else WindowInsetsSides.Vertical + WindowInsetsSides.Horizontal
    return safeBarInsets().only(sides)
}

@OptIn(ExperimentalMaterial3Api::class)
fun listTopBarHeight(compact: Boolean): Dp =
    if (compact) 48.dp else TopAppBarDefaults.TopAppBarExpandedHeight

@OptIn(ExperimentalMaterial3Api::class)
fun Modifier.maybeNestedScroll(scrollBehavior: TopAppBarScrollBehavior?): Modifier =
    if (scrollBehavior != null) nestedScroll(scrollBehavior.nestedScrollConnection) else this

/**
 * Applies scaffold padding around the content; when [consumeBottom] is false (no bottom bar),
 * leaves the bottom inset to the scrollable list's contentPadding so items extend behind the
 * gesture bar.
 */
@Composable
fun Modifier.edgeToEdgeContentPadding(padding: PaddingValues, consumeBottom: Boolean): Modifier {
    val dir = LocalLayoutDirection.current
    return this.padding(
        start = padding.calculateStartPadding(dir),
        top = padding.calculateTopPadding(),
        end = padding.calculateEndPadding(dir),
        bottom = if (consumeBottom) padding.calculateBottomPadding() else 0.dp,
    )
}

/** Single-line title with count in compact landscape, or stacked two lines in portrait. */
@Composable
fun ListTitleWithCount(title: String, count: String?, compact: Boolean) {
    if (compact) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Text(
                title,
                style = MaterialTheme.typography.titleMedium,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
                modifier = Modifier.weight(1f, fill = false),
            )
            if (count != null) {
                Text(
                    " · $count",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                )
            }
        }
    } else {
        androidx.compose.foundation.layout.Column {
            Text(title, maxLines = 1, overflow = TextOverflow.Ellipsis)
            if (count != null) {
                Text(
                    count,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
        }
    }
}
