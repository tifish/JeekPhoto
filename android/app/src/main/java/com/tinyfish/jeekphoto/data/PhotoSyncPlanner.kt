package com.tinyfish.jeekphoto.data

import com.tinyfish.jeekphoto.api.models.SyncCategory
import java.util.Locale
import kotlin.math.abs
import kotlinx.serialization.Serializable

const val SYNC_MTIME_TOLERANCE_MS = 2_000L

/** Folder sync direction from the phone's perspective, matching Syncthing folder types. */
enum class SyncDirection {
    /** Full bidirectional sync between phone and PC (default). */
    SEND_RECEIVE,

    /** Phone-to-PC backup only: uploads new/modified phone files, never downloads or deletes PC files. */
    SEND_ONLY,

    /** PC-to-phone mirror: downloads new/modified PC files and mirrors PC deletions, never uploads or deletes PC files. */
    RECEIVE_ONLY,
}

fun sameSyncFileMeta(sizeA: Long, mtimeMsA: Long, sizeB: Long, mtimeMsB: Long): Boolean =
    sizeA == sizeB && abs(mtimeMsA - mtimeMsB) <= SYNC_MTIME_TOLERANCE_MS

@Serializable
data class SyncBaselineEntry(
    val fileName: String,
    val size: Long,
    val localMtimeMs: Long,
    val remoteMtimeMs: Long,
    val syncedAtMs: Long,
)

@Serializable
data class PendingLocalDelete(
    val category: SyncCategory,
    val fileName: String,
    val uri: String,
    val size: Long,
    val localMtimeMs: Long,
)

@Serializable
data class LocalSyncItem(
    val uri: String,
    val fileName: String,
    val size: Long,
    val lastModifiedMs: Long,
    val isVideo: Boolean,
    val filePath: String? = null,
)

@Serializable
data class RemoteSyncItem(
    val fileName: String,
    val size: Long,
    val lastModifiedMs: Long,
)

sealed interface SyncAction {
    val fileName: String

    data class RecordBaselineOnly(
        override val fileName: String,
        val size: Long,
        val localMtimeMs: Long,
        val remoteMtimeMs: Long,
    ) : SyncAction

    data class PruneBaseline(override val fileName: String) : SyncAction

    data class Upload(
        val local: LocalSyncItem,
        val overwrite: Boolean,
    ) : SyncAction {
        override val fileName: String get() = local.fileName
    }

    data class Download(
        val remote: RemoteSyncItem,
        val replaceExisting: LocalSyncItem?,
    ) : SyncAction {
        override val fileName: String get() = remote.fileName
    }

    data class DeleteRemote(
        val remote: RemoteSyncItem,
    ) : SyncAction {
        override val fileName: String get() = remote.fileName
    }

    data class DeleteLocal(
        val local: LocalSyncItem,
    ) : SyncAction {
        override val fileName: String get() = local.fileName
    }

    data class RenameRemote(
        val fromRemote: RemoteSyncItem,
        val toLocal: LocalSyncItem,
        val fingerprint: String,
    ) : SyncAction {
        override val fileName: String get() = toLocal.fileName
    }

    data class RenameLocal(
        val fromLocal: LocalSyncItem,
        val toRemote: RemoteSyncItem,
        val fingerprint: String,
    ) : SyncAction {
        override val fileName: String get() = toRemote.fileName
    }

    data class ResolveConflict(
        val local: LocalSyncItem,
        val remote: RemoteSyncItem,
    ) : SyncAction {
        override val fileName: String get() = local.fileName
    }
}

internal fun syncKeyOf(fileName: String): String = fileName.lowercase(Locale.ROOT)

/**
 * Pure comparison of two local album snapshots by normalized filename, byte size, and mtime
 * tolerance so unrelated MediaStore writes (e.g. WeChat / browser downloads) exit with zero network traffic.
 */
internal fun localSnapshotsEqual(a: List<LocalSyncItem>, b: List<LocalSyncItem>): Boolean {
    if (a.size != b.size) return false
    val mapA = HashMap<String, LocalSyncItem>(a.size)
    for (item in a) mapA[syncKeyOf(item.fileName)] = item
    if (mapA.size != b.size) return false
    for (item in b) {
        val other = mapA[syncKeyOf(item.fileName)] ?: return false
        if (!sameSyncFileMeta(item.size, item.lastModifiedMs, other.size, other.lastModifiedMs)) return false
    }
    return true
}

/** Applies an incremental PC manifest delta (upserted + deleted files) onto the cached remote snapshot. */
internal fun applyRemoteManifestDelta(
    previous: List<RemoteSyncItem>,
    upserted: List<RemoteSyncItem>,
    deleted: List<String>,
): List<RemoteSyncItem> {
    val map = LinkedHashMap<String, RemoteSyncItem>(previous.size + upserted.size)
    for (item in previous) map[syncKeyOf(item.fileName)] = item
    for (name in deleted) map.remove(syncKeyOf(name))
    for (item in upserted) map[syncKeyOf(item.fileName)] = item
    return map.values.sortedBy { it.fileName.lowercase(Locale.ROOT) }
}

/**
 * Pure 3-way sync planner comparing phone files ([localFiles]), PC files ([remoteFiles]),
 * and the previously synced baseline ([baseline]). Supports [SyncDirection.SEND_RECEIVE],
 * [SyncDirection.SEND_ONLY], and [SyncDirection.RECEIVE_ONLY].
 */
internal fun planCategorySync(
    localFiles: List<LocalSyncItem>,
    remoteFiles: List<RemoteSyncItem>,
    baseline: Map<String, SyncBaselineEntry>,
    skippedLocalUris: Set<String> = emptySet(),
    pendingLocalDeleteKeys: Set<String> = emptySet(),
    direction: SyncDirection = SyncDirection.SEND_RECEIVE,
): List<SyncAction> {
    val skippedFileKeys = HashSet<String>()
    val localMap = LinkedHashMap<String, LocalSyncItem>()
    for (item in localFiles) {
        val key = syncKeyOf(item.fileName)
        if (item.uri in skippedLocalUris) {
            skippedFileKeys += key
            continue
        }
        val prev = localMap[key]
        if (prev == null || item.lastModifiedMs > prev.lastModifiedMs) {
            localMap[key] = item
        }
    }

    val remoteMap = LinkedHashMap<String, RemoteSyncItem>()
    for (item in remoteFiles) {
        remoteMap[syncKeyOf(item.fileName)] = item
    }

    val baselineMap = LinkedHashMap<String, SyncBaselineEntry>()
    for ((_, entry) in baseline) {
        baselineMap[syncKeyOf(entry.fileName)] = entry
    }

    val allKeys = LinkedHashSet<String>()
    allKeys.addAll(localMap.keys)
    allKeys.addAll(remoteMap.keys)
    allKeys.addAll(baselineMap.keys)

    val actions = ArrayList<SyncAction>()
    for (key in allKeys.sorted()) {
        if (key in skippedFileKeys) continue
        if (key in pendingLocalDeleteKeys) continue

        val local = localMap[key]
        val remote = remoteMap[key]
        val base = baselineMap[key]

        when {
            local == null && remote == null -> {
                if (base != null) actions += SyncAction.PruneBaseline(base.fileName)
            }

            local != null && remote == null -> {
                when (direction) {
                    SyncDirection.SEND_ONLY -> {
                        // Phone-to-PC backup: upload even if PC deleted an earlier copy?
                        // If base == null or local modified since baseline, upload; if PC deleted a previously backed-up file,
                        // still re-upload only if base == null or local changed, or treat phone as source of truth:
                        // Syncthing SendOnly treats local as authoritative and uploads missing files to PC.
                        actions += SyncAction.Upload(local, overwrite = false)
                    }
                    SyncDirection.RECEIVE_ONLY -> {
                        if (base != null && sameSyncFileMeta(local.size, local.lastModifiedMs, base.size, base.localMtimeMs)) {
                            actions += SyncAction.DeleteLocal(local)
                        }
                    }
                    SyncDirection.SEND_RECEIVE -> {
                        if (base == null) {
                            actions += SyncAction.Upload(local, overwrite = false)
                        } else if (sameSyncFileMeta(local.size, local.lastModifiedMs, base.size, base.localMtimeMs)) {
                            actions += SyncAction.DeleteLocal(local)
                        } else {
                            // Deleted on PC while modified on phone: preserve the modified phone file.
                            actions += SyncAction.Upload(local, overwrite = true)
                        }
                    }
                }
            }

            local == null && remote != null -> {
                when (direction) {
                    SyncDirection.SEND_ONLY -> {
                        // Never download from PC and never delete PC backups when phone deletes a photo.
                        if (base != null) actions += SyncAction.PruneBaseline(base.fileName)
                    }
                    SyncDirection.RECEIVE_ONLY -> {
                        actions += SyncAction.Download(remote, replaceExisting = null)
                    }
                    SyncDirection.SEND_RECEIVE -> {
                        if (base == null) {
                            actions += SyncAction.Download(remote, replaceExisting = null)
                        } else if (sameSyncFileMeta(remote.size, remote.lastModifiedMs, base.size, base.remoteMtimeMs)) {
                            actions += SyncAction.DeleteRemote(remote)
                        } else {
                            // Deleted on phone while modified on PC: preserve the modified PC file.
                            actions += SyncAction.Download(remote, replaceExisting = null)
                        }
                    }
                }
            }

            local != null && remote != null -> {
                if (sameSyncFileMeta(local.size, local.lastModifiedMs, remote.size, remote.lastModifiedMs)) {
                    val needsBaselineUpdate = base == null ||
                        !sameSyncFileMeta(base.size, base.localMtimeMs, local.size, local.lastModifiedMs) ||
                        !sameSyncFileMeta(base.size, base.remoteMtimeMs, remote.size, remote.lastModifiedMs)
                    if (needsBaselineUpdate) {
                        actions += SyncAction.RecordBaselineOnly(
                            fileName = remote.fileName,
                            size = local.size,
                            localMtimeMs = local.lastModifiedMs,
                            remoteMtimeMs = remote.lastModifiedMs,
                        )
                    }
                } else {
                    when (direction) {
                        SyncDirection.SEND_ONLY -> {
                            val localUnchanged = base != null && sameSyncFileMeta(local.size, local.lastModifiedMs, base.size, base.localMtimeMs)
                            if (!localUnchanged) {
                                actions += SyncAction.Upload(local, overwrite = true)
                            }
                        }
                        SyncDirection.RECEIVE_ONLY -> {
                            val remoteUnchanged = base != null && sameSyncFileMeta(remote.size, remote.lastModifiedMs, base.size, base.remoteMtimeMs)
                            if (!remoteUnchanged) {
                                actions += SyncAction.Download(remote, replaceExisting = local)
                            }
                        }
                        SyncDirection.SEND_RECEIVE -> {
                            if (base == null) {
                                actions += SyncAction.ResolveConflict(local, remote)
                            } else {
                                val localUnchanged = sameSyncFileMeta(local.size, local.lastModifiedMs, base.size, base.localMtimeMs)
                                val remoteUnchanged = sameSyncFileMeta(remote.size, remote.lastModifiedMs, base.size, base.remoteMtimeMs)
                                when {
                                    localUnchanged && remoteUnchanged -> Unit
                                    localUnchanged && !remoteUnchanged -> actions += SyncAction.Download(remote, replaceExisting = local)
                                    !localUnchanged && remoteUnchanged -> actions += SyncAction.Upload(local, overwrite = true)
                                    else -> actions += SyncAction.ResolveConflict(local, remote)
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    return actions
}

/**
 * Lazily detects renames by querying fingerprints ONLY for same-size (DeleteRemote + Upload) or
 * (DeleteLocal + Download) pairs, turning expensive delete+re-transfer cycles into zero-byte renames.
 */
internal suspend fun foldSyncRenames(
    actions: List<SyncAction>,
    localFingerprintOf: suspend (LocalSyncItem) -> String?,
    remoteFingerprintOf: suspend (RemoteSyncItem) -> String?,
): List<SyncAction> {
    val deleteRemotesBySize = HashMap<Long, MutableList<Int>>()
    val deleteLocalsBySize = HashMap<Long, MutableList<Int>>()
    val uploadsBySize = HashMap<Long, MutableList<Int>>()
    val downloadsBySize = HashMap<Long, MutableList<Int>>()

    for ((idx, action) in actions.withIndex()) {
        when (action) {
            is SyncAction.DeleteRemote -> deleteRemotesBySize.getOrPut(action.remote.size) { ArrayList() }.add(idx)
            is SyncAction.DeleteLocal -> deleteLocalsBySize.getOrPut(action.local.size) { ArrayList() }.add(idx)
            is SyncAction.Upload -> if (!action.overwrite) uploadsBySize.getOrPut(action.local.size) { ArrayList() }.add(idx)
            is SyncAction.Download -> if (action.replaceExisting == null) downloadsBySize.getOrPut(action.remote.size) { ArrayList() }.add(idx)
            else -> Unit
        }
    }

    val consumed = HashSet<Int>()
    val replacements = HashMap<Int, SyncAction>()
    val localFpCache = HashMap<String, String?>()
    val remoteFpCache = HashMap<String, String?>()

    suspend fun getLocalFp(item: LocalSyncItem): String? =
        localFpCache.getOrPut(syncKeyOf(item.fileName)) { localFingerprintOf(item) }

    suspend fun getRemoteFp(item: RemoteSyncItem): String? =
        remoteFpCache.getOrPut(syncKeyOf(item.fileName)) { remoteFingerprintOf(item) }

    // Fold DeleteRemote + Upload (same size + matching fingerprint) -> RenameRemote.
    for ((size, uploadIndices) in uploadsBySize) {
        val delIndices = deleteRemotesBySize[size] ?: continue
        for (upIdx in uploadIndices) {
            val upload = actions[upIdx] as SyncAction.Upload
            val localFp = getLocalFp(upload.local) ?: continue
            val matchedDelIdx = delIndices.firstOrNull { delIdx ->
                if (delIdx in consumed) return@firstOrNull false
                val del = actions[delIdx] as SyncAction.DeleteRemote
                val remoteFp = getRemoteFp(del.remote)
                remoteFp != null && remoteFp.equals(localFp, ignoreCase = true)
            }
            if (matchedDelIdx != null) {
                val del = actions[matchedDelIdx] as SyncAction.DeleteRemote
                consumed += matchedDelIdx
                replacements[upIdx] = SyncAction.RenameRemote(del.remote, upload.local, localFp)
            }
        }
    }

    // Fold DeleteLocal + Download (same size + matching fingerprint) -> RenameLocal.
    for ((size, downIndices) in downloadsBySize) {
        val delIndices = deleteLocalsBySize[size] ?: continue
        for (downIdx in downIndices) {
            val download = actions[downIdx] as SyncAction.Download
            val remoteFp = getRemoteFp(download.remote) ?: continue
            val matchedDelIdx = delIndices.firstOrNull { delIdx ->
                if (delIdx in consumed) return@firstOrNull false
                val del = actions[delIdx] as SyncAction.DeleteLocal
                val localFp = getLocalFp(del.local)
                localFp != null && localFp.equals(remoteFp, ignoreCase = true)
            }
            if (matchedDelIdx != null) {
                val del = actions[matchedDelIdx] as SyncAction.DeleteLocal
                consumed += matchedDelIdx
                replacements[downIdx] = SyncAction.RenameLocal(del.local, download.remote, remoteFp)
            }
        }
    }

    if (consumed.isEmpty()) return actions

    return buildList(actions.size - consumed.size) {
        for ((idx, action) in actions.withIndex()) {
            if (idx in consumed) continue
            add(replacements[idx] ?: action)
        }
    }
}
