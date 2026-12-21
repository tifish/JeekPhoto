package com.tinyfish.jeekphoto.data

import com.jeektools.sync.MeshNodeEntry
import com.jeektools.sync.MeshTrust
import com.tinyfish.jeekphoto.api.models.MeshPeerDto
import com.tinyfish.jeekphoto.api.models.MeshRevocationDto

/** Result of merging a remote mesh directory and revocation set into the phone's local server list. */
data class MeshMergeResult(
    val servers: List<MeshServerEntry>,
    val revoked: Map<String, Long>,
    val newlyRevokedIds: List<String>,
    val localDeviceRevoked: Boolean,
    val activeServerRevoked: Boolean,
    val updatedMeshId: String?,
    val updatedMeshKey: String?,
)

/**
 * Pure, testable merger for the phone's decentralized mesh server list.
 * Enforces:
 * - Strict validation of server device IDs, 64-hex DER SHA-256 certificate pins, and host:port endpoints.
 * - Certificate pin immutability (rejects gossip attempts to silently swap an already-known server's pin).
 * - Revocation-wins semantics (including detecting revocation of the phone itself or its active server).
 * - Default syncEnabled = false for all mesh-discovered servers until explicitly enabled by the user.
 */
object MeshDirectoryMerger {
    fun merge(
        localDeviceId: String,
        activeServerDeviceId: String,
        activeServerFingerprint: String,
        existingServers: List<MeshServerEntry>,
        existingRevoked: Map<String, Long>,
        meshId: String?,
        meshKey: String?,
        remoteDirectory: List<MeshPeerDto>?,
        remoteRevoked: List<MeshRevocationDto>?,
        introducerName: String,
        directServerDeviceId: String? = null,
    ): MeshMergeResult {
        val validMeshId = meshId?.trim()?.takeIf { MeshTrust.isValidHex32(it) }?.lowercase()
        val validMeshKey = meshKey?.trim()?.takeIf { MeshTrust.isValidHex64(it) }?.lowercase()

        val localRevokedClean = existingRevoked
            .filter { (k, v) -> MeshTrust.isValidDeviceId(k) && v > 0L }
        val localDeviceRevoked = localDeviceId.isNotBlank() &&
            (remoteRevoked.orEmpty().any { it.deviceId == localDeviceId && it.revokedAtMs > 0L } ||
                localRevokedClean[localDeviceId]?.let { it > 0L } == true)

        val existingById = existingServers
            .filter { MeshTrust.isValidDeviceId(it.deviceId) && MeshTrust.isValidHex64(it.fingerprint) }
            .associateBy { it.deviceId }

        val pinnedById = HashMap<String, String>(existingById.size + 1)
        for ((id, server) in existingById) {
            pinnedById[id] = server.fingerprint
        }
        if (MeshTrust.isValidDeviceId(activeServerDeviceId) && MeshTrust.isValidHex64(activeServerFingerprint)) {
            pinnedById.putIfAbsent(activeServerDeviceId, activeServerFingerprint)
        }

        val localDir = existingById.mapValues { (_, s) ->
            MeshNodeEntry(
                deviceId = s.deviceId,
                name = s.name,
                platform = "windows",
                role = "server",
                pin = s.fingerprint,
                lanHosts = s.lanHosts,
                publicHost = s.publicHost,
                updatedAt = s.updatedAtMs,
                introducedBy = s.introducedBy,
            )
        }

        val incomingDir = remoteDirectory?.mapNotNull { dto ->
            if (!isValidIncomingServer(dto)) return@mapNotNull null
            val id = dto.deviceId.trim()
            val isExplicitDirect = directServerDeviceId != null && id == directServerDeviceId
            val existingPin = pinnedById[id]
            if (!isExplicitDirect && existingPin != null && !existingPin.equals(dto.fingerprint.trim(), ignoreCase = true)) {
                // Reject pin-hijacking attempts via gossip.
                return@mapNotNull null
            }
            MeshNodeEntry(
                deviceId = id,
                name = dto.name,
                platform = dto.platform,
                role = "server",
                pin = dto.fingerprint.trim(),
                lanHosts = dto.lanHosts,
                publicHost = dto.publicHost.orEmpty(),
                updatedAt = dto.updatedAtMs,
                introducedBy = dto.introducedBy.orEmpty(),
            )
        }

        val incomingRevoked = remoteRevoked
            ?.filter { MeshTrust.isValidDeviceId(it.deviceId) && it.revokedAtMs > 0L }
            ?.groupBy { it.deviceId }
            ?.mapValues { (_, items) -> items.maxOf { it.revokedAtMs } }

        val merged = MeshTrust.mergeTypedDirectory(
            localDirectory = localDir,
            localRevoked = localRevokedClean,
            remoteDirectory = incomingDir,
            remoteRevoked = incomingRevoked,
            localDeviceId = localDeviceId,
            introducerName = introducerName,
        )

        val nextServers = merged.directory.values
            .filter { it.role == "server" && MeshTrust.isConnectable(it) }
            .map { node ->
                val prev = existingById[node.deviceId]
                val isDirect = directServerDeviceId != null && node.deviceId == directServerDeviceId
                MeshServerEntry(
                    deviceId = node.deviceId,
                    name = node.name,
                    fingerprint = if (prev != null && !isDirect && MeshTrust.isValidHex64(prev.fingerprint)) {
                        prev.fingerprint.uppercase()
                    } else {
                        node.pin.uppercase()
                    },
                    lanHosts = node.lanHosts,
                    publicHost = node.publicHost,
                    source = if (isDirect || prev?.source == "direct") "direct" else "mesh",
                    introducedBy = node.introducedBy.ifEmpty { prev?.introducedBy.orEmpty() },
                    syncEnabled = if (isDirect) true else (prev?.syncEnabled ?: false),
                    updatedAtMs = maxOf(prev?.updatedAtMs ?: 0L, node.updatedAt),
                )
            }
            .sortedBy { it.name.lowercase() }

        val activeServerRevoked = activeServerDeviceId.isNotBlank() &&
            merged.revoked[activeServerDeviceId]?.let { it > 0L } == true &&
            nextServers.none { it.deviceId == activeServerDeviceId }

        return MeshMergeResult(
            servers = nextServers,
            revoked = merged.revoked,
            newlyRevokedIds = merged.newlyRevokedDeviceIds,
            localDeviceRevoked = localDeviceRevoked,
            activeServerRevoked = activeServerRevoked,
            updatedMeshId = validMeshId,
            updatedMeshKey = validMeshKey,
        )
    }

    private fun isValidIncomingServer(dto: MeshPeerDto): Boolean {
        if (!dto.role.equals("server", ignoreCase = false)) return false
        if (!MeshTrust.isValidDeviceId(dto.deviceId.trim())) return false
        if (!MeshTrust.isValidHex64(dto.fingerprint.trim())) return false
        val hasValidLan = dto.lanHosts.any { MeshTrust.isValidHostPort(it) }
        val hasValidPublic = MeshTrust.isValidHostPort(dto.publicHost)
        return hasValidLan || hasValidPublic
    }
}
