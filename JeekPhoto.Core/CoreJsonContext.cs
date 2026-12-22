using System.Text.Json.Serialization;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.People;
using JeekPhoto.Core.Security;
using JeekPhoto.Core.Sync;

[module: Dapper.DapperAot]

namespace JeekPhoto.Core;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ServerSettings))]
[JsonSerializable(typeof(MachineSettings))]
[JsonSerializable(typeof(RoamingSettings))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(List<PersonRecord>))]
[JsonSerializable(typeof(List<PairedDevice>))]
[JsonSerializable(typeof(MeshStoreData))]
[JsonSerializable(typeof(MeshJournalData))]
[JsonSerializable(typeof(MeshSyncCursorsData))]
[JsonSerializable(typeof(MeshRootSyncBaselinesData))]
[JsonSerializable(typeof(MeshPhoneSyncBaselinesData))]
[JsonSerializable(typeof(List<MeshFaceBoxDto>))]
[JsonSerializable(typeof(Dictionary<string, DateTimeOffset>))]
[JsonSerializable(typeof(List<DeviceSyncStatus>))]
internal partial class CoreJsonContext : JsonSerializerContext;
