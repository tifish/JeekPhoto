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

internal data class FolderPlaceResult(val shortPlace: String, val fullPlace: String)

internal suspend fun lookupFolderPlace(context: Context, coordinates: PhotoCoordinates, locale: Locale): FolderPlaceResult? {
    if (!Geocoder.isPresent()) return null
    val address = lookupAddress(context, coordinates, locale) ?: return null
    val full = address.displayPlace() ?: return null
    val short = shortFolderPlace(address.locality, address.adminArea, address.subLocality, address.countryName) ?: full
    return FolderPlaceResult(short, full)
}

internal fun shortFolderPlace(locality: String?, adminArea: String?, subLocality: String?, countryName: String?): String? {
    val raw = sequenceOf(locality, adminArea, subLocality, countryName)
        .mapNotNull { it?.trim()?.takeIf(String::isNotEmpty) }
        .firstOrNull() ?: return null
    return cleanPlaceName(raw)
}

internal fun cleanPlaceName(raw: String): String {
    var value = raw.trim()
    for (suffix in listOf("特别行政区", "自治区")) {
        if (value.length > suffix.length + 1 && value.endsWith(suffix)) {
            value = value.removeSuffix(suffix)
        }
    }
    if (value.length > 2 && value.endsWith("市")) {
        value = value.removeSuffix("市")
    }
    return value.trim()
}

private suspend fun findPlace(context: Context, coordinates: PhotoCoordinates, locale: Locale): String? =
    lookupAddress(context, coordinates, locale)?.displayPlace()

private suspend fun lookupAddress(context: Context, coordinates: PhotoCoordinates, locale: Locale): Address? = withTimeoutOrNull(8000) {
    val geocoder = Geocoder(context, locale)
    try {
        if (Build.VERSION.SDK_INT >= 33) {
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
