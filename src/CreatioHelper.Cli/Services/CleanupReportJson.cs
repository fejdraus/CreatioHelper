using System.Collections.Generic;
using System.Text.Json.Serialization;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Cli.Services;

internal sealed record CleanupIntrospectionReport(
    SchemaIntrospectionResult Introspection,
    IReadOnlyList<CleanupTableClassification> Classes);

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(CleanupIntrospectionReport))]
[JsonSerializable(typeof(CleanupPlan))]
[JsonSerializable(typeof(CleanupRunResult))]
internal partial class CleanupReportJson : JsonSerializerContext
{
}