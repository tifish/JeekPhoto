using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Sync;

namespace JeekPhoto.ViewModels;

/// <summary>
/// Unified view model item representing one active sync session (phone or PC-to-PC mesh),
/// always expressed from this local PC's perspective (Upload = sending; Download = receiving).
/// </summary>
public sealed record ActiveSyncSessionItem(
    string PeerId,
    string PeerName,
    bool IsPhone,
    bool IsResponder,
    SyncTransferDirection Direction,
    string DeviceTypeLabel,
    string DirectionBadgeText,
    string DetailText,
    bool IsIndeterminate,
    double ProgressMax,
    double ProgressValue,
    string ProgressText,
    string CompactLabel)
{
    public bool IsUpload => Direction == SyncTransferDirection.Upload;
    public bool IsDownload => Direction == SyncTransferDirection.Download;
    public bool IsNeutralPhase => Direction == SyncTransferDirection.None;
    public bool HasDetailText => !string.IsNullOrWhiteSpace(DetailText);
}

/// <summary>
/// Pure, localized aggregation and formatting for active phone &amp; PC-to-PC mesh sync state.
/// Shared across the Sync tab, Status tab, Browser left-rail button tooltip, and system tray tooltip.
/// </summary>
public static class SyncStatusFormatter
{
    public static IReadOnlyList<ActiveSyncSessionItem> BuildActiveSessions(
        IReadOnlyList<DeviceSyncStatus> phoneStatuses,
        IReadOnlyList<MeshActiveSyncStatus> meshSyncs)
    {
        var items = new List<ActiveSyncSessionItem>(phoneStatuses.Count + meshSyncs.Count);

        foreach (var phone in phoneStatuses)
        {
            if (!phone.Active)
                continue;

            var dirLabel = FormatDirectionOrPhase(phone.Direction, phone.Phase);
            var catLabel = AppLocalization.CategoryLabel(phone.Category ?? SyncCategory.Photos);
            var detailParts = new List<string>(2) { catLabel };
            if (!string.IsNullOrWhiteSpace(phone.CurrentFile))
                detailParts.Add(phone.CurrentFile);
            else if (phone.Direction == SyncTransferDirection.None && !string.IsNullOrWhiteSpace(phone.Phase))
                detailParts.Add(FormatDirectionOrPhase(SyncTransferDirection.None, phone.Phase));

            var hasTotal = phone.Total > 0;
            var progressText = hasTotal
                ? $"{phone.Done}/{phone.Total}"
                : Localizer.Get(LocKeys.Sync_ProgressInProgress);
            var compact = hasTotal ? $"{dirLabel} · {phone.Done}/{phone.Total}" : dirLabel;

            items.Add(new ActiveSyncSessionItem(
                PeerId: phone.DeviceId,
                PeerName: string.IsNullOrWhiteSpace(phone.DeviceName) ? phone.DeviceId : phone.DeviceName,
                IsPhone: true,
                IsResponder: false,
                Direction: phone.Direction,
                DeviceTypeLabel: Localizer.Get(LocKeys.Sync_DevicePhone),
                DirectionBadgeText: dirLabel,
                DetailText: string.Join(" · ", detailParts),
                IsIndeterminate: !hasTotal,
                ProgressMax: hasTotal ? phone.Total : 1,
                ProgressValue: hasTotal ? Math.Clamp(phone.Done, 0, phone.Total) : 0,
                ProgressText: progressText,
                CompactLabel: compact));
        }

        foreach (var mesh in meshSyncs)
        {
            var dirLabel = FormatDirectionOrPhase(mesh.Direction, mesh.Phase);
            var scopeLabel = FormatMeshScope(mesh.Scope);
            var detailParts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(scopeLabel))
                detailParts.Add(scopeLabel);
            if (mesh.Role == MeshSyncRole.Responder)
                detailParts.Add(Localizer.Get(LocKeys.Sync_RoleResponder));
            if (!string.IsNullOrWhiteSpace(mesh.CurrentFile))
                detailParts.Add(mesh.CurrentFile);

            var hasTotal = mesh.Total > 0;
            var progressText = hasTotal
                ? $"{mesh.Done}/{mesh.Total}"
                : mesh.Done > 0
                    ? mesh.Done.ToString()
                    : Localizer.Get(LocKeys.Sync_ProgressInProgress);
            var compact = hasTotal
                ? $"{dirLabel} · {mesh.Done}/{mesh.Total}"
                : !string.IsNullOrWhiteSpace(scopeLabel)
                    ? $"{dirLabel} · {scopeLabel}"
                    : dirLabel;

            items.Add(new ActiveSyncSessionItem(
                PeerId: mesh.PeerId,
                PeerName: string.IsNullOrWhiteSpace(mesh.PeerName) ? mesh.PeerId : mesh.PeerName,
                IsPhone: false,
                IsResponder: mesh.Role == MeshSyncRole.Responder,
                Direction: mesh.Direction,
                DeviceTypeLabel: Localizer.Get(LocKeys.Sync_DevicePc),
                DirectionBadgeText: dirLabel,
                DetailText: string.Join(" · ", detailParts),
                IsIndeterminate: !hasTotal,
                ProgressMax: hasTotal ? mesh.Total : 1,
                ProgressValue: hasTotal ? Math.Clamp(mesh.Done, 0, mesh.Total) : 0,
                ProgressText: progressText,
                CompactLabel: compact));
        }

        return items;
    }

    public static string FormatDirectionOrPhase(SyncTransferDirection direction, string? phase)
    {
        if (direction == SyncTransferDirection.Upload)
            return Localizer.Get(LocKeys.Sync_DirUpload);
        if (direction == SyncTransferDirection.Download)
            return Localizer.Get(LocKeys.Sync_DirDownload);

        var trimmed = phase?.Trim() ?? "";
        if (trimmed.Length == 0)
            return Localizer.Get(LocKeys.Sync_DirPhaseSyncing);

        return trimmed.ToLowerInvariant() switch
        {
            "connecting" => Localizer.Get(LocKeys.Sync_DirPhaseConnecting),
            "comparing" => Localizer.Get(LocKeys.Sync_DirPhaseComparing),
            "preparing" => Localizer.Get(LocKeys.Sync_DirPhasePreparing),
            "scanning" or "正在扫描…" or "扫描" => Localizer.Get(LocKeys.Sync_ScanningPhase),
            "database" or "root" or "phone" or "mesh" => Localizer.Get(LocKeys.Sync_DirPhaseSyncing),
            // Never echo phone-perspective "上传"/"下载" when direction resolved to None.
            "上传" or "下载" or "upload" or "download" => Localizer.Get(LocKeys.Sync_DirPhaseSyncing),
            _ => trimmed,
        };
    }

    public static string FormatMeshScope(string? scope) => (scope?.Trim().ToLowerInvariant()) switch
    {
        "database" => Localizer.Get(LocKeys.Sync_ScopeDatabase),
        "root" => Localizer.Get(LocKeys.Sync_ScopeRoot),
        "phone" => Localizer.Get(LocKeys.Sync_ScopePhone),
        "mesh" => Localizer.Get(LocKeys.Sync_ScopeMesh),
        _ => "",
    };

    public static string FormatBrowserSyncTooltip(IReadOnlyList<ActiveSyncSessionItem> activeSessions)
    {
        if (activeSessions.Count == 0)
            return Localizer.Get(LocKeys.Nav_SyncTip);

        var primary = activeSessions[0];
        return activeSessions.Count == 1
            ? Localizer.Get(LocKeys.Nav_SyncActiveTip, primary.PeerName, primary.CompactLabel)
            : Localizer.Get(LocKeys.Nav_SyncActiveMultiTip, primary.PeerName, primary.CompactLabel, activeSessions.Count - 1);
    }

    public static string FormatTraySyncText(string brand, IReadOnlyList<ActiveSyncSessionItem> activeSessions)
    {
        var primary = activeSessions[0];
        return activeSessions.Count == 1
            ? Localizer.Get(LocKeys.Tray_StatusSyncing, brand, primary.PeerName, primary.CompactLabel)
            : Localizer.Get(LocKeys.Tray_StatusSyncingMulti, brand, primary.PeerName, primary.CompactLabel, activeSessions.Count - 1);
    }

    public static string FormatStatusCardActiveText(IReadOnlyList<ActiveSyncSessionItem> activeSessions)
    {
        var primary = activeSessions[0];
        var parts = new List<string>(3) { primary.DirectionBadgeText };
        if (!primary.IsIndeterminate)
            parts.Add(primary.ProgressText);
        if (!string.IsNullOrWhiteSpace(primary.DetailText))
            parts.Add(primary.DetailText);
        var detail = string.Join(" · ", parts);
        return activeSessions.Count == 1
            ? Localizer.Get(LocKeys.Sync_StatusActiveSingle, primary.PeerName, detail)
            : Localizer.Get(LocKeys.Sync_StatusActiveMulti, primary.PeerName, detail, activeSessions.Count - 1);
    }

    public static string FormatPhoneRowStatus(DeviceSyncStatus? status)
    {
        if (status is null)
            return Localizer.Get(LocKeys.Sync_RowNeverSynced);
        if (status.Active)
        {
            var cat = AppLocalization.CategoryLabel(status.Category ?? SyncCategory.Photos);
            var dirLabel = FormatDirectionOrPhase(status.Direction, status.Phase);
            var countAndFile = status.Total > 0
                ? $"{status.Done}/{status.Total}" + (string.IsNullOrWhiteSpace(status.CurrentFile) ? "" : $" · {status.CurrentFile}")
                : (string.IsNullOrWhiteSpace(status.CurrentFile) ? "" : status.CurrentFile);
            return string.IsNullOrEmpty(countAndFile)
                ? $"{dirLabel} · {cat}"
                : $"{dirLabel} · {cat} · {countAndFile}";
        }

        if (!string.IsNullOrWhiteSpace(status.Error))
            return Localizer.Get(LocKeys.Sync_RowLastError, status.Error);
        if (status.LastCompletedAt is { } completed)
            return Localizer.Get(LocKeys.Sync_RowLastSync, $"{completed:MM-dd HH:mm}", status.LastSummary);
        return Localizer.Get(LocKeys.Sync_RowNeverSynced);
    }

    public static string FormatMeshPeerActiveStatus(MeshActiveSyncStatus active)
    {
        var dirLabel = FormatDirectionOrPhase(active.Direction, active.Phase);
        var scopeLabel = FormatMeshScope(active.Scope);
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(scopeLabel))
            parts.Add(scopeLabel);
        if (active.Total > 0)
            parts.Add($"{active.Done}/{active.Total}");
        if (!string.IsNullOrWhiteSpace(active.CurrentFile))
            parts.Add(active.CurrentFile);
        return parts.Count > 0
            ? Localizer.Get(LocKeys.Sync_PeerSyncingNow, dirLabel, string.Join(" · ", parts))
            : dirLabel;
    }
}
