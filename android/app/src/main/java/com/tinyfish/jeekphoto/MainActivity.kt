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
import com.tinyfish.jeekphoto.ui.AppRoot
import com.tinyfish.jeekphoto.ui.theme.JeekPhotoTheme

class MainActivity : ComponentActivity() {
    /** A jeekphoto://pair link that opened the app (QR code scanned by another app, or adb). */
    private val pendingPairLink = mutableStateOf<String?>(null)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        pendingPairLink.value = pairLinkOf(intent)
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
        pairLinkOf(intent)?.let { pendingPairLink.value = it }
    }

    private fun pairLinkOf(intent: Intent?): String? =
        intent?.data?.takeIf { it.scheme == "jeekphoto" && it.host == "pair" }?.toString()
}
