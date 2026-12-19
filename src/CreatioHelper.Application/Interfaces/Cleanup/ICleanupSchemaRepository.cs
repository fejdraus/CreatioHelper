using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces.Cleanup;

public interface ICleanupSchemaRepository
{
    Task<bool> ObjectExistsAsync(ICleanupDbSession session, string name, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<string>> ReadObjectNamesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupIncomingKey>> ReadKeysPointingAtAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupLinkToSearch>> ReadLinksToSearchAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<CleanupTableTraits> ReadTableTraitsAsync(ICleanupDbSession session, string table, IReadOnlyCollection<string> heldTriggers, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupTriggerTarget>> ReadTriggerTargetsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<string> ReadFingerprintAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupIndexOnColumn>> ReadDisabledIndexesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupFilteredIndex>> ReadFilteredIndexesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupColumnRef>> ReadNotNullColumnsOfFilteredTablesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupFilteredIndex>> ReadFilteredIndexesReachedByTriggersAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default);

    Task<CleanupForeignKeyEnd?> ReadForeignKeyEndAsync(ICleanupDbSession session, string constraint, CancellationToken cancellationToken = default);

    Task<bool> FilterMatchesNoRowAsync(ICleanupDbSession session, string table, string filter, CancellationToken cancellationToken = default);

    Task EnableIndexAsync(ICleanupDbSession session, string table, string index, CancellationToken cancellationToken = default);

    Task<CleanupIndexScripts?> BuildIndexFilterScriptsAsync(ICleanupDbSession session, string table, string index, string filter, CancellationToken cancellationToken = default);

    string DisableIndexScript(string table, string index);

    string ResumeForeignKeyScript(string table, string constraint, bool wasTrusted);

    string ResumeTriggerScript(string table, string trigger);

    Task RunSchemaScriptAsync(ICleanupDbSession session, string script, CancellationToken cancellationToken = default);

    Task SuspendForeignKeyAsync(ICleanupDbSession session, string parentTable, string constraint, CancellationToken cancellationToken = default);

    Task<ICleanupRunLock> TakeRunLockAsync(ICleanupDbSession session, TimeSpan wait, Action<string>? report, CancellationToken cancellationToken = default);

    Task<string?> ReadRecoveryModelAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<int> ReadSessionIdAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<double?> ReadRollbackProgressAsync(ICleanupDbSession session, int databaseSessionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ReadEnabledTriggersAsync(ICleanupDbSession session, string table, IReadOnlyCollection<string> triggers, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> SuspendInsertTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> SuspendUpdateTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken = default);

    Task SuspendTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, string table, IReadOnlyCollection<string> triggers, CancellationToken cancellationToken = default);

    Task ResumeTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, string table, IReadOnlyCollection<string> triggers, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupDatabaseSession>> ReadOtherSessionsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<CleanupDisconnectResult> DisconnectOtherSessionsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);
}
