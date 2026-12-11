using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Application.Interfaces.Cleanup;

public interface ICleanupDataRepository
{
    Task<Guid?> ReadSupervisorContactAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<Guid?> ReadSupervisorUnitAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<Guid?> ReadOwnCompanyAccountAsync(ICleanupDbSession session, IReadOnlyCollection<string> keptAccountIds, CancellationToken cancellationToken = default);

    Task<long> CountOrphansAsync(ICleanupDbSession session, IReadOnlyList<CleanupOrphanProbe> probes, CancellationToken cancellationToken = default);

    Task<long> CountRowsAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default);

    Task<long> CountRowsJoinedWithSetAsync(ICleanupDbSession session, string table, string column, CleanupSetKind parentSet, string parentTable, string? filterColumn, string? filterValue, CancellationToken cancellationToken = default);

    Task<long> CountTotalRowsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<long> CountMeasuredRowsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<long> CountStagedRowsLeftAsync(ICleanupDbSession session, string table, string stagingSet, string sparedCondition, CancellationToken cancellationToken = default);

    Task<long> CountProcessStateRowsAsync(ICleanupDbSession session, IReadOnlyCollection<string> tables, CancellationToken cancellationToken = default);

    Task<long> CountSetRowsAsync(ICleanupDbSession session, string setName, CancellationToken cancellationToken = default);

    Task<long> CountRowsJoinedWithSetNameAsync(ICleanupDbSession session, string table, string column, string setName, CancellationToken cancellationToken = default);

    Task<long> CountRowsMatchingBlobFilterAsync(ICleanupDbSession session, string table, string filter, CancellationToken cancellationToken = default);

    Task<long> DeleteBatchAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CleanupKeepScope spared, bool excludeKeepSet, int batchSize, CancellationToken cancellationToken = default);

    Task<long> DeleteBatchBySetAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupDeleteBySetRequest request, CancellationToken cancellationToken = default);

    Task<long> ClearDanglingReferenceAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string column, string parentTable, Guid? newValue, string? filterColumn, string? filterValue, CancellationToken cancellationToken = default);

    Task<long> DeleteJoinedWithSetAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string setName, string joinColumn, IReadOnlyCollection<CleanupColumnRef> heldBy, CancellationToken cancellationToken = default);

    Task<long> DeleteUnreferencedFromSetAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string setName, IReadOnlyCollection<CleanupColumnRef> referencedBy, CancellationToken cancellationToken = default);

    Task<long> DeleteBatchMatchingFilterAsync(ICleanupDbSession session, string table, string filter, int batchSize, CancellationToken cancellationToken = default);

    Task<long> MoveReferenceOfKeptRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string column, string parentSetName, IReadOnlyCollection<string> keptIds, Guid replacement, CancellationToken cancellationToken = default);

    Task<long> SetReferenceBySetAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string column, string parentSetName, Guid? value, IReadOnlyCollection<string> survivingIds, Guid? survivingReplacement, CancellationToken cancellationToken = default);
}
