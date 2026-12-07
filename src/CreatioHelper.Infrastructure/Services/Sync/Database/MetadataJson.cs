using System.Text.Json.Serialization;

namespace CreatioHelper.Infrastructure.Services.Sync.Database;

[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class MetadataJson : JsonSerializerContext
{
}
