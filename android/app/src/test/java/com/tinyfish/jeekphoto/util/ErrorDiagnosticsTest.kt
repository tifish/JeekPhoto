package com.tinyfish.jeekphoto.util

import com.tinyfish.jeekphoto.api.models.SyncCategory
import com.tinyfish.jeekphoto.data.PhotoSyncStore
import com.tinyfish.jeekphoto.data.SyncRunState
import java.net.ConnectException
import java.net.SocketTimeoutException
import java.nio.file.Files
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ErrorDiagnosticsTest {
    @Test
    fun hostRequestTimeoutWithReconnectProbesIncludesFullDiagnosticContext() {
        val initialTimeout = SocketTimeoutException(
            "failed to connect to /192.168.0.109 (port 52443) from /192.168.0.107 (port 46312) after 8000ms",
        )
        val reconnectErr = ServerUnreachableException(
            serverName = "FXT",
            networkDesc = "Wi-Fi (LAN优先)",
            attempts = listOf(
                HostAttempt("192.168.0.109:52443", isLan = true, reason = "SocketTimeoutException: timeout 3000ms"),
                HostAttempt("fxt.example.com:52443", isLan = false, reason = "ConnectException: ECONNREFUSED"),
            ),
            lanDiscoveryNote = "未发现同指纹节点",
            meshFallbackNote = "无可切换的在线 Mesh 节点",
        )
        val wrapped = HostRequestException(
            method = "GET",
            path = "/api/v1/sync/config",
            host = "192.168.0.109:52443",
            cause = initialTimeout,
            reconnectError = reconnectErr,
        )

        val diag = ErrorDiagnostics.format(
            operation = "获取同步配置",
            error = wrapped,
            targetName = "FXT",
            host = "192.168.0.109:52443",
            network = "Wi-Fi (LAN优先)",
            extra = listOf("触发" to "手动同步"),
            appVersion = "v215",
            nowMs = 1_700_000_000_000L,
        )

        assertEquals("连接或响应超时（获取同步配置）", diag.summary)
        assertTrue(diag.details.contains("版本：v215"))
        assertTrue(diag.details.contains("阶段：获取同步配置 (GET /api/v1/sync/config)"))
        assertTrue(diag.details.contains("目标：FXT"))
        assertTrue(diag.details.contains("地址：192.168.0.109:52443"))
        assertTrue(diag.details.contains("网络：Wi-Fi (LAN优先)"))
        assertTrue(diag.details.contains("触发：手动同步"))
        assertTrue(diag.details.contains("SocketTimeoutException"))
        assertTrue(diag.details.contains("重连探测：192.168.0.109:52443(LAN/SocketTimeoutException: timeout 3000ms)"))
        assertTrue(diag.details.contains("fxt.example.com:52443(外网/ConnectException: ECONNREFUSED)"))
        assertTrue(diag.details.contains("局域网发现：未发现同指纹节点"))
        assertTrue(diag.details.contains("Mesh 回退：无可切换的在线 Mesh 节点"))
    }

    @Test
    fun httpStatusExceptionClassifiesAndIncludesServerDetail() {
        val (detail, snippet) = ErrorDiagnostics.extractHttpErrorDetail("""{"detail":"同步目录磁盘空间不足"}""")
        val ex = HttpStatusException(
            method = "POST",
            path = "/api/v1/sync/upload",
            host = "192.168.0.109:52443",
            code = 507,
            serverDetail = detail,
            bodySnippet = snippet,
        )

        val diag = ErrorDiagnostics.format(
            operation = "上传照片",
            error = ex,
            targetName = "FXT",
            extra = listOf("文件" to "IMG_001.jpg"),
            appVersion = "v215",
        )

        assertEquals("电脑端服务出错（HTTP 507，上传照片：同步目录磁盘空间不足）", diag.summary)
        assertTrue(diag.details.contains("POST /api/v1/sync/upload"))
        assertTrue(diag.details.contains("响应：HTTP 507 · 同步目录磁盘空间不足"))
        assertTrue(diag.details.contains("文件：IMG_001.jpg"))
    }

    @Test
    fun sanitizeRedactsBearerTokensAndSecrets() {
        val dirty = "Authorization: Bearer abc123.def_456 token=topsecret123 meshKey:deadbeef code=998877 pollSecret=xyz"
        val clean = ErrorDiagnostics.sanitize(dirty)

        assertFalse(clean.contains("abc123"))
        assertFalse(clean.contains("topsecret123"))
        assertFalse(clean.contains("deadbeef"))
        assertFalse(clean.contains("998877"))
        assertFalse(clean.contains("xyz"))
        assertTrue(clean.contains("Bearer ***"))
        assertTrue(clean.contains("token=***"))
        assertTrue(clean.contains("meshKey:***"))
        assertTrue(clean.contains("code=***"))
        assertTrue(clean.contains("pollSecret=***"))
    }

    @Test
    fun photoSyncStorePersistsErrorDetailAcrossRestartAndClearsOnSuccess() {
        val dir = Files.createTempDirectory("photo-sync-error-").toFile()
        try {
            val file = dir.resolve("state.json")
            val store1 = PhotoSyncStore(
                storageFile = file,
                scheduleOneTime = { _, _, _, _ -> },
                scheduleWatch = { _, _ -> },
                cancelWork = {},
            )
            store1.beginRun(SyncCategory.PHOTOS, "获取同步配置")
            store1.finishRun(
                uploaded = 0,
                downloaded = 0,
                deletedRemote = 0,
                deletedLocal = 0,
                error = "无法连接电脑（获取同步配置）",
                errorDetail = "阶段：获取同步配置\n原因：ConnectException: ECONNREFUSED",
                showBannerIfIdle = true,
            )

            val store2 = PhotoSyncStore(
                storageFile = file,
                scheduleOneTime = { _, _, _, _ -> },
                scheduleWatch = { _, _ -> },
                cancelWork = {},
            )
            assertEquals(SyncRunState.ERROR, store2.status.value.state)
            assertEquals("无法连接电脑（获取同步配置）", store2.status.value.error)
            assertEquals("阶段：获取同步配置\n原因：ConnectException: ECONNREFUSED", store2.status.value.errorDetail)
            assertNotNull(store2.status.value.errorAt)

            store2.finishRun(
                uploaded = 1,
                downloaded = 0,
                deletedRemote = 0,
                deletedLocal = 0,
                error = null,
                showBannerIfIdle = false,
            )
            assertNull(store2.status.value.error)
            assertNull(store2.status.value.errorDetail)
            assertNull(store2.status.value.errorAt)
        } finally {
            dir.deleteRecursively()
        }
    }
}
