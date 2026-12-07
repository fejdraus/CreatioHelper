using System.Text.Json.Serialization;

using CreatioHelper.Domain.Entities.Statistics;

namespace CreatioHelper.Infrastructure.Services.Statistics;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(StatisticsExport))]
internal partial class StatisticsJson : JsonSerializerContext
{
}
