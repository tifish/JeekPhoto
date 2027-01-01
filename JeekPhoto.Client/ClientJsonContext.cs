using System.Text.Json;
using System.Text.Json.Serialization;
using JeekPhoto.Client.Remote;

namespace JeekPhoto.Client;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(BrowserSettings))]
[JsonSerializable(typeof(LocalWindowPreferences))]
[JsonSerializable(typeof(RemoteConfig))]
[JsonSerializable(typeof(StagedUpdateRecord))]
internal partial class ClientJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    UseStringEnumConverter = true,
    WriteIndented = false)]
[JsonSerializable(typeof(OfflineSet))]
internal partial class OfflineStoreJsonContext : JsonSerializerContext;
