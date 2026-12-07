using System.Text.Json.Serialization;

namespace CreatioHelper.Infrastructure.Services.Sync.Diagnostics;

[JsonSerializable(typeof(List<ReleaseInfo>))]
internal partial class ReleaseJson : JsonSerializerContext
{
}
