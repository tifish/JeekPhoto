package com.tinyfish.jeekphoto.data

import android.provider.Settings
import com.tinyfish.jeekphoto.ui.cleanPlaceName
import com.tinyfish.jeekphoto.ui.shortFolderPlace
import java.time.LocalDate
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class LocalPhotoMoveTest {
    @Test
    fun defaultsForSingleDayFollowYearAndMmddRule() {
        val defaults = defaultsForDays(listOf("2026-08-07", "2026-08-07"))
        assertEquals("2026", defaults.year)
        assertEquals("0807", defaults.datePrefix)
        assertEquals("2026年8月7日", defaults.daySummary)
    }

    @Test
    fun defaultsForMultipleDaysInSameYearUseRangePrefix() {
        val defaults = defaultsForDays(listOf("2026-08-12", "2026-08-08"))
        assertEquals("2026", defaults.year)
        assertEquals("0808~0812", defaults.datePrefix)
    }

    @Test
    fun defaultsForUnknownDateFallbackToCurrentYear() {
        val defaults = defaultsForDays(listOf("日期未知"), today = LocalDate.of(2026, 11, 21))
        assertEquals("2026", defaults.year)
        assertEquals("", defaults.datePrefix)
        assertEquals("日期未知", defaults.daySummary)
    }

    @Test
    fun buildMoveFolderNameJoinsPartsWithDots() {
        assertEquals("0807.成都.博物馆", buildMoveFolderName("0807", "成都", "博物馆"))
        assertEquals("0812.成都", buildMoveFolderName("0812", "成都", ""))
        assertEquals("1027.爬山", buildMoveFolderName("1027", "", "爬山"))
        assertEquals("0807", buildMoveFolderName("0807", "", ""))
        assertEquals("0809.川西.贡嘎.土拨鼠", buildMoveFolderName("0809", "川西.贡嘎", "土拨鼠"))
    }

    @Test
    fun selectsExistingFolderForMatchingDate() {
        assertNull(selectAutoExistingFolder("0807", emptyList()))
        assertNull(selectAutoExistingFolder("", listOf("0807.成都")))
        assertEquals("0807.成都.博物馆", selectAutoExistingFolder("0807", listOf("0807.成都.博物馆")))
        assertEquals(
            "0807.成都",
            selectAutoExistingFolder("0807", listOf("0807~0809.川西", "0807.成都")),
        )
        assertEquals(
            "0807~0809.川西",
            selectAutoExistingFolder("0807", listOf("0807~0809.川西")),
        )
        assertEquals(
            "2026.08.07.庙湾",
            selectAutoExistingFolder("0807", listOf("2026.08.07.庙湾")),
        )
        assertEquals(
            "0808~0812.川西",
            selectAutoExistingFolder("0808~0812", listOf("0808.成都", "0808~0812.川西")),
        )
        assertNull(selectAutoExistingFolder("0808~0812", listOf("0808.成都")))
    }

    @Test
    fun formAutoSelectsExistingFolderRegardlessOfGeocoderOrderAndAllowsEdits() {
        // Order A: existing folders arrive before GPS geocoder.
        val orderA = MoveFolderFormState("0807", "2026")
            .onExistingFoldersLoaded(listOf("0807.成都.博物馆", "0807.成都.晚饭"))
            .onDetectedPlace("成都")
        assertEquals("0807.成都.博物馆", orderA.folderName)
        assertEquals("0807.成都.博物馆", orderA.autoSelectedFolder)
        assertEquals("成都", orderA.location)
        assertTrue(orderA.matchesExisting)

        // Order B: GPS geocoder arrives before existing folders.
        val orderB = MoveFolderFormState("0807", "2026")
            .onDetectedPlace("成都")
            .onExistingFoldersLoaded(listOf("0807.成都.博物馆", "0807.成都.晚饭"))
        assertEquals(orderA, orderB)

        // User can switch to another existing folder chip.
        val switched = orderA.onExistingFolderClicked("0807.成都.晚饭")
        assertEquals("0807.成都.晚饭", switched.folderName)
        assertNull(switched.autoSelectedFolder)
        assertTrue(switched.matchesExisting)

        // User can edit final folder name directly.
        val renamed = orderA.onFolderNameChanged("0807.成都.新目录")
        assertEquals("0807.成都.新目录", renamed.folderName)
        assertNull(renamed.autoSelectedFolder)
        assertFalse(renamed.matchesExisting)

        // User can edit note or location to customize folder name.
        val editedNote = orderA.onNoteChanged("公园")
        assertEquals("0807.成都.公园", editedNote.folderName)
        assertNull(editedNote.autoSelectedFolder)
        assertFalse(editedNote.matchesExisting)

        val editedLocation = orderA.onLocationChanged("重庆")
        assertEquals("0807.重庆", editedLocation.folderName)
        assertNull(editedLocation.autoSelectedFolder)

        // User edits before server responds: server response does not overwrite user's choice.
        val userFirst = MoveFolderFormState("0807", "2026")
            .onNoteChanged("自定")
            .onExistingFoldersLoaded(listOf("0807.成都.博物馆"))
        assertEquals("0807.自定", userFirst.folderName)
        assertNull(userFirst.autoSelectedFolder)
        assertEquals(listOf("0807.成都.博物馆"), userFirst.existingFolders)

        // Changing year without manual folder edits updates auto-selection and falls back cleanly.
        val otherYearNoMatch = orderA.onYearChanged("2025").onExistingFoldersLoaded(emptyList())
        assertEquals("0807.成都", otherYearNoMatch.folderName)
        assertNull(otherYearNoMatch.autoSelectedFolder)

        val otherYearMatch = otherYearNoMatch.onYearChanged("2024").onExistingFoldersLoaded(listOf("0807.三亚"))
        assertEquals("0807.三亚", otherYearMatch.folderName)
        assertEquals("0807.三亚", otherYearMatch.autoSelectedFolder)
    }

    @Test
    fun validatesYearAndFolderNames() {
        assertNull(validateMoveYear("2026"))
        assertNotNull(validateMoveYear("26"))
        assertNotNull(validateMoveYear("1899"))

        assertNull(validateMoveFolderName("0807.成都.博物馆"))
        assertNotNull(validateMoveFolderName(""))
        assertNotNull(validateMoveFolderName(".."))
        assertNotNull(validateMoveFolderName("0807/成都"))
        assertNotNull(validateMoveFolderName("0807:成都"))
        assertNotNull(validateMoveFolderName(".hidden"))
        assertNotNull(validateMoveFolderName("0807.成都."))
        assertNotNull(validateMoveFolderName("CON"))
    }

    @Test
    fun normalizesUploadFileName() {
        assertEquals("IMG_001.jpg", normalizeUploadFileName("IMG_001.jpg", "image/jpeg"))
        assertEquals("photo.png", normalizeUploadFileName("photo", "image/png"))
        assertEquals("shot.heic", normalizeUploadFileName(".shot", "image/heic"))
        assertEquals("test.jpg", normalizeUploadFileName("test.unknown", "image/jpeg"))
        assertEquals("VID_001.mp4", normalizeUploadFileName("VID_001.mp4", "video/mp4"))
        assertEquals("clip.mov", normalizeUploadFileName("clip", "video/quicktime"))
        assertEquals("movie.mkv", normalizeUploadFileName("movie.mkv", "video/x-matroska"))
        assertEquals("old.mpg", normalizeUploadFileName("old.mpg", "video/mpeg"))
    }

    @Test
    fun parsesIso6709VideoCoordinates() {
        val coords = parseIso6709Coordinates("+30.6586+104.0648/")
        assertNotNull(coords)
        assertEquals(30.6586, coords!!.latitude, 0.0001)
        assertEquals(104.0648, coords.longitude, 0.0001)
        assertNull(parseIso6709Coordinates("invalid"))
        assertNull(parseIso6709Coordinates(null))
    }

    @Test
    fun cleansChinesePlaceNamesForFolders() {
        assertEquals("成都", cleanPlaceName("成都市"))
        assertEquals("北京", cleanPlaceName("北京市"))
        assertEquals("澳门", cleanPlaceName("澳门特别行政区"))
        assertEquals("西藏", cleanPlaceName("西藏自治区"))
        assertEquals("成都", shortFolderPlace("成都市", "四川省", "青羊区", "中国"))
        assertEquals("北京", shortFolderPlace(null, "北京市", "海淀区", "中国"))
    }

    @Test
    fun busyDaysFilterKeepsOnlyDatedDaysWithAtLeastTen() {
        val days = buildList {
            repeat(11) { add("2026-08-08") } // 11 -> keep
            repeat(10) { add("2026-08-07") } // 10 -> keep
            repeat(9) { add("2026-08-06") }  // 9 -> exclude
            repeat(15) { add(LocalPhoto.UNKNOWN_DAY) } // undated -> exclude
        }
        assertEquals(setOf("2026-08-08", "2026-08-07"), busyDaysOf(days))
    }

    @Test
    fun manageAllFilesSettingsSpecsPreferAppPageWithFallbacks() {
        val specs = manageAllFilesSettingsSpecs("com.tinyfish.jeekphoto", sdkInt = 35)
        assertEquals(
            listOf(
                SettingsIntentSpec(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION, "package:com.tinyfish.jeekphoto"),
                SettingsIntentSpec(Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION, null),
                SettingsIntentSpec(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, "package:com.tinyfish.jeekphoto"),
            ),
            specs,
        )
    }
}
