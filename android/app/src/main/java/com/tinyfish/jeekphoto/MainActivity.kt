package com.tinyfish.jeekphoto

import android.content.Intent
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.foundation.layout.Box
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.testTagsAsResourceId
import androidx.lifecycle.lifecycleScope
import com.tinyfish.jeekphoto.ui.AppRoot
import com.tinyfish.jeekphoto.ui.theme.JeekPhotoTheme
import com.tinyfish.jeekphoto.update.AppUpdater
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {
    /** A jeekphoto://pair link that opened the app (QR code scanned by another app, or adb). */
    private val pendingPairLink = mutableStateOf<String?>(null)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        if (AppUpdater.handleStatus(this, intent)) {
            // The installer callback is consumed once, including after process replacement.
            intent = Intent(this, MainActivity::class.java)
        } else {
            pendingPairLink.value = pairLinkOf(intent)
        }
        setContent {
            JeekPhotoTheme {
                // Test tags double as resource ids so adb/uiautomator can find controls.
                Box(Modifier.semantics { testTagsAsResourceId = true }) {
                    AppRoot(
                        pendingPairLink = pendingPairLink.value,
                        onPairLinkConsumed = { pendingPairLink.value = null },
                    )
                }
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        if (AppUpdater.handleStatus(this, intent)) {
            setIntent(Intent(this, MainActivity::class.java))
        } else {
            pairLinkOf(intent)?.let { pendingPairLink.value = it }
        }
    }

    override fun onResume() {
        super.onResume()
        JeekPhotoApp.instance.connection.value?.preferLanIfAvailable()
        JeekPhotoApp.instance.connection.value?.refreshMeshIfStale()
        JeekPhotoApp.instance.lanPairing.onAppForegrounded()
        lifecycleScope.launch { AppUpdater.recover(this@MainActivity) }
    }

    private fun pairLinkOf(intent: Intent?): String? =
        intent?.data?.takeIf { it.scheme == "jeekphoto" && it.host == "pair" }?.toString()
}
