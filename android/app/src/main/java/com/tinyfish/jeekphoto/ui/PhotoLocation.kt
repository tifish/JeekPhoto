package com.tinyfish.jeekphoto.ui

import android.content.Context
import android.location.Address
import android.location.Geocoder
import android.os.Build
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import com.tinyfish.jeekphoto.data.PhotoCoordinates
import java.io.IOException
import java.util.Locale
import kotlin.coroutines.resume
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.runInterruptible
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withTimeoutOrNull

@Composable
internal fun PhotoLocation(coordinates: PhotoCoordinates) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val geocoderAvailable = remember { Geocoder.isPresent() }
    val coordinateText = String.format(Locale.ROOT, "%.5f, %.5f", coordinates.latitude, coordinates.longitude)
    var place by rememberSaveable(coordinates) { mutableStateOf<String?>(null) }
    var lookingUp by remember(coordinates) { mutableStateOf(false) }
    var unavailable by remember(coordinates) { mutableStateOf(false) }
    InfoLine("地点", place ?: coordinateText)
    if (place != null) InfoLine("坐标", coordinateText)
    if (place == null && geocoderAvailable) {
        TextButton(
            onClick = {
                lookingUp = true
                unavailable = false
                scope.launch {
                    place = findPlace(context, coordinates)
                    unavailable = place == null
                    lookingUp = false
                }
            },
            enabled = !lookingUp,
            modifier = Modifier.testTag("photoLocationLookup"),
        ) { Text(if (lookingUp) "正在查找地名…" else "通过系统查找地名") }
    }
    if (unavailable) InfoLine("地名", "暂时无法查到")
}

private suspend fun findPlace(context: Context, coordinates: PhotoCoordinates): String? = withTimeoutOrNull(8000) {
    val locale = context.resources.configuration.locales[0] ?: Locale.getDefault()
    val geocoder = Geocoder(context, locale)
    try {
        val address = if (Build.VERSION.SDK_INT >= 33) {
            suspendCancellableCoroutine<Address?> { result ->
                geocoder.getFromLocation(coordinates.latitude, coordinates.longitude, 1, object : Geocoder.GeocodeListener {
                    override fun onGeocode(addresses: List<Address>) = result.resume(addresses.firstOrNull())
                    override fun onError(errorMessage: String?) = result.resume(null)
                })
            }
        } else {
            @Suppress("DEPRECATION")
            runInterruptible(Dispatchers.IO) {
                geocoder.getFromLocation(coordinates.latitude, coordinates.longitude, 1)?.firstOrNull()
            }
        }
        address?.displayPlace()
    } catch (_: IOException) {
        null
    } catch (_: IllegalArgumentException) {
        null
    } catch (_: SecurityException) {
        null
    }
}

private fun Address.displayPlace(): String? {
    if (maxAddressLineIndex >= 0) getAddressLine(0)?.takeIf { it.isNotBlank() }?.let { return it }
    return listOfNotNull(countryName, adminArea, locality, subLocality, featureName)
        .filter { it.isNotBlank() }.distinct().joinToString(" ").ifBlank { null }
}
