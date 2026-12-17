using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Application.Interfaces.Cleanup;

public interface ICleanupWorkingSetRepository
{
    Task CreateSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default);

    Task<long> CountSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default);

    Task<long> SeedKeptRowsAsync(ICleanupDbSession session, string table, IReadOnlyCollection<string> ids, CleanupSetKind into, CancellationToken cancellationToken = default);

    Task<long> SeedKeptRowsByDateAsync(ICleanupDbSession session, string table, CleanupRowFilter filter, CleanupSetKind into, IReadOnlyList<string> except, CancellationToken cancellationToken = default);

    Task<long> SeedKeptNewestRowsAsync(ICleanupDbSession session, string table, long count, CleanupSetKind into, IReadOnlyList<string> except, CancellationToken cancellationToken = default);

    Task<long> PushKeptEdgeAsync(ICleanupDbSession session, string table, string column, string parentTable, string? filterColumn, string? filterValue, CleanupSetKind into, CancellationToken cancellationToken = default);

    Task<long> SeedNamedRecordsAsync(ICleanupDbSession session, CleanupStayRules? marked, CleanupDataLink link, CancellationToken cancellationToken = default);

    Task<long> PromoteAsync(ICleanupDbSession session, string table, CleanupSetKind from, CleanupSetKind to, CleanupSetKind source, CancellationToken cancellationToken = default);

    Task ReleaseSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default);

    Task<string> ReleaseAllSetsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<string>> ReadNonEmptySetsAsync(ICleanupDbSession session, CleanupSetKind kind, CancellationToken cancellationToken = default);

    Task DropSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default);

    Task<bool> AnyRowIsMarkedAsync(ICleanupDbSession session, CleanupStayRules rules, CancellationToken cancellationToken = default);

    Task<long> FillStaySetAsync(ICleanupDbSession session, CleanupStayRules rules, CleanupStayLink? searchFrom, CancellationToken cancellationToken = default);

    Task<long> NarrowStaySetAsync(ICleanupDbSession session, CleanupStayRules rules, bool holdsRowsAbove, CancellationToken cancellationToken = default);

    Task<bool> StayingRowHangsOnAGoingOneAsync(ICleanupDbSession session, CleanupTableStay stay, string hierarchyColumn, CancellationToken cancellationToken = default);

    Task<(long Changed, long Above)> KeepRowsAboveStayingOnesAsync(ICleanupDbSession session, CleanupStayRules rules, string hierarchyColumn, CancellationToken cancellationToken = default);

    Task<long> CountStayingRowsAsync(ICleanupDbSession session, CleanupTableStay stay, CancellationToken cancellationToken = default);

    Task<bool> RecordGoesAsync(ICleanupDbSession session, CleanupTableStay stay, string id, CancellationToken cancellationToken = default);

    Task<CleanupLimitBorder> ReadSharedLimitBorderAsync(ICleanupDbSession session, CleanupStayRules unlimited, CleanupStayRules withoutTheShare, bool listed, long maxRows, bool orderedByDate, CancellationToken cancellationToken = default);

    Task<CleanupSetSize> MeasureStaySetsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupStaySetSize>> ReadStaySetSizesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);
}
