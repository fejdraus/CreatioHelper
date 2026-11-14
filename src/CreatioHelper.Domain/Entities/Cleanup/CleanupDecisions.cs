using System.Collections.Generic;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupDecisions(
    IReadOnlyList<CleanupTableOverride> Tables,
    IReadOnlyList<CleanupKeepEntry> KeptRecords,
    IReadOnlyList<string> ReleasedRecords,
    IReadOnlyList<string> Roots,
    IReadOnlyDictionary<string, string>? Options = null,
    IReadOnlyList<string>? LogTables = null);
