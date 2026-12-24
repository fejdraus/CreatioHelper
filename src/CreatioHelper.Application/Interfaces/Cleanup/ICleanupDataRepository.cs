using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces.Cleanup;

public interface ICleanupDataRepository
{
    Task<Guid?> ReadSupervisorContactAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<Guid?> ReadSupervisorUnitAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<Guid?> ReadOwnCompanyAccountAsync(ICleanupDbSession session, IReadOnlyCollection<string> keptAccountIds, CancellationToken cancellationToken = default);

    Task<long> CountOrphansAsync(ICleanupDbSession session, IReadOnlyList<CleanupOrphanProbe> probes, CancellationToken cancellationToken = default);

    Task<long> CountRowsAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default);

    Task<long> CountTotalRowsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<long> CountMeasuredRowsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<long> CountProcessStateRowsAsync(ICleanupDbSession session, IReadOnlyCollection<string> tables, CancellationToken cancellationToken = default);

    Task<CleanupTableRows> CountTableRowsAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, CleanupTableStay stay, CancellationToken cancellationToken = default);

    Task<long> DeleteGoingRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, string? selfReferenceColumn, int batchSize, CancellationToken cancellationToken = default);

    Task<CleanupWalkedRange> DeleteNextGoingRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CleanupIdWalk walk, CleanupIdBorder? after, CancellationToken cancellationToken = default);

    Task<long> DeleteGoingRowsWithoutIdAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CleanupIdWalk walk, CancellationToken cancellationToken = default);

    Task<CleanupIdBorder?> ReadLoopRowAsync(ICleanupDbSession session, CleanupTableStay stay, CancellationToken cancellationToken = default);

    Task<long> PointLoopRowsAtAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, string selfReferenceColumn, CleanupIdBorder last, int batchSize, CancellationToken cancellationToken = default);

    Task<long> DeleteLoopRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CancellationToken cancellationToken = default);

    Task<long> DeleteLastLoopRowAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, string selfReferenceColumn, CleanupIdBorder last, CancellationToken cancellationToken = default);

    Task<long> CopyStayingRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CancellationToken cancellationToken = default);

    Task<CleanupTruncatedTable> TruncateTableAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken = default);

    Task ContinueNumbersAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string nextNumber, CancellationToken cancellationToken = default);

    Task<long> PutRowsBackAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken = default);

    Task<bool> StayingRowPointsAtGoingRowAsync(ICleanupDbSession session, CleanupTableStay rows, CleanupIncomingKey key, CleanupTableStay parent, CancellationToken cancellationToken = default);

    Task<long> DeleteGoingRowsPointedAtAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CleanupIncomingKey key, int batchSize, CancellationToken cancellationToken = default);

    Task<long> ChangeReferencesAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, CleanupReferenceChange change, int? batchSize, CancellationToken cancellationToken = default);

    Task<long> CountReferencesToChangeAsync(ICleanupDbSession session, CleanupReferenceChange change, CancellationToken cancellationToken = default);

    Task<long> ClearDanglingReferenceAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupReferenceChange change, CancellationToken cancellationToken = default);

    Task<long> CountDanglingReferencesAsync(ICleanupDbSession session, CleanupReferenceChange change, CancellationToken cancellationToken = default);

    Task<long> CountStayingRowsPointingAtGoingRowsAsync(ICleanupDbSession session, string table, CleanupTableStay? rows, string column, CleanupTableStay parent, CancellationToken cancellationToken = default);

    Task<(long Deleted, long WereStaying)> DeleteRowsPointingAtGoingRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay rows, string column, CleanupTableStay parent, IReadOnlyList<string> sparedIds, CancellationToken cancellationToken = default);

    Task<long> CountUnusedBlobsAsync(ICleanupDbSession session, string table, IReadOnlyCollection<CleanupColumnRef> holders, long minBytes, CancellationToken cancellationToken = default);

    Task<long> DeleteUnusedBlobsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, IReadOnlyCollection<CleanupColumnRef> holders, long minBytes, int batchSize, CancellationToken cancellationToken = default);
}
