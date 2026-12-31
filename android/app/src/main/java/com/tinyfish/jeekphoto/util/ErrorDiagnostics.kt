package com.tinyfish.jeekphoto.util

import com.tinyfish.jeekphoto.BuildConfig
import com.tinyfish.jeekphoto.api.infrastructure.Serializer
import com.tinyfish.jeekphoto.net.PairingException
import com.tinyfish.jeekphoto.net.ServerConnection
import java.io.EOFException
import java.io.IOException
import java.net.ConnectException
import java.net.NoRouteToHostException
import java.net.SocketException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.security.cert.CertificateException
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import javax.net.ssl.SSLException
import javax.net.ssl.SSLHandshakeException
import javax.net.ssl.SSLPeerUnverifiedException
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

/** One candidate server host attempt and why it failed. */
data class HostAttempt(
    val host: String,
    val isLan: Boolean? = null,
    val reason: String,
)

/**
 * Two-tier user-facing error payload designed for screenshot & developer diagnosis:
 * - [summary]: concise Chinese headline describing what failed and why (banners, list rows, toasts).
 * - [details]: compact structured multi-line context (time, version, stage, target/host/network,
 *   exception chain, HTTP status/body, host probe trail) with secrets redacted.
 */
data class DiagnosticError(
    val summary: String,
    val details: String,
    val timestampMs: Long = System.currentTimeMillis(),
) {
    fun toCopyText(): String = if (details.isBlank()) summary else "$summary\n$details"

    /** Compact single/multi-line string for reporting back to the PC server status API. */
    fun toCompactReport(maxLength: Int = 600): String {
        val combined = toCopyText().trim()
        return if (combined.length <= maxLength) combined else combined.take(maxLength - 1) + "…"
    }
}

/** Thrown when probing all configured/discovered server addresses fails. */
class ServerUnreachableException(
    val serverName: String,
    val networkDesc: String,
    val attempts: List<HostAttempt>,
    val lanDiscoveryNote: String? = null,
    val meshFallbackNote: String? = null,
    message: String = buildMessage(serverName, attempts),
) : IOException(message) {
    companion object {
        private fun buildMessage(serverName: String, attempts: List<HostAttempt>): String {
            val suffix = if (attempts.isEmpty()) "无可用候选地址" else ErrorDiagnostics.formatHostAttempts(attempts)
            return "无法连接服务器 $serverName：$suffix"
        }
    }
}

/**
 * Thrown by HostRewriteInterceptor to preserve BOTH the failing HTTP request (method/path/host/cause)
 * and any reconnect probe failure or retry failure instead of dropping reconnect diagnostics.
 */
class HostRequestException(
    val method: String,
    val path: String,
    val host: String,
    override val cause: IOException,
    val reconnectError: Throwable? = null,
    val retryHost: String? = null,
    val retryCause: IOException? = null,
) : IOException(buildMessage(method, path, host, cause, retryHost, retryCause), cause) {
    companion object {
        private fun buildMessage(
            method: String,
            path: String,
            host: String,
            cause: IOException,
            retryHost: String?,
            retryCause: IOException?,
        ): String {
            val primary = "$method $path @ $host: ${ErrorDiagnostics.describeThrowable(cause)}"
            return if (retryHost != null && retryCause != null) {
                "$primary; 重试 @ $retryHost: ${ErrorDiagnostics.describeThrowable(retryCause)}"
            } else {
                primary
            }
        }
    }
}

/** Thrown when an HTTP endpoint responds with a non-2xx status code, retaining full context. */
class HttpStatusException(
    val method: String,
    val path: String,
    val host: String?,
    val code: Int,
    val serverDetail: String? = null,
    val bodySnippet: String? = null,
) : IOException(buildMessage(method, path, host, code, serverDetail, bodySnippet)) {
    companion object {
        private fun buildMessage(
            method: String,
            path: String,
            host: String?,
            code: Int,
            serverDetail: String?,
            bodySnippet: String?,
        ): String = buildString {
            append("HTTP ").append(code)
            append(" (").append(method).append(' ').append(path)
            if (!host.isNullOrBlank()) append(" @ ").append(host)
            append(')')
            val detail = serverDetail?.takeIf { it.isNotBlank() } ?: bodySnippet?.takeIf { it.isNotBlank() }
            if (detail != null) append(": ").append(detail)
        }
    }
}

/** Pairing failure that carries structured developer diagnostics alongside a concise summary. */
class DiagnosticPairingException(
    summary: String,
    val details: String,
    cause: Throwable? = null,
) : PairingException(summary) {
    init {
        if (cause != null) initCause(cause)
    }
}

object ErrorDiagnostics {
    private val timeFormatter: DateTimeFormatter = DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm:ss")
    private val bearerRegex = Regex("""(?i)\bBearer\s+[A-Za-z0-9._~+/=-]+""")
    private val secretParamRegex = Regex("""(?i)\b(token|code|meshKey|pollSecret|password|secret)\s*([=:])\s*([^\s&,"'}\]）]+)""")

    fun format(
        operation: String,
        error: Throwable?,
        targetName: String? = null,
        host: String? = null,
        network: String? = null,
        extra: List<Pair<String, String>> = emptyList(),
        appVersion: String = "v${BuildConfig.VERSION_CODE}",
        nowMs: Long = System.currentTimeMillis(),
    ): DiagnosticError {
        if (error is DiagnosticPairingException) {
            return DiagnosticError(
                summary = error.message?.takeIf { it.isNotBlank() } ?: "$operation 失败",
                details = error.details,
                timestampMs = nowMs,
            )
        }

        val summary = classifySummary(operation, error)
        val lines = buildList {
            add("时间：${formatTime(nowMs)} · 版本：$appVersion")

            val stageLine = buildString {
                append(operation)
                when (error) {
                    is HostRequestException -> append(" (${error.method} ${error.path})")
                    is HttpStatusException -> append(" (${error.method} ${error.path})")
                }
            }
            add("阶段：$stageLine")

            val effectiveTarget = targetName?.takeIf { it.isNotBlank() }
                ?: (error as? ServerUnreachableException)?.serverName?.takeIf { it.isNotBlank() }
                ?: ((error as? HostRequestException)?.reconnectError as? ServerUnreachableException)?.serverName?.takeIf { it.isNotBlank() }
            val effectiveHost = when (error) {
                is HostRequestException -> error.retryHost?.let { "${error.host} -> $it" } ?: error.host
                is HttpStatusException -> error.host?.takeIf { it.isNotBlank() } ?: host
                else -> host
            }?.takeIf { it.isNotBlank() }
            val effectiveNetwork = network?.takeIf { it.isNotBlank() }
                ?: (error as? ServerUnreachableException)?.networkDesc?.takeIf { it.isNotBlank() }
                ?: ((error as? HostRequestException)?.reconnectError as? ServerUnreachableException)?.networkDesc?.takeIf { it.isNotBlank() }

            val envParts = buildList {
                if (effectiveTarget != null) add("目标：$effectiveTarget")
                if (effectiveHost != null) add("地址：$effectiveHost")
                if (effectiveNetwork != null) add("网络：$effectiveNetwork")
            }
            if (envParts.isNotEmpty()) add(envParts.joinToString(" · "))

            for ((label, value) in extra) {
                val clean = sanitize(value)
                if (clean.isNotEmpty()) add("$label：$clean")
            }

            when (error) {
                is HostRequestException -> {
                    add("原因：${describeThrowable(error.cause)}")
                    if (error.retryHost != null && error.retryCause != null) {
                        add("切换重试 (${error.retryHost})：${describeThrowable(error.retryCause)}")
                    }
                    appendReconnectDetails(error.reconnectError, this)
                }
                is ServerUnreachableException -> {
                    appendUnreachableDetails(error, prefix = "探测", out = this)
                }
                is HttpStatusException -> {
                    val detail = error.serverDetail?.takeIf { it.isNotBlank() } ?: error.bodySnippet?.takeIf { it.isNotBlank() }
                    val msg = if (detail != null) "HTTP ${error.code} · ${sanitize(detail, 180)}" else "HTTP ${error.code}"
                    add("响应：$msg")
                }
                null -> Unit
                else -> {
                    add("原因：${describeThrowable(error)}")
                }
            }
        }
        return DiagnosticError(
            summary = summary,
            details = lines.joinToString("\n"),
            timestampMs = nowMs,
        )
    }

    fun formatCustom(
        summary: String,
        operation: String,
        targetName: String? = null,
        host: String? = null,
        network: String? = null,
        reason: String? = null,
        attempts: List<HostAttempt> = emptyList(),
        extra: List<Pair<String, String>> = emptyList(),
        appVersion: String = "v${BuildConfig.VERSION_CODE}",
        nowMs: Long = System.currentTimeMillis(),
    ): DiagnosticError {
        val lines = buildList {
            add("时间：${formatTime(nowMs)} · 版本：$appVersion")
            add("阶段：$operation")
            val envParts = buildList {
                if (!targetName.isNullOrBlank()) add("目标：$targetName")
                if (!host.isNullOrBlank()) add("地址：$host")
                if (!network.isNullOrBlank()) add("网络：$network")
            }
            if (envParts.isNotEmpty()) add(envParts.joinToString(" · "))
            for ((label, value) in extra) {
                val clean = sanitize(value)
                if (clean.isNotEmpty()) add("$label：$clean")
            }
            if (!reason.isNullOrBlank()) {
                add("原因：${sanitize(reason, 220)}")
            }
            if (attempts.isNotEmpty()) {
                add("地址尝试：${formatHostAttempts(attempts)}")
            }
        }
        return DiagnosticError(
            summary = summary,
            details = lines.joinToString("\n"),
            timestampMs = nowMs,
        )
    }

    fun classifySummary(operation: String, error: Throwable?): String {
        if (error == null) return "$operation 失败"
        return when (error) {
            is PairingException -> error.message?.takeIf { it.isNotBlank() } ?: "$operation 失败"
            is ServerUnreachableException -> {
                val target = error.serverName.takeIf { it.isNotBlank() }?.let { " $it" }.orEmpty()
                "无法连接电脑$target（$operation）"
            }
            is HostRequestException -> {
                val effective = error.retryCause ?: error.cause
                classifyLeafThrowable(operation, effective)
            }
            is HttpStatusException -> classifyHttpCode(operation, error.code, error.serverDetail)
            else -> classifyLeafThrowable(operation, error)
        }
    }

    private fun classifyHttpCode(operation: String, code: Int, serverDetail: String?): String {
        val detailSuffix = serverDetail?.takeIf { it.isNotBlank() && it.length <= 40 }?.let { "：$it" }.orEmpty()
        return when (code) {
            401 -> "登录凭据已失效（HTTP 401，$operation）"
            403 -> "电脑拒绝访问（HTTP 403，$operation$detailSuffix）"
            404 -> "电脑端接口或文件不存在（HTTP 404，$operation$detailSuffix）"
            409 -> "操作冲突（HTTP 409，$operation$detailSuffix）"
            413 -> "文件超过限制（HTTP 413，$operation）"
            422 -> "电脑端不支持该操作（HTTP 422，$operation$detailSuffix）"
            429 -> "请求过于频繁（HTTP 429，$operation）"
            in 500..599 -> "电脑端服务出错（HTTP $code，$operation$detailSuffix）"
            else -> "服务器返回 HTTP $code（$operation$detailSuffix）"
        }
    }

    private fun classifyLeafThrowable(operation: String, error: Throwable): String {
        val root = rootCauseOf(error)
        return when {
            error is SocketTimeoutException || root is SocketTimeoutException -> "连接或响应超时（$operation）"
            error is UnknownHostException || root is UnknownHostException -> "域名解析失败（$operation）"
            error is NoRouteToHostException || root is NoRouteToHostException -> "网络不可达（$operation）"
            error is ConnectException || root is ConnectException -> "无法连接电脑（$operation）"
            error is SSLPeerUnverifiedException || root is SSLPeerUnverifiedException ||
                error is CertificateException || root is CertificateException -> "服务器证书校验失败（$operation）"
            error is SSLHandshakeException || root is SSLHandshakeException ||
                error is SSLException || root is SSLException -> "安全连接握手失败（$operation）"
            error is EOFException || root is EOFException -> "连接被意外中断（$operation）"
            error is SocketException || root is SocketException -> "网络连接异常中断（$operation）"
            error is SecurityException || root is SecurityException -> "缺少系统权限（$operation）"
            else -> "$operation 失败"
        }
    }

    private fun appendReconnectDetails(reconnectError: Throwable?, out: MutableList<String>) {
        if (reconnectError == null) return
        when (reconnectError) {
            is ServerUnreachableException -> appendUnreachableDetails(reconnectError, prefix = "重连探测", out = out)
            else -> out.add("重连探测：${describeThrowable(reconnectError)}")
        }
    }

    private fun appendUnreachableDetails(
        error: ServerUnreachableException,
        prefix: String,
        out: MutableList<String>,
    ) {
        if (error.attempts.isNotEmpty()) {
            out.add("$prefix：${formatHostAttempts(error.attempts)}")
        } else {
            out.add("$prefix：无候选地址")
        }
        error.lanDiscoveryNote?.takeIf { it.isNotBlank() }?.let { out.add("局域网发现：$it") }
        error.meshFallbackNote?.takeIf { it.isNotBlank() }?.let { out.add("Mesh 回退：$it") }
    }

    fun describeThrowable(t: Throwable): String {
        val topName = t.javaClass.simpleName.ifBlank { t.javaClass.name }
        val topMsg = sanitize(t.message, 180)
        val top = if (topMsg.isNotEmpty()) "$topName: $topMsg" else topName
        val root = rootCauseOf(t)
        if (root === t) return top
        val rootName = root.javaClass.simpleName.ifBlank { root.javaClass.name }
        val rootMsg = sanitize(root.message, 140)
        val rootDesc = if (rootMsg.isNotEmpty()) "$rootName: $rootMsg" else rootName
        if (top.contains(rootDesc)) return top
        return "$top <- $rootDesc"
    }

    fun formatHostAttempts(attempts: List<HostAttempt>, maxItems: Int = 6): String {
        if (attempts.isEmpty()) return "无"
        val shown = attempts.take(maxItems).joinToString("; ") { attempt ->
            val tier = when (attempt.isLan) {
                true -> "LAN/"
                false -> "外网/"
                null -> ""
            }
            "${attempt.host}($tier${sanitize(attempt.reason, 90)})"
        }
        return if (attempts.size > maxItems) "$shown; 等共 ${attempts.size} 个地址" else shown
    }

    fun extractHttpErrorDetail(rawBody: String?): Pair<String?, String?> {
        val trimmed = rawBody?.trim().orEmpty()
        if (trimmed.isEmpty()) return null to null
        val jsonDetail = runCatching {
            val obj = Serializer.kotlinxSerializationJson.parseToJsonElement(trimmed) as? JsonObject ?: return@runCatching null
            listOf("detail", "error", "message", "title")
                .firstNotNullOfOrNull { key -> (obj[key] as? JsonPrimitive)?.content?.takeIf { it.isNotBlank() } }
        }.getOrNull()?.let { sanitize(it, 160) }
        val snippet = sanitize(trimmed, 160)
        return jsonDetail to snippet
    }

    fun sanitize(raw: String?, maxLength: Int = 220): String {
        if (raw.isNullOrBlank()) return ""
        var cleaned = raw.replace('\r', ' ').replace('\n', ' ').replace(Regex("\\s+"), " ").trim()
        cleaned = bearerRegex.replace(cleaned, "Bearer ***")
        cleaned = secretParamRegex.replace(cleaned) { m -> "${m.groupValues[1]}${m.groupValues[2]}***" }
        return if (cleaned.length <= maxLength) cleaned else cleaned.take(maxLength - 1) + "…"
    }

    fun formatTime(epochMs: Long): String =
        Instant.ofEpochMilli(epochMs).atZone(ZoneId.systemDefault()).format(timeFormatter)

    fun formatHttpFailure(
        connection: ServerConnection,
        operation: String,
        method: String,
        path: String,
        code: Int,
        rawErrorBody: String?,
        extra: List<Pair<String, String>> = emptyList(),
    ): DiagnosticError {
        val (detail, snippet) = extractHttpErrorDetail(rawErrorBody)
        val ex = HttpStatusException(
            method = method,
            path = path,
            host = connection.activeHost,
            code = code,
            serverDetail = detail,
            bodySnippet = snippet,
        )
        return format(
            operation = operation,
            error = ex,
            targetName = connection.config.serverName,
            host = connection.activeHost,
            network = connection.currentNetworkDescription(),
            extra = extra,
        )
    }

    fun formatConnectionError(
        connection: ServerConnection,
        operation: String,
        error: Throwable,
        extra: List<Pair<String, String>> = emptyList(),
    ): DiagnosticError = format(
        operation = operation,
        error = error,
        targetName = connection.config.serverName,
        host = connection.activeHost,
        network = connection.currentNetworkDescription(),
        extra = extra,
    )

    private fun rootCauseOf(t: Throwable): Throwable {
        var cur = t
        val seen = HashSet<Throwable>()
        while (cur.cause != null && cur.cause !== cur && seen.add(cur)) {
            cur = cur.cause!!
        }
        return cur
    }
}
