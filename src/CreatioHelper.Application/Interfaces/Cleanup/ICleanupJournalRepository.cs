using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces.Cleanup;

public interface ICleanupJournalRepository
{
    Task EnsureJournalAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task EnsureResumeColumnsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task EnsureHeartbeatColumnAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task EnsureProgressColumnsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task TouchHeartbeatAsync(ICleanupDbSession session, Guid runId, CleanupCurrentStep? step, CancellationToken cancellationToken = default);

    Task ClearHeartbeatAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default);

    Task<bool> JournalExistsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task InsertRunAsync(ICleanupDbSession session, Guid runId, CleanupPlan plan, CleanupProfile profile, bool dryRun, CancellationToken cancellationToken = default);

    Task InsertStepsAsync(ICleanupDbSession session, Guid runId, CleanupPlan plan, CancellationToken cancellationToken = default);

    Task<int> StorePlanOnlyAsync(ICleanupDbSession session, Guid runId, CleanupPlan plan, CleanupProfile profile, CancellationToken cancellationToken = default);

    Task MarkStepAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, Guid runId, int stepNumber, string status, long planned, long affected, string? message, CancellationToken cancellationToken = default);

    Task MarkStepsAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, Guid runId, IReadOnlyCollection<int> stepNumbers, string status, long planned, long affected, string? message, CancellationToken cancellationToken = default);

    Task SaveToolAsync(ICleanupDbSession session, Guid runId, IReadOnlyCollection<int> stepNumbers, CleanupToolChoice choice, bool preliminary, CancellationToken cancellationToken = default);

    Task SetPhaseAsync(ICleanupDbSession session, Guid runId, string phase, CancellationToken cancellationToken = default);

    Task SaveBeforeAsync(ICleanupDbSession session, Guid runId, CleanupSnapshot before, CancellationToken cancellationToken = default);

    Task SaveMaterializedAsync(ICleanupDbSession session, Guid runId, long rows, CancellationToken cancellationToken = default);

    Task SaveOutcomeAsync(ICleanupDbSession session, Guid runId, long afterTotalRows, long affected, IReadOnlyList<CleanupInvariantResult> invariants, CancellationToken cancellationToken = default);

    Task CloseRunAsync(ICleanupDbSession session, Guid runId, string status, CancellationToken cancellationToken = default);

    Task<Guid?> ReadUnfinishedRunAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<CleanupRunOutcome?> ReadOutcomeAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default);

    Task<CleanupResumeState?> ReadResumeStateAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default);

    Task<CleanupResumeState?> ReadPlanOfRunAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default);

    Task<CleanupRunProgress> ReadProgressAsync(ICleanupDbSession session, int afterStep, CancellationToken cancellationToken = default);

    Task<bool> IsRunAliveAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default);

    Task AppendRunLogAsync(ICleanupDbSession session, Guid runId, IReadOnlyList<string> lines, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ReadRunLogAsync(ICleanupDbSession session, Guid runId, int limit, CancellationToken cancellationToken = default);

    Task RecordDroppedKeysAsync(ICleanupDbSession session, Guid runId, IReadOnlyList<CleanupDroppedKey> keys, CancellationToken cancellationToken = default);

    Task AdoptDroppedKeysAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task MarkTableMaterializedAsync(ICleanupDbSession session, Guid runId, string stage, string table, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ReadMaterializedTablesAsync(ICleanupDbSession session, Guid runId, string stage, CancellationToken cancellationToken = default);

    Task AddLostRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, Guid runId, string table, long rows, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, long>> ReadLostRowsAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default);

    Task MarkTableStayAsync(ICleanupDbSession session, Guid runId, CleanupTableStay stay, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupTableStay>> ReadTableStaysAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default);

    Task<string> RemoveJournalAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<CleanupTableRemoval> RemoveAllOwnTablesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task RecordSchemaChangeAsync(ICleanupDbSession session, Guid runId, string objectName, string changeKind, string revertScript, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupSchemaChange>> ReadPendingSchemaChangesAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, long>> CountPendingSchemaChangesByKindAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default);

    Task ResumeRunAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default);

    Task CancelUnfinishedStepsAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default);

    Task<Guid?> ReadLastPlannedRunAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> ReadClosedRunsWithPendingSchemaChangesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task MarkSchemaChangeRevertedAsync(ICleanupDbSession session, Guid changeId, CancellationToken cancellationToken = default);

    Task<long> CountPendingSchemaChangesAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default);

    Task<long> CountAllPendingSchemaChangesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);
}
