using System.Text.Json.Serialization;

namespace CreatioHelper.Infrastructure.Services.Sync.Security;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(List<ApiToken>))]
internal partial class ApiTokenJson : JsonSerializerContext
{
}
