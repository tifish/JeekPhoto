package com.tinyfish.jeekphoto.ui

import android.content.Context
import android.location.Address
import android.location.Geocoder
import android.os.Build
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import com.tinyfish.jeekphoto.data.PhotoCoordinates
import java.io.IOException
import java.util.Locale
import kotlin.coroutines.resume
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runInterruptible
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withTimeoutOrNull

@Composable
internal fun PhotoLocation(coordinates: PhotoCoordinates) {
    val context = LocalContext.current
    val locale = LocalConfiguration.current.locales[0] ?: Locale.getDefault()
    val geocoderAvailable = remember { Geocoder.isPresent() }
    val coordinateText = String.format(Locale.ROOT, "%.5f, %.5f", coordinates.latitude, coordinates.longitude)
    key(coordinates, locale) {
        var place by rememberSaveable { mutableStateOf<String?>(null) }
        var lookupFinished by rememberSaveable { mutableStateOf(false) }
        LaunchedEffect(context, geocoderAvailable) {
            if (geocoderAvailable && !lookupFinished) {
                place = findPlace(context, coordinates, locale)
                lookupFinished = true
            }
        }
        InfoLine("地点", place ?: coordinateText)
        if (place != null) {
            InfoLine("坐标", coordinateText)
        } else if (geocoderAvailable) {
            InfoLine("地名", if (lookupFinished) "暂时无法查到" else "正在查找地名…")
        }
    }
}

private suspend fun findPlace(context: Context, coordinates: PhotoCoordinates, locale: Locale): String? = withTimeoutOrNull(8000) {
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
