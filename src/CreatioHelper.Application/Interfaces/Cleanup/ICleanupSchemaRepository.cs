using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces.Cleanup;

public interface ICleanupSchemaRepository
{
    Task<bool> ObjectExistsAsync(ICleanupDbSession session, string name, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<string>> ReadObjectNamesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupDroppedKey>> ReadKeysReferencingAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<string>> ReadNonClusteredIndexNamesAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default);

    Task<bool> HasGeneratedColumnsAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<string>> ReadPartitionedTablesAsync(ICleanupDbSession session, bool onlyWithAlignedIndexes, CancellationToken cancellationToken = default);

    Task<bool> HasRowsAsync(ICleanupDbSession session, string name, CancellationToken cancellationToken = default);

    Task<string> ReadFingerprintAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupIndexOnColumn>> ReadDisabledIndexesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupFilteredIndex>> ReadFilteredIndexesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupColumnRef>> ReadNotNullColumnsOfFilteredTablesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupFilteredIndex>> ReadFilteredIndexesReachedByTriggersAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default);

    Task<CleanupForeignKeyEnd?> ReadForeignKeyEndAsync(ICleanupDbSession session, string constraint, CancellationToken cancellationToken = default);

    Task<bool> FilterMatchesNoRowAsync(ICleanupDbSession session, string table, string filter, CancellationToken cancellationToken = default);

    Task EnableIndexAsync(ICleanupDbSession session, string table, string index, CancellationToken cancellationToken = default);

    Task<string?> BuildIndexWithoutFilterScriptAsync(ICleanupDbSession session, string table, string index, CancellationToken cancellationToken = default);

    Task RunSchemaScriptAsync(ICleanupDbSession session, string script, CancellationToken cancellationToken = default);

    Task SuspendForeignKeyAsync(ICleanupDbSession session, string parentTable, string constraint, CancellationToken cancellationToken = default);

    Task<ICleanupRunLock> TakeRunLockAsync(ICleanupDbSession session, TimeSpan wait, Action<string>? report, CancellationToken cancellationToken = default);

    Task<string?> ReadRecoveryModelAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<int> ReadSessionIdAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<double?> ReadRollbackProgressAsync(ICleanupDbSession session, int databaseSessionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> SuspendUpdateTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> SuspendNamedTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, string table, IReadOnlyCollection<string> triggers, CancellationToken cancellationToken = default);

    Task ResumeTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, string table, IReadOnlyCollection<string> triggers, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupDatabaseSession>> ReadOtherSessionsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<CleanupDisconnectResult> DisconnectOtherSessionsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);
}
