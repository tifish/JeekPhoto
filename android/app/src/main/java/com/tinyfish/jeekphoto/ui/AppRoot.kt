package com.tinyfish.jeekphoto.ui

import android.os.Build
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.lifecycle.Lifecycle
import androidx.navigation.NavBackStackEntry
import androidx.navigation.NavType
import androidx.navigation.compose.NavHost
import androidx.navigation.compose.composable
import androidx.navigation.compose.rememberNavController
import androidx.navigation.navArgument
import com.tinyfish.jeekphoto.JeekPhotoApp
import com.tinyfish.jeekphoto.data.PairingUri
import com.tinyfish.jeekphoto.net.PairingClient
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

object Routes {
    const val HOME = "home"
    const val FOLDER = "folder/{id}"
    const val VIEWER = "viewer"
    const val SETTINGS = "settings"
    const val SYNC_SETTINGS = "sync_settings"
    const val LOCAL_PHOTOS = "local_photos"
    const val OFFLINE_MANAGER = "offline"
    const val OFFLINE_SET = "offline/{id}"
    const val PERSON = "person/{key}?name={name}"

    /** [key] is "p:<person id>" or "g:<group id>"; [name] is shown until the list loads. */
    fun person(key: String, name: String) = "person/$key?name=${android.net.Uri.encode(name)}"

    fun offlineSet(id: String) = "offline/$id"

    fun folder(id: Long) = "folder/$id"
}

/** Pairing until a server is paired; then the gallery. */
@Composable
fun AppRoot(pendingPairLink: String?, onPairLinkConsumed: () -> Unit) {
    val app = JeekPhotoApp.instance
    val connection by app.connection.collectAsState()
    val imageLoader by app.imageLoader.collectAsState()
    val scope = rememberCoroutineScope()
    var pairing by remember { mutableStateOf(false) }
    var pairError by remember { mutableStateOf<String?>(null) }
    var localPhotos by rememberSaveable { mutableStateOf(false) }

    fun pair(link: String) {
        val uri = PairingUri.parse(link)
        if (uri == null) {
            pairError = "这不是 JeekPhoto 的配对二维码。"
            return
        }
        pairing = true
        pairError = null
        scope.launch {
            try {
                val deviceName = "${Build.MANUFACTURER} ${Build.MODEL}".trim()
                app.pairWith(PairingClient.pair(uri, deviceName))
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                pairError = e.message ?: e.toString()
            } finally {
                pairing = false
            }
        }
    }

    LaunchedEffect(pendingPairLink) {
        if (pendingPairLink != null) {
            onPairLinkConsumed()
            pair(pendingPairLink)
        }
    }

    val current = connection
    val loader = imageLoader
    if (localPhotos) {
        androidx.activity.compose.BackHandler { localPhotos = false }
        LocalPhotosScreen(onBack = { localPhotos = false })
        return
    }
    if (current == null || loader == null) {
        PairScreen(busy = pairing, error = pairError, onScanned = ::pair, onOpenLocalPhotos = { localPhotos = true })
        return
    }

    val hdrThumbs by app.settings.hdrThumbnails.collectAsState(initial = false)
    HdrWindowMode(hdrThumbs)
    CompositionLocalProvider(
        LocalConnection provides current,
        LocalImageLoader provides loader.full,
        LocalThumbLoader provides loader.thumbs,
        LocalHdrThumbs provides hdrThumbs,
    ) {
        key(current) {
            val navController = rememberNavController()

            // While a screen animates in or out it still takes taps: tapping a folder right after going
            // back would hit the departing screen and open one of its subfolders, and a quick second
            // back would pop twice. Only the screen that is fully shown (resumed) may navigate.
            fun NavBackStackEntry.go(route: String) {
                if (lifecycle.currentState == Lifecycle.State.RESUMED) navController.navigate(route)
            }
            fun NavBackStackEntry.back() {
                if (lifecycle.currentState == Lifecycle.State.RESUMED) navController.popBackStack()
            }

            val jump: (com.tinyfish.jeekphoto.api.models.MediaItem, JumpTarget) -> Unit = { item, target ->
                PhotoJump.start(
                    item, target, current,
                    openFolder = { navController.currentBackStackEntry?.go(Routes.folder(it)) },
                    goHome = { navController.popBackStack(Routes.HOME, inclusive = false) },
                )
            }

            CompositionLocalProvider(LocalPhotoJump provides jump) {
                NavHost(navController, startDestination = Routes.HOME) {
                    composable(Routes.HOME) { entry ->
                        HomeScreen(
                            onOpenFolder = { entry.go(Routes.folder(it)) },
                            onOpenViewer = { entry.go(Routes.VIEWER) },
                            onOpenSettings = { entry.go(Routes.SETTINGS) },
                            onOpenSyncSettings = { entry.go(Routes.SYNC_SETTINGS) },
                            onOpenPerson = { key, name -> entry.go(Routes.person(key, name)) },
                        )
                    }
                    composable(Routes.FOLDER, arguments = listOf(navArgument("id") { type = NavType.LongType })) { entry ->
                        FolderScreen(
                            folderId = entry.arguments?.getLong("id") ?: 0,
                            onOpenFolder = { entry.go(Routes.folder(it)) },
                            onOpenViewer = { entry.go(Routes.VIEWER) },
                            onBack = { entry.back() },
                        )
                    }
                    composable(Routes.VIEWER) { entry ->
                        ViewerScreen(onClose = { entry.back() })
                    }
                    composable(Routes.OFFLINE_MANAGER) { entry ->
                        OfflineManagerScreen(
                            onOpenSet = { entry.go(Routes.offlineSet(it)) },
                            onBack = { entry.back() },
                        )
                    }
                    composable(Routes.OFFLINE_SET) { entry ->
                        OfflineSetScreen(
                            setId = entry.arguments?.getString("id") ?: "",
                            onOpenViewer = { entry.go(Routes.VIEWER) },
                            onBack = { entry.back() },
                        )
                    }
                    composable(
                        Routes.PERSON,
                        arguments = listOf(navArgument("key") { type = NavType.StringType }, navArgument("name") { type = NavType.StringType; defaultValue = "" }),
                    ) { entry ->
                        PersonScreen(
                            key = entry.arguments?.getString("key") ?: "",
                            initialName = entry.arguments?.getString("name") ?: "",
                            onOpenViewer = { entry.go(Routes.VIEWER) },
                            onBack = { entry.back() },
                        )
                    }
                    composable(Routes.SETTINGS) { entry ->
                        SettingsScreen(
                            onOpenSyncSettings = { entry.go(Routes.SYNC_SETTINGS) },
                            onOpenOfflineManager = { entry.go(Routes.OFFLINE_MANAGER) },
                            onBack = { entry.back() },
                        )
                    }
                    composable(Routes.SYNC_SETTINGS) { entry ->
                        SyncSettingsScreen(onBack = { entry.back() })
                    }
                    // Accept navigation state saved by versions that opened local photos as a separate screen.
                    composable(Routes.LOCAL_PHOTOS) { entry ->
                        LocalPhotosScreen(
                            onBack = { entry.back() },
                            onOpenSettings = { entry.go(Routes.SETTINGS) },
                            onOpenSyncSettings = { entry.go(Routes.SYNC_SETTINGS) },
                        )
                    }
                }
            }
        }
        UpdatePrompt()
    }
}
