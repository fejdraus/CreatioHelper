using System.Text.Json.Serialization;

namespace CreatioHelper.Infrastructure.Services.Sync;

[JsonSerializable(typeof(BepHeader))]
[JsonSerializable(typeof(BepHello))]
[JsonSerializable(typeof(BepClusterConfig))]
[JsonSerializable(typeof(BepIndex))]
[JsonSerializable(typeof(BepIndexUpdate))]
[JsonSerializable(typeof(BepRequest))]
[JsonSerializable(typeof(BepResponse))]
[JsonSerializable(typeof(BepDownloadProgress))]
[JsonSerializable(typeof(BepPing))]
[JsonSerializable(typeof(BepClose))]
[JsonSerializable(typeof(BepAgentUpdateRequest))]
[JsonSerializable(typeof(BepAgentUpdateResponse))]
internal partial class BepJsonContext : JsonSerializerContext
{
}
