using System.Text.Json.Serialization;
using JeekPhoto.Core;
using JeekPhoto.Core.Hosting;
using JeekPhoto.Core.Security;
using JeekPhoto.Core.Sync;
using JeekTools.Sync;

namespace JeekPhoto.Services;

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(FirewallStatus))]
[JsonSerializable(typeof(ServerStatus))]
[JsonSerializable(typeof(List<DeviceSyncConfig>))]
[JsonSerializable(typeof(IReadOnlyList<DeviceSyncStatus>))]
[JsonSerializable(typeof(LanDiscoveryReply))]
[JsonSerializable(typeof(IReadOnlyList<LanDiscoveredServer>))]
[JsonSerializable(typeof(ActivitySample))]
internal partial class JeekPhotoJsonContext : JsonSerializerContext;
