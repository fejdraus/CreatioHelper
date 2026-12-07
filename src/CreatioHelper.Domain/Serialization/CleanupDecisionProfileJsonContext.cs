using System.Text.Json.Serialization;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Domain.Serialization;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(CleanupDecisionProfile))]
public partial class CleanupDecisionProfileJsonContext : JsonSerializerContext
{
}
