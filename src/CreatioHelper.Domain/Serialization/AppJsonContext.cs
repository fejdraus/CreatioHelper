using System.Text.Json.Serialization;
using CreatioHelper.Domain.Entities;

namespace CreatioHelper.Domain.Serialization;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(DtoAppSettings))]
public partial class AppSettingsJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(IisSiteInfo[]))]
[JsonSerializable(typeof(IisAppPoolInfo[]))]
public partial class IisQueryJsonContext : JsonSerializerContext
{
}
