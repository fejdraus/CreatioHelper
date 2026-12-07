using System.Text.Json.Serialization;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Domain.Serialization;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(CleanupSettingsProfile))]
public partial class CleanupJsonContext : JsonSerializerContext
{
}
