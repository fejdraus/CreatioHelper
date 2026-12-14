using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Application.Interfaces.Cleanup;

public interface ICleanupWorkingSetRepository
{
    Task CreateSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default);

    Task EnsureSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default);

    Task<long> RefillFrontierAsync(ICleanupDbSession session, string table, CleanupSetKind from, CleanupSetKind to, CancellationToken cancellationToken = default);

    Task<bool> SetExistsAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default);

    Task<bool> SetHasRowsAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default);

    Task<long> CountSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default);

    Task<long> SeedAllRowsAsync(ICleanupDbSession session, string table, CleanupKeepScope keep, string? filterColumn, string? filterValue, long? maxRows, string? orderColumn, CancellationToken cancellationToken = default);

    Task<long> SeedOrphansAsync(ICleanupDbSession session, string table, string column, string parentTable, string? filterColumn, string? filterValue, long? maxRows, CancellationToken cancellationToken = default);

    Task<long> PushEdgeAsync(ICleanupDbSession session, CleanupPushEdgeRequest request, CancellationToken cancellationToken = default);

    Task<long> SeedSurvivorsOfCoveredParentAsync(ICleanupDbSession session, string table, string column, string parentTable, CancellationToken cancellationToken = default);

    Task<long> SeedKeptRowsAsync(ICleanupDbSession session, string table, IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default);

    Task<long> SeedKeptRowsByDateAsync(ICleanupDbSession session, string table, CleanupRowFilter filter, CancellationToken cancellationToken = default);

    Task<long> SeedKeptNewestRowsAsync(ICleanupDbSession session, string table, long count, CancellationToken cancellationToken = default);

    Task<long> PushKeptEdgeAsync(ICleanupDbSession session, string table, string column, string parentTable, string? filterColumn, string? filterValue, CancellationToken cancellationToken = default);

    Task<long> ReleaseKeptLinkAsync(ICleanupDbSession session, string table, string column, string parentTable, string? replacement, int batchSize, CancellationToken cancellationToken = default);

    Task<long> CountKeptLinksToReleaseAsync(ICleanupDbSession session, string table, string column, string parentTable, CancellationToken cancellationToken = default);

    Task<long> GiveUpKeptRowsAsync(ICleanupDbSession session, string table, string column, string parentTable, CancellationToken cancellationToken = default);

    Task<long> CountDateHeldGiveUpsAsync(ICleanupDbSession session, string table, string column, string parentTable, CleanupRowFilter filter, CancellationToken cancellationToken = default);

    Task<long> CountProtectedGiveUpsAsync(ICleanupDbSession session, string table, string column, string parentTable, IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> SelectSetMembersAsync(ICleanupDbSession session, CleanupSetKind kind, string table, IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default);

    Task<long> SeedOwnedHoldersAsync(ICleanupDbSession session, string setName, string holderTable, string holderColumn, string sourceSetName, CancellationToken cancellationToken = default);

    Task<long> DeleteRowsHoldingParentAsync(ICleanupDbSession session, string childTable, string childColumn, string parentTable, bool excludeKeepSet, CancellationToken cancellationToken = default);

    Task<long> PromoteAsync(ICleanupDbSession session, string table, CleanupSetKind from, CleanupSetKind to, CleanupSetKind source, CancellationToken cancellationToken = default);

    Task ReleaseSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default);

    Task<string> ReleaseAllSetsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<string>> ReadNonEmptySetsAsync(ICleanupDbSession session, CleanupSetKind kind, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ReadSetTablesAsync(ICleanupDbSession session, CleanupSetKind kind, CancellationToken cancellationToken = default);
}
