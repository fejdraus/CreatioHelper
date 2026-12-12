using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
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

    public Task<long> CountRowsJoinedWithSetAsync(ICleanupDbSession session, string table, string column, CleanupSetKind parentSet, string parentTable, string? filterColumn, string? filterValue, CancellationToken cancellationToken = default)
    {
        return _inner.CountRowsJoinedWithSetAsync(session, table, column, parentSet, parentTable, filterColumn, filterValue, cancellationToken);
    }

    public Task<long> CountTotalRowsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        return _inner.CountTotalRowsAsync(session, cancellationToken);
    }

    public Task<long> CountMeasuredRowsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        return _inner.CountMeasuredRowsAsync(session, cancellationToken);
    }

    public Task<long> CountStagedRowsLeftAsync(ICleanupDbSession session, string table, string stagingSet, string sparedCondition, CancellationToken cancellationToken = default)
    {
        return _inner.CountStagedRowsLeftAsync(session, table, stagingSet, sparedCondition, cancellationToken);
    }

    public Task<long> CountProcessStateRowsAsync(ICleanupDbSession session, IReadOnlyCollection<string> tables, CancellationToken cancellationToken = default)
    {
        return _inner.CountProcessStateRowsAsync(session, tables, cancellationToken);
    }

    public Task<long> CountSetRowsAsync(ICleanupDbSession session, string setName, CancellationToken cancellationToken = default)
    {
        return _inner.CountSetRowsAsync(session, setName, cancellationToken);
    }

    public Task<long> CountRowsJoinedWithSetNameAsync(ICleanupDbSession session, string table, string column, string setName, CancellationToken cancellationToken = default)
    {
        return _inner.CountRowsJoinedWithSetNameAsync(session, table, column, setName, cancellationToken);
    }

    public Task<long> CountRowsMatchingBlobFilterAsync(ICleanupDbSession session, string table, string filter, CancellationToken cancellationToken = default)
    {
        return _inner.CountRowsMatchingBlobFilterAsync(session, table, filter, cancellationToken);
    }

    public Task<long> DeleteBatchAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CleanupKeepScope spared, bool excludeKeepSet, int batchSize, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteBatchAsync(session, transaction, table, spared, excludeKeepSet, batchSize, cancellationToken);
    }

    public Task<long> DeleteBatchBySetAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupDeleteBySetRequest request, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteBatchBySetAsync(session, transaction, request, cancellationToken);
    }

    public Task<long> ClearDanglingReferenceAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string column, string parentTable, Guid? newValue, string? filterColumn, string? filterValue, CancellationToken cancellationToken = default)
    {
        return _inner.ClearDanglingReferenceAsync(session, transaction, table, column, parentTable, newValue, filterColumn, filterValue, cancellationToken);
    }

    public Task<long> DeleteJoinedWithSetAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string setName, string joinColumn, IReadOnlyCollection<CleanupColumnRef> heldBy, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteJoinedWithSetAsync(session, transaction, table, setName, joinColumn, heldBy, cancellationToken);
    }

    public Task<long> DeleteUnreferencedFromSetAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string setName, IReadOnlyCollection<CleanupColumnRef> referencedBy, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteUnreferencedFromSetAsync(session, transaction, table, setName, referencedBy, cancellationToken);
    }

    public Task<long> DeleteBatchMatchingFilterAsync(ICleanupDbSession session, string table, string filter, int batchSize, CancellationToken cancellationToken = default)
    {
        return _inner.DeleteBatchMatchingFilterAsync(session, table, filter, batchSize, cancellationToken);
    }

    public Task<long> MoveReferenceOfKeptRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string column, string parentSetName, IReadOnlyCollection<string> keptIds, Guid replacement, CancellationToken cancellationToken = default)
    {
        return _inner.MoveReferenceOfKeptRowsAsync(session, transaction, table, column, parentSetName, keptIds, replacement, cancellationToken);
    }

    public Task<long> SetReferenceBySetAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string column, string parentSetName, Guid? value, IReadOnlyCollection<string> survivingIds, Guid? survivingReplacement, CancellationToken cancellationToken = default)
    {
        return _inner.SetReferenceBySetAsync(session, transaction, table, column, parentSetName, value, survivingIds, survivingReplacement, cancellationToken);
    }
}
