package com.tinyfish.jeekphoto.data

import com.tinyfish.jeekphoto.api.models.SyncCategory
import java.util.Locale
import kotlin.math.abs
import kotlinx.serialization.Serializable

const val SYNC_MTIME_TOLERANCE_MS = 2_000L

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
 * Pure 3-way bidirectional sync planner comparing phone files ([localFiles]), PC files ([remoteFiles]),
 * and the previously synced baseline ([baseline]). Uses file size and modification time (within
 * [SYNC_MTIME_TOLERANCE_MS]) to determine equality, and uses [baseline] to distinguish deletions
 * from newly created files on either side.
 */
internal fun planCategorySync(
    localFiles: List<LocalSyncItem>,
    remoteFiles: List<RemoteSyncItem>,
    baseline: Map<String, SyncBaselineEntry>,
    skippedLocalUris: Set<String> = emptySet(),
    pendingLocalDeleteKeys: Set<String> = emptySet(),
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
                if (base == null) {
                    actions += SyncAction.Upload(local, overwrite = false)
                } else if (sameSyncFileMeta(local.size, local.lastModifiedMs, base.size, base.localMtimeMs)) {
                    actions += SyncAction.DeleteLocal(local)
                } else {
                    // Deleted on PC while modified on phone: preserve the modified phone file.
                    actions += SyncAction.Upload(local, overwrite = true)
                }
            }

            local == null && remote != null -> {
                if (base == null) {
                    actions += SyncAction.Download(remote, replaceExisting = null)
                } else if (sameSyncFileMeta(remote.size, remote.lastModifiedMs, base.size, base.remoteMtimeMs)) {
                    actions += SyncAction.DeleteRemote(remote)
                } else {
                    // Deleted on phone while modified on PC: preserve the modified PC file.
                    actions += SyncAction.Download(remote, replaceExisting = null)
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
                } else if (base == null) {
                    actions += SyncAction.ResolveConflict(local, remote)
                } else {
                    val localUnchanged = sameSyncFileMeta(local.size, local.lastModifiedMs, base.size, base.localMtimeMs)
                    val remoteUnchanged = sameSyncFileMeta(remote.size, remote.lastModifiedMs, base.size, base.remoteMtimeMs)
                    when {
                        localUnchanged && remoteUnchanged -> Unit // Neither side changed since baseline (e.g., MediaStore timestamp clamp).
                        localUnchanged && !remoteUnchanged -> actions += SyncAction.Download(remote, replaceExisting = local)
                        !localUnchanged && remoteUnchanged -> actions += SyncAction.Upload(local, overwrite = true)
                        else -> actions += SyncAction.ResolveConflict(local, remote)
                    }
                }
            }
        }
    }

    return actions
}
