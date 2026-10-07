package com.tinyfish.jeekphoto.data

import android.net.Uri

/** Contents of the server's pairing QR code: jeekphoto://pair?v=1&n=&h=&fp=&c= */
data class PairingUri(
    val serverName: String,
    val hosts: List<String>,
    val fingerprint: String,
    val code: String,
) {
    companion object {
        fun parse(text: String): PairingUri? {
            val uri = runCatching { Uri.parse(text.trim()) }.getOrNull() ?: return null
            if (uri.scheme != "jeekphoto" || uri.host != "pair") return null
            val hosts = uri.getQueryParameter("h")?.split(',')?.map { it.trim() }?.filter { it.isNotEmpty() } ?: return null
            val fingerprint = uri.getQueryParameter("fp")?.uppercase() ?: return null
            val code = uri.getQueryParameter("c") ?: return null
            if (hosts.isEmpty() || fingerprint.length != 64 || code.isEmpty()) return null
            return PairingUri(uri.getQueryParameter("n") ?: "", hosts, fingerprint, code)
        }
    }
}
