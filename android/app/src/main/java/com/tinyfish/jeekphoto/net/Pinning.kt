package com.tinyfish.jeekphoto.net

import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.X509TrustManager
import okhttp3.OkHttpClient
import okhttp3.Protocol

/**
 * Trusts exactly one certificate: the server's self-signed certificate whose SHA-256 came in
 * the pairing QR code. No CA and no host name are involved, so the server can be reached by
 * any address (DDNS, LAN IP) and the certificate never expires on us.
 */
class PinnedTrustManager(private val fingerprint: String) : X509TrustManager {
    override fun checkServerTrusted(chain: Array<out X509Certificate>, authType: String?) {
        val leaf = chain.firstOrNull() ?: throw CertificateException("Empty certificate chain")
        if (sha256Hex(leaf.encoded) != fingerprint.uppercase()) {
            throw CertificateException("Server certificate does not match the paired fingerprint")
        }
    }

    override fun checkClientTrusted(chain: Array<out X509Certificate>, authType: String?) =
        throw CertificateException("Client certificates are not used")

    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()

    companion object {
        fun sha256Hex(bytes: ByteArray): String =
            MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02X".format(it) }
    }
}

/** An OkHttp builder that only talks to the pinned server, over HTTP/2 when possible. */
fun pinnedClientBuilder(fingerprint: String): OkHttpClient.Builder {
    val trustManager = PinnedTrustManager(fingerprint)
    val sslContext = SSLContext.getInstance("TLS").apply { init(null, arrayOf(trustManager), null) }
    return OkHttpClient.Builder()
        .sslSocketFactory(sslContext.socketFactory, trustManager)
        // The pinned certificate is the identity; host names are whatever address works today.
        .hostnameVerifier { _, _ -> true }
        .protocols(listOf(Protocol.HTTP_2, Protocol.HTTP_1_1))
        .connectTimeout(8, TimeUnit.SECONDS)
        .readTimeout(60, TimeUnit.SECONDS)
}
