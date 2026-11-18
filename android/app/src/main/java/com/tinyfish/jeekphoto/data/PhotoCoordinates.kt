package com.tinyfish.jeekphoto.data

internal data class PhotoCoordinates(val latitude: Double, val longitude: Double) {
    companion object {
        fun from(latitude: Double?, longitude: Double?): PhotoCoordinates? {
            if (latitude == null || latitude !in -90.0..90.0 || longitude == null || longitude !in -180.0..180.0) return null
            return PhotoCoordinates(latitude, longitude)
        }
    }
}
