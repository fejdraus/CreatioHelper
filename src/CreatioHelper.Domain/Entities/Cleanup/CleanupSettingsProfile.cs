using System;
using System.Collections.Generic;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupSettingsProfile(
    string Name,
    DateTimeOffset SavedOn,
    IReadOnlyList<string> Roots,
    IReadOnlyDictionary<string, string> Options,
    IReadOnlyList<string> KeptSections,
    IReadOnlyList<string> KeptLogTables,
    IReadOnlyList<string> DeclaredLogTables,
    IReadOnlyList<CleanupSettingsTableDecision> TableDecisions,
    IReadOnlyList<CleanupSettingsKeepRecord> KeptRecords,
    IReadOnlyList<CleanupSettingsRecordRef> ReleasedRecords,
    Guid Id = default);

public sealed record CleanupSettingsTableDecision(
    string Table,
    string Decision,
    string DateCondition = "",
    string Date = "",
    long MaxRows = 0,
    long KeepNewest = 0,
    bool DropData = false);

public sealed record CleanupSettingsKeepRecord(string Table, string Record, string Decision, bool IsRepointTarget);

public sealed record CleanupSettingsRecordRef(string Table, string Record);
