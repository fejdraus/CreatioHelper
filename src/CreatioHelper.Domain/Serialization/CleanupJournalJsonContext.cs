using System.Collections.Generic;
using System.Text.Json.Serialization;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Domain.Serialization;

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(CleanupProfile))]
[JsonSerializable(typeof(CleanupPlanNotes))]
[JsonSerializable(typeof(CleanupTableStay))]
[JsonSerializable(typeof(List<CleanupInvariantResult>))]
public partial class CleanupJournalJsonContext : JsonSerializerContext
{
}
