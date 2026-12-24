using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

namespace CreatioHelper.Tests.Database;

internal sealed class CleanupSyntheticDataRepository : ICleanupDataRepository
{
    private readonly MsSqlCleanupDataRepository _inner = new();

    public Guid? OwnCompany { get; set; }

    public Task<Guid?> ReadSupervisorContactAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<Guid?>(null);
    }

    public Task<Guid?> ReadSupervisorUnitAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<Guid?>(null);
    }

    public Task<Guid?> ReadOwnCompanyAccountAsync(ICleanupDbSession session, IReadOnlyCollection<string> keptAccountIds, CancellationToken cancellationToken = default)
    {
        return OwnCompany is null
            ? _inner.ReadOwnCompanyAccountAsync(session, keptAccountIds, cancellationToken)
            : Task.FromResult(OwnCompany);
    }

    public Task<long> CountOrphansAsync(ICleanupDbSession session, IReadOnlyList<CleanupOrphanProbe> probes, CancellationToken cancellationToken = default)
    {
        return _inner.CountOrphansAsync(session, probes, cancellationToken);
    }

    public Task<long> CountRowsAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default)
    {
        return _inner.CountRowsAsync(session, table, cancellationToken);
    }

    public Task<long> CountTotalRowsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        return _inner.CountTotalRowsAsync(session, cancellationToken);
    }

    public Task<long> CountMeasuredRowsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        return _inner.CountMeasuredRowsAsync(session, cancellationToken);
    }

    public Task<long> CountProcessStateRowsAsync(ICleanupDbSession session, IReadOnlyCollection<string> tables, CancellationToken cancellationToken = default)
    {
        return _inner.CountProcessStateRowsAsync(session, tables, cancellationToken);
    }

    public Task<CleanupTableRows> CountTableRowsAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, CleanupTableStay stay, CancellationToken cancellationToken = default)
    {
        return _inner.CountTableRowsAsync(session, transaction, stay, cancellationToken);
    }

    public Task<long> DeleteGoingRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, string? selfReferenceColumn, int batchSize, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteGoingRowsAsync(session, transaction, stay, selfReferenceColumn, batchSize, cancellationToken);
    }

    public Task<CleanupWalkedRange> DeleteNextGoingRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CleanupIdWalk walk, CleanupIdBorder? after, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteNextGoingRowsAsync(session, transaction, stay, walk, after, cancellationToken);
    }

    public Task<long> DeleteGoingRowsWithoutIdAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CleanupIdWalk walk, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteGoingRowsWithoutIdAsync(session, transaction, stay, walk, cancellationToken);
    }

    public Task<CleanupIdBorder?> ReadLoopRowAsync(ICleanupDbSession session, CleanupTableStay stay, CancellationToken cancellationToken = default)
    {
        return _inner.ReadLoopRowAsync(session, stay, cancellationToken);
    }

    public Task<long> PointLoopRowsAtAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, string selfReferenceColumn, CleanupIdBorder last, int batchSize, CancellationToken cancellationToken = default)
    {
        return _inner.PointLoopRowsAtAsync(session, transaction, stay, selfReferenceColumn, last, batchSize, cancellationToken);
    }

    public Task<long> DeleteLoopRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteLoopRowsAsync(session, transaction, stay, cancellationToken);
    }

    public Task<long> DeleteLastLoopRowAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, string selfReferenceColumn, CleanupIdBorder last, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteLastLoopRowAsync(session, transaction, stay, selfReferenceColumn, last, cancellationToken);
    }

    public Task<long> CopyStayingRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CancellationToken cancellationToken = default)
    {
        return _inner.CopyStayingRowsAsync(session, transaction, stay, cancellationToken);
    }

    public Task<CleanupTruncatedTable> TruncateTableAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken = default)
    {
        return _inner.TruncateTableAsync(session, transaction, table, cancellationToken);
    }

    public Task ContinueNumbersAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string nextNumber, CancellationToken cancellationToken = default)
    {
        return _inner.ContinueNumbersAsync(session, transaction, table, nextNumber, cancellationToken);
    }

    public Task<long> PutRowsBackAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken = default)
    {
        return _inner.PutRowsBackAsync(session, transaction, table, cancellationToken);
    }

    public Task<bool> StayingRowPointsAtGoingRowAsync(ICleanupDbSession session, CleanupTableStay rows, CleanupIncomingKey key, CleanupTableStay parent, CancellationToken cancellationToken = default)
    {
        return _inner.StayingRowPointsAtGoingRowAsync(session, rows, key, parent, cancellationToken);
    }

    public Task<long> DeleteGoingRowsPointedAtAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CleanupIncomingKey key, int batchSize, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteGoingRowsPointedAtAsync(session, transaction, stay, key, batchSize, cancellationToken);
    }

    public Task<long> ChangeReferencesAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, CleanupReferenceChange change, int? batchSize, CancellationToken cancellationToken = default)
    {
        return _inner.ChangeReferencesAsync(session, transaction, change, batchSize, cancellationToken);
    }

    public Task<long> CountReferencesToChangeAsync(ICleanupDbSession session, CleanupReferenceChange change, CancellationToken cancellationToken = default)
    {
        return _inner.CountReferencesToChangeAsync(session, change, cancellationToken);
    }

    public Task<long> ClearDanglingReferenceAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupReferenceChange change, CancellationToken cancellationToken = default)
    {
        return _inner.ClearDanglingReferenceAsync(session, transaction, change, cancellationToken);
    }

    public Task<long> CountDanglingReferencesAsync(ICleanupDbSession session, CleanupReferenceChange change, CancellationToken cancellationToken = default)
    {
        return _inner.CountDanglingReferencesAsync(session, change, cancellationToken);
    }

    public Task<long> CountStayingRowsPointingAtGoingRowsAsync(ICleanupDbSession session, string table, CleanupTableStay? rows, string column, CleanupTableStay parent, CancellationToken cancellationToken = default)
    {
        return _inner.CountStayingRowsPointingAtGoingRowsAsync(session, table, rows, column, parent, cancellationToken);
    }

    public Task<(long Deleted, long WereStaying)> DeleteRowsPointingAtGoingRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay rows, string column, CleanupTableStay parent, IReadOnlyList<string> sparedIds, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteRowsPointingAtGoingRowsAsync(session, transaction, rows, column, parent, sparedIds, cancellationToken);
    }

    public Task<long> CountUnusedBlobsAsync(ICleanupDbSession session, string table, IReadOnlyCollection<CleanupColumnRef> holders, long minBytes, CancellationToken cancellationToken = default)
    {
        return _inner.CountUnusedBlobsAsync(session, table, holders, minBytes, cancellationToken);
    }

    public Task<long> DeleteUnusedBlobsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, IReadOnlyCollection<CleanupColumnRef> holders, long minBytes, int batchSize, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteUnusedBlobsAsync(session, transaction, table, holders, minBytes, batchSize, cancellationToken);
    }
}
