package com.tinyfish.jeekphoto.data

import android.os.Build
import android.os.SystemClock
import com.jeektools.sync.LanDiscoveryCooldownGate as SharedCooldownGate
import com.tinyfish.jeekphoto.net.ActiveLanPairingSession
import com.tinyfish.jeekphoto.net.DiscoveredLanServer
import com.tinyfish.jeekphoto.net.LanDiscovery
import com.tinyfish.jeekphoto.net.LanPairPollOutcome
import com.tinyfish.jeekphoto.net.LanPairingClient
import com.tinyfish.jeekphoto.net.PairingOutcome
import com.tinyfish.jeekphoto.util.ErrorDiagnostics
import java.net.InetAddress
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

sealed interface LanPairingUiState {
    data object Idle : LanPairingUiState
    data class PromptConnect(
        val server: DiscoveredLanServer,
        val alreadyPairedOther: Boolean,
    ) : LanPairingUiState

    data class Requesting(val server: DiscoveredLanServer) : LanPairingUiState

    data class WaitingDesktopConfirm(
        val server: DiscoveredLanServer,
        val code: String,
        val remainingSeconds: Int,
    ) : LanPairingUiState

    data class ResultError(
        val server: DiscoveredLanServer,
        val message: String,
        val details: String? = null,
    ) : LanPairingUiState
}

/**
 * Pure filtering logic for LAN discovery: excludes any server already paired (active or mesh)
 * and any server previously declined by the user.
 */
fun filterDiscoverableLanServers(
    discovered: List<DiscoveredLanServer>,
    currentPairing: PairingConfig?,
    meshServers: List<MeshServerEntry>,
    ignoredServers: List<IgnoredLanServer>,
): List<DiscoveredLanServer> = discovered.filter { candidate ->
    val isCurrentPaired = currentPairing != null && (
        (currentPairing.serverDeviceId.isNotBlank() &&
            candidate.serverId.isNotBlank() &&
            currentPairing.serverDeviceId.equals(candidate.serverId, ignoreCase = true)) ||
            currentPairing.fingerprint.equals(candidate.fingerprint, ignoreCase = true)
        )
    if (isCurrentPaired) return@filter false

    val isMeshKnown = meshServers.any { peer ->
        (peer.deviceId.isNotBlank() && candidate.serverId.isNotBlank() &&
            peer.deviceId.equals(candidate.serverId, ignoreCase = true)) ||
            peer.fingerprint.equals(candidate.fingerprint, ignoreCase = true)
    }
    if (isMeshKnown) return@filter false

    val isIgnored = ignoredServers.any { it.matches(candidate.serverId, candidate.fingerprint) }
    !isIgnored
}

/**
 * Pure cooldown gate for foreground-triggered LAN discovery checks, backed by
 * [com.jeektools.sync.LanDiscoveryCooldownGate].
 */
class LanDiscoveryCooldownGate(
    initialCooldownMs: Long = LanPairingCoordinator.DEFAULT_COOLDOWN_MS,
    clockMs: () -> Long = { SystemClock.elapsedRealtime() },
) {
    private val delegate = SharedCooldownGate(initialCooldownMs, clockMs)

    val cooldownMs: Long get() = delegate.cooldownMs
    val checkCount: Int get() = delegate.checkCount
    val skipCount: Int get() = delegate.skipCount
    val lastCheckAt: Long get() = delegate.lastCheckAt

    fun remainingMs(): Long = delegate.remainingMs()
    fun tryAcquireAutoCheck(): Boolean = delegate.tryAcquireAutoCheck()
    fun markCheckedNow() = delegate.markCheckedNow()
    fun reset() = delegate.reset()
    fun setCooldownMs(valueMs: Long?) = delegate.setCooldownMs(valueMs)
}

/** Persistence abstraction used by [LanPairingCoordinator], implemented by [Settings]. */
interface LanPairingStore {
    suspend fun currentPairing(): PairingConfig?
    suspend fun getOrCreateClientDeviceId(): String
    suspend fun currentMeshServers(): List<MeshServerEntry>
    suspend fun currentIgnoredLanServers(): List<IgnoredLanServer>
    suspend fun ignoreLanServer(server: DiscoveredLanServer)
    suspend fun clearIgnoredLanServers()
}

/**
 * Coordinates foreground-triggered LAN server discovery (unpaired only, with cooldown throttling),
 * ignored-server persistence, and 2-digit confirmation pairing.
 */
class LanPairingCoordinator(
    private val scope: CoroutineScope,
    private val store: LanPairingStore,
    private val isLanNetworkAvailable: () -> Boolean,
    private val isPaired: () -> Boolean,
    private val onPaired: suspend (PairingOutcome) -> Unit,
    private val discover: suspend (timeoutMs: Int, port: Int, target: InetAddress?) -> List<DiscoveredLanServer> =
        { timeoutMs, port, target -> LanDiscovery.discoverLanServers(timeoutMs, port, target) },
    clockMs: () -> Long = { SystemClock.elapsedRealtime() },
    initialCooldownMs: Long = DEFAULT_COOLDOWN_MS,
) {
    companion object {
        /** Default cooldown between automatic foreground LAN discovery checks (5 minutes). */
        const val DEFAULT_COOLDOWN_MS: Long = 5 * 60 * 1000L
    }

    private val cooldownGate = LanDiscoveryCooldownGate(initialCooldownMs, clockMs)

    private val _uiState = MutableStateFlow<LanPairingUiState>(LanPairingUiState.Idle)
    val uiState: StateFlow<LanPairingUiState> = _uiState

    private val _isScanning = MutableStateFlow(false)
    val isScanning: StateFlow<Boolean> = _isScanning

    private val _lastScanMessage = MutableStateFlow<String?>(null)
    val lastScanMessage: StateFlow<String?> = _lastScanMessage

    private val _lastConnectedMessage = MutableStateFlow<String?>(null)
    val lastConnectedMessage: StateFlow<String?> = _lastConnectedMessage

    val cooldownMs: Long get() = cooldownGate.cooldownMs

    // Debug-only discovery target override (set via LanPairingDebugReceiver on emulator).
    @Volatile
    var debugTargetHost: String? = null
        private set

    @Volatile
    var debugTargetPort: Int = LanDiscovery.DEFAULT_PORT
        private set

    @Volatile
    var lastSkipReason: String? = null
        private set

    @Volatile
    private var activeSession: ActiveLanPairingSession? = null

    private var scanJob: Job? = null
    private var pairingJob: Job? = null

    val autoCheckCount: Int get() = cooldownGate.checkCount
    val cooldownSkipCount: Int get() = cooldownGate.skipCount
    val lastCheckAt: Long get() = cooldownGate.lastCheckAt

    fun cooldownRemainingMs(): Long = cooldownGate.remainingMs()

    fun setDebugTarget(host: String?, port: Int = LanDiscovery.DEFAULT_PORT) {
        debugTargetHost = host?.trim()?.takeIf { it.isNotEmpty() }
        debugTargetPort = if (port in 1..65535) port else LanDiscovery.DEFAULT_PORT
    }

    fun setCooldownMsForTesting(valueMs: Long?) {
        cooldownGate.setCooldownMs(valueMs)
    }

    fun resetCooldown() {
        cooldownGate.reset()
        lastSkipReason = null
    }

    fun consumeConnectedMessage() {
        _lastConnectedMessage.value = null
    }

    /**
     * Triggered when the user switches to / resumes the app.
     * Skips automatic discovery immediately when already paired; otherwise runs a single LAN
     * discovery check and enforces [cooldownMs] before checking again automatically.
     */
    fun onAppForegrounded(): Boolean {
        if (isPaired()) {
            lastSkipReason = "already_paired"
            return false
        }
        if (_uiState.value !is LanPairingUiState.Idle) {
            lastSkipReason = "busy"
            return false
        }
        if (debugTargetHost == null && !isLanNetworkAvailable()) {
            lastSkipReason = "not_lan_network"
            return false
        }
        if (!cooldownGate.tryAcquireAutoCheck()) {
            lastSkipReason = "cooldown"
            return false
        }
        lastSkipReason = null
        launchDiscovery(manual = false)
        return true
    }

    /** Manually triggered from Settings / PairScreen; bypasses cooldown and paired skip. */
    fun scanManually() {
        if (_uiState.value !is LanPairingUiState.Idle && _uiState.value !is LanPairingUiState.ResultError) {
            return
        }
        if (_uiState.value is LanPairingUiState.ResultError) {
            _uiState.value = LanPairingUiState.Idle
        }
        cooldownGate.markCheckedNow()
        lastSkipReason = null
        launchDiscovery(manual = true)
    }

    /** Clears all remembered ignored servers, resets cooldown, and immediately scans LAN again. */
    fun resetIgnoredAndRescan() {
        scope.launch {
            store.clearIgnoredLanServers()
            resetCooldown()
            scanManually()
        }
    }

    internal suspend fun awaitScanForTesting() {
        scanJob?.join()
    }

    private fun launchDiscovery(manual: Boolean) {
        if (_isScanning.value) return
        scanJob?.cancel()
        scanJob = scope.launch {
            _isScanning.value = true
            if (manual) _lastScanMessage.value = null
            try {
                val targetAddr = debugTargetHost?.let { host ->
                    runCatching { InetAddress.getByName(host) }.getOrNull()
                }
                val port = if (targetAddr != null) debugTargetPort else LanDiscovery.DEFAULT_PORT
                val discovered = discover(1000, port, targetAddr)
                val currentPairing = store.currentPairing()
                if (!manual && currentPairing != null) {
                    lastSkipReason = "already_paired"
                    return@launch
                }
                val meshServers = store.currentMeshServers()
                val ignored = store.currentIgnoredLanServers()
                val eligible = filterDiscoverableLanServers(discovered, currentPairing, meshServers, ignored)

                if (eligible.isNotEmpty()) {
                    if (_uiState.value is LanPairingUiState.Idle) {
                        _uiState.value = LanPairingUiState.PromptConnect(
                            server = eligible.first(),
                            alreadyPairedOther = currentPairing != null,
                        )
                    }
                    if (manual) _lastScanMessage.value = null
                } else if (manual) {
                    _lastScanMessage.value = if (discovered.isEmpty()) {
                        "未发现局域网内的 JeekPhoto 电脑。"
                    } else {
                        "局域网内的电脑均已配对或已忽略。"
                    }
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                if (manual) {
                    val diag = ErrorDiagnostics.format(
                        operation = "局域网扫描",
                        error = e,
                    )
                    _lastScanMessage.value = "${diag.summary}\n${diag.details}"
                }
            } finally {
                _isScanning.value = false
            }
        }
    }

    /** User declined the connection prompt: persist this server as ignored so we won't ask again. */
    fun rejectPrompt(server: DiscoveredLanServer) {
        _uiState.value = LanPairingUiState.Idle
        scope.launch {
            store.ignoreLanServer(server)
        }
    }

    /** User accepted the connection prompt: initiate LAN 2-digit confirmation pairing. */
    fun acceptPrompt(server: DiscoveredLanServer) {
        pairingJob?.cancel()
        activeSession = null
        _uiState.value = LanPairingUiState.Requesting(server)
        pairingJob = scope.launch {
            var startedSession: ActiveLanPairingSession? = null
            try {
                val deviceName = "${Build.MANUFACTURER} ${Build.MODEL}".trim().ifEmpty { "Android 设备" }
                val existingDeviceId = store.getOrCreateClientDeviceId()
                val session = LanPairingClient.startPairing(server, deviceName, existingDeviceId)
                startedSession = session
                activeSession = session

                val countdownJob = launch {
                    while (isActive) {
                        val rem = ((session.expiresAtMs - System.currentTimeMillis() + 999L) / 1000L)
                            .toInt()
                            .coerceAtLeast(0)
                        val cur = _uiState.value
                        if (cur is LanPairingUiState.WaitingDesktopConfirm) {
                            _uiState.value = cur.copy(remainingSeconds = rem)
                        }
                        if (rem <= 0) break
                        delay(500)
                    }
                }

                val initialSec = ((session.expiresAtMs - System.currentTimeMillis() + 999L) / 1000L)
                    .toInt()
                    .coerceAtLeast(1)
                _uiState.value = LanPairingUiState.WaitingDesktopConfirm(
                    server = server,
                    code = session.code,
                    remainingSeconds = initialSec,
                )

                try {
                    while (isActive) {
                        val outcome = try {
                            LanPairingClient.pollStatus(session)
                        } catch (e: CancellationException) {
                            throw e
                        } catch (_: Exception) {
                            if (System.currentTimeMillis() >= session.expiresAtMs) {
                                LanPairPollOutcome.Expired
                            } else {
                                delay(1000)
                                continue
                            }
                        }

                        when (outcome) {
                            is LanPairPollOutcome.Pending -> {
                                if (System.currentTimeMillis() >= session.expiresAtMs) {
                                    _uiState.value = LanPairingUiState.ResultError(
                                        server,
                                        "配对请求已超时，请重新发起。",
                                    )
                                    break
                                }
                            }
                            is LanPairPollOutcome.Approved -> {
                                activeSession = null
                                onPaired(outcome.outcome)
                                _uiState.value = LanPairingUiState.Idle
                                _lastConnectedMessage.value = "已连接到 ${outcome.outcome.config.serverName}"
                                break
                            }
                            is LanPairPollOutcome.Rejected -> {
                                activeSession = null
                                val msg = when (outcome.reason) {
                                    "wrong_code" -> "电脑端选择的数字不匹配，连接已被拒绝。"
                                    else -> "电脑端已拒绝本次连接请求。"
                                }
                                _uiState.value = LanPairingUiState.ResultError(server, msg)
                                break
                            }
                            LanPairPollOutcome.Expired -> {
                                activeSession = null
                                _uiState.value = LanPairingUiState.ResultError(
                                    server,
                                    "配对请求已超时，请重新发起。",
                                )
                                break
                            }
                            LanPairPollOutcome.Cancelled -> {
                                activeSession = null
                                _uiState.value = LanPairingUiState.Idle
                                break
                            }
                        }
                    }
                } finally {
                    countdownJob.cancel()
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                activeSession = null
                val diag = ErrorDiagnostics.format(
                    operation = "局域网配对",
                    error = e,
                    targetName = server.name,
                    extra = if (server.hosts.isNotEmpty()) listOf("候选地址" to server.hosts.joinToString()) else emptyList(),
                )
                _uiState.value = LanPairingUiState.ResultError(
                    server = server,
                    message = diag.summary,
                    details = diag.details,
                )
            } finally {
                if (activeSession == startedSession) {
                    activeSession = null
                }
            }
        }
    }

    /** Cancels an in-flight LAN pairing request and notifies the desktop to close its popup. */
    fun cancelPairing() {
        val session = activeSession
        activeSession = null
        pairingJob?.cancel()
        pairingJob = null
        _uiState.value = LanPairingUiState.Idle
        if (session != null) {
            scope.launch(Dispatchers.IO) {
                LanPairingClient.cancelPairing(session)
            }
        }
    }

    fun dismissError() {
        if (_uiState.value is LanPairingUiState.ResultError) {
            _uiState.value = LanPairingUiState.Idle
        }
    }
}
