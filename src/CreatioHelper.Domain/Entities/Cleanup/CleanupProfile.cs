using System.Collections.Generic;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupProfile(
    string Name,
    IReadOnlyList<string> Roots,
    IReadOnlyDictionary<string, IReadOnlyList<string>> KeepIds,
    IReadOnlyDictionary<string, IReadOnlyList<string>> KeepRecordDropDataIds,
    IReadOnlyDictionary<string, CleanupTableOverride> Overrides,
    bool EmptyLogTables,
    bool EmptyStateTables,
    bool CollectOrphans,
    long UnusedBlobMinBytes,
    IReadOnlyDictionary<string, string>? RepointTargets = null,
    IReadOnlyList<string>? DeclaredLogTables = null,
    Guid? SettingsProfileId = null,
    CleanupAfterRun AfterRun = CleanupAfterRun.Nothing,
    CleanupBrokerChoice Broker = CleanupBrokerChoice.Leave);
