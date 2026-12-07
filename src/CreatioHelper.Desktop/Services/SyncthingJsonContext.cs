using System.Collections.Generic;
using System.Text.Json.Serialization;

using CreatioHelper.Models;

namespace CreatioHelper.Services;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(List<SyncthingEvent>))]
[JsonSerializable(typeof(StateChangedEventData))]
[JsonSerializable(typeof(FolderCompletionEventData))]
[JsonSerializable(typeof(ItemStartedEventData))]
[JsonSerializable(typeof(ItemFinishedEventData))]
[JsonSerializable(typeof(DeviceConnectedEventData))]
[JsonSerializable(typeof(DeviceDisconnectedEventData))]
[JsonSerializable(typeof(SyncthingCompletionDto))]
[JsonSerializable(typeof(SyncthingConnectionsDto))]
internal partial class SyncthingJsonContext : JsonSerializerContext
{
}
