using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class CleanupLinks
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    private readonly ICleanupJournalRepository _journal;
    private readonly ICleanupSchemaRepository _schema;
    private readonly ICleanupDataRepository _data;

    public CleanupLinks(ICleanupJournalRepository journal, ICleanupSchemaRepository schema, ICleanupDataRepository data)
    {
        _journal = journal;
        _schema = schema;
        _data = data;
    }

    public async Task<long> CountAsync(CleanupRunContext run, CleanupPlanStep step, CancellationToken cancellationToken)
    {
        var change = ChangeOf(run, step);
        if (change is null)
        {
            return 0;
        }

        return IsAboutAMissingRow(step)
            ? await _data.CountDanglingReferencesAsync(run.Session, change, cancellationToken)
            : await _data.CountReferencesToChangeAsync(run.Session, change, cancellationToken);
    }

    public async Task<long> RunAsync(CleanupRunContext run, CleanupPlanStep step, bool suspendTriggers, CancellationToken cancellationToken)
    {
        var change = ChangeOf(run, step);
        bool holdTriggers = suspendTriggers && step.Action is CleanupAction.RepointToSupervisor or CleanupAction.RepointOrphanAuthor;
        if (change is null || (holdTriggers && await CountAsync(run, step, cancellationToken) == 0))
        {
            return 0;
        }

        await using var transaction = await run.Session.BeginTransactionAsync(cancellationToken);
        var suspended = holdTriggers
            ? await _schema.SuspendUpdateTriggersAsync(run.Session, transaction, step.Table, cancellationToken)
            : [];
        long changed = IsAboutAMissingRow(step)
            ? await _data.ClearDanglingReferenceAsync(run.Session, transaction, change, cancellationToken)
            : await _data.ChangeReferencesAsync(run.Session, transaction, change, null, cancellationToken);
        if (changed == 0)
        {
            return 0;
        }

        await _schema.ResumeTriggersAsync(run.Session, transaction, step.Table, suspended, cancellationToken);
        await _journal.MarkStepAsync(run.Session, transaction, run.RunId, step.Order, "done", changed, changed, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    public async Task<long> ReleaseAsync(CleanupRunContext run, string parentTable, CancellationToken cancellationToken)
    {
        long released = 0;
        foreach (var step in run.LinksTo(parentTable))
        {
            string? replacement = CleanupExecutor.ReplacementFor(run.Profile, parentTable, run.OwnCompany);
            var rows = run.StayOf(step.Table);
            if (rows.Kind == CleanupStayKind.NothingStays || (replacement is null && !run.CanBeEmpty(step.Table, step.Column!)))
            {
                continue;
            }

            var change = new CleanupReferenceChange(
                rows,
                step.Column!,
                run.StayOf(parentTable),
                step.FilterColumn,
                step.FilterValue,
                replacement is null ? null : Guid.Parse(replacement),
                [],
                null);
            if (run.IsGuarded(step.Table, step.Column!) && await _data.CountReferencesToChangeAsync(run.Session, change, cancellationToken) == 0)
            {
                continue;
            }

            long batch;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                batch = await _data.ChangeReferencesAsync(run.Session, null, change, run.BatchSize, cancellationToken);
                if (batch > 0)
                {
                    released += batch;
                    await _journal.SetPhaseAsync(run.Session, run.RunId, $"releasing links of kept rows before deleting {parentTable}: {step.Table}.{step.Column}, {released:N0} released so far", cancellationToken);
                }
            }
            while (batch >= run.BatchSize);
        }

        if (released > 0)
        {
            run.Notes.Add($"{released:N0} link(s) of held back rows were released before {parentTable} was deleted: the column was emptied or moved to the replacement so the row it points at can go");
            await _journal.SetPhaseAsync(run.Session, run.RunId, string.Empty, cancellationToken);
        }

        return released;
    }

    public async Task<string?> ReleaseConflictingReferenceAsync(CleanupRunContext run, string table, string constraint, CancellationToken cancellationToken)
    {
        var end = await _schema.ReadForeignKeyEndAsync(run.Session, constraint, cancellationToken);
        var parent = run.StayOf(table);
        if (end is null
            || end.ColumnCount != 1
            || !Names.Equals(end.ParentTable, table)
            || Names.Equals(end.ChildTable, table)
            || parent.Kind == CleanupStayKind.EverythingStays)
        {
            return null;
        }

        var spared = CleanupExecutor.KeptRowIds(run.Profile, end.ChildTable);
        if (run.Profile.KeepRecordDropDataIds.TryGetValue(end.ChildTable, out var withoutData))
        {
            spared.AddRange(withoutData);
        }

        await using var transaction = await run.Session.BeginTransactionAsync(cancellationToken);
        var (deleted, wereStaying) = await _data.DeleteRowsPointingAtGoingRowsAsync(run.Session, transaction, run.StayOf(end.ChildTable), end.ChildColumn, parent, spared, cancellationToken);
        if (deleted == 0)
        {
            return null;
        }

        if (wereStaying > 0)
        {
            await _journal.AddLostRowsAsync(run.Session, transaction, run.RunId, end.ChildTable, wereStaying, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        run.LostToConflicts[end.ChildTable] = run.LostToConflicts.GetValueOrDefault(end.ChildTable) + wereStaying;
        return $"{deleted:N0} row(s) of {end.ChildTable} that pointed at it through {end.ChildColumn}";
    }

    private static CleanupReferenceChange? ChangeOf(CleanupRunContext run, CleanupPlanStep step)
    {
        var rows = run.StayOf(step.Table);
        if (step.Column is null || step.ParentTable is null || rows.Kind == CleanupStayKind.NothingStays)
        {
            return null;
        }

        Guid? chosen = CleanupExecutor.RepointTarget(run.Profile, step.ParentTable);
        var parent = run.StayOf(step.ParentTable);
        if (IsAboutAMissingRow(step))
        {
            Guid? author = step.Action == CleanupAction.RepointOrphanAuthor ? chosen ?? run.Supervisor : null;
            return new CleanupReferenceChange(rows, step.Column, parent, step.FilterColumn, step.FilterValue, author, CleanupExecutor.KeptRowIds(run.Profile, step.Table), null);
        }

        if (parent.Kind == CleanupStayKind.EverythingStays)
        {
            return null;
        }

        Guid? replacement = chosen ?? run.Supervisor;
        Guid? keepReplacement = chosen;
        if (chosen is null)
        {
            if (Names.Equals(step.ParentTable, "SysAdminUnit"))
            {
                replacement = run.SupervisorUnit;
                keepReplacement = run.SupervisorUnit;
            }
            else if (Names.Equals(step.ParentTable, CleanupExecutor.AccountTable))
            {
                replacement = run.OwnCompany;
                keepReplacement = run.OwnCompany;
            }
            else if (Names.Equals(step.ParentTable, "Contact"))
            {
                keepReplacement = run.Supervisor;
            }
        }

        return step.Action == CleanupAction.SetNull
            ? new CleanupReferenceChange(rows, step.Column, parent, step.FilterColumn, step.FilterValue, null, CleanupExecutor.KeptRowIds(run.Profile, step.Table), keepReplacement)
            : new CleanupReferenceChange(rows, step.Column, parent, step.FilterColumn, step.FilterValue, replacement, [], null);
    }

    private static bool IsAboutAMissingRow(CleanupPlanStep step)
    {
        return step.Action is CleanupAction.ClearOrphanReference or CleanupAction.RepointOrphanAuthor;
    }
}
