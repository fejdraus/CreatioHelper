using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class CleanupTableEmptier
{
    private const int HeavyCascadeBatchSize = 500;

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    private readonly ICleanupJournalRepository _journal;
    private readonly ICleanupSchemaRepository _schema;
    private readonly ICleanupDataRepository _data;
    private readonly ICleanupDbErrors _errors;
    private readonly CleanupBorrowedSchema _borrowed;
    private readonly CleanupLinks _links;
    private readonly bool _holdsUpdateTriggers;
    private readonly Dictionary<string, string> _onlyBatches = new(Names);
    private readonly HashSet<string> _refusedByTrigger = new(Names);
    private int _truncated;
    private int _carried;
    private int _batched;
    private int _walked;
    private int _refused;

    public CleanupTableEmptier(ICleanupJournalRepository journal, ICleanupSchemaRepository schema, ICleanupDataRepository data, ICleanupDbErrors errors, CleanupBorrowedSchema borrowed, CleanupLinks links, bool holdsUpdateTriggers)
    {
        _journal = journal;
        _schema = schema;
        _data = data;
        _errors = errors;
        _borrowed = borrowed;
        _links = links;
        _holdsUpdateTriggers = holdsUpdateTriggers;
    }

    public string Describe()
    {
        return $"how the tables were emptied: {_truncated:N0} in one operation, {_carried:N0} by carrying the rows that stay out and back, {_batched:N0} in batches, {_refused:N0} of them because the server refused the faster way and {_walked:N0} of them in order of Id";
    }

    public async Task<CleanupEmptiedTable> EmptyAsync(CleanupRunContext run, CleanupTableStay stay, IReadOnlyList<int> steps, CleanupTableRows rows, long deletedEarlier, CancellationToken cancellationToken)
    {
        var held = run.DeleteTriggersOf(stay.Table);
        var traits = await _schema.ReadTableTraitsAsync(run.Session, stay.Table, held, cancellationToken);
        var keys = await _schema.ReadKeysPointingAtAsync(run.Session, stay.Table, cancellationToken);
        traits = traits with { KeepIncomingKeys = keys.Any(key => !key.IsSelfReference && !key.MayDrop) };
        var choice = CleanupToolCatalog.Choose(run.Engine, rows, stay, traits, _onlyBatches.GetValueOrDefault(stay.Table), BatchSizeFor(run, stay.Table), _refusedByTrigger.Contains(stay.Table));
        await LogToolAsync(run, stay.Table, steps, choice, cancellationToken);
        await _borrowed.HoldTriggersAsync(run.Session, run.RunId, stay.Table, held, cancellationToken);
        string? whyBatches = choice.Strategy == CleanupStrategy.Batches ? choice.Describe() : null;

        var way = CleanupStrategy.Batches;
        long removed = -1;
        if (whyBatches is null)
        {
            if (await RowsThatStayPointAtRowsThatGoAsync(run, stay, rows, keys, cancellationToken))
            {
                await LogToolAsync(run, stay.Table, steps,
                    choice with { Strategy = CleanupStrategy.Batches, Reason = $"preliminary DELETE so incoming foreign-key actions run; then re-evaluate {choice.Strategy}" }, cancellationToken);
                keys = await LetKeysActAsync(run, stay, steps, rows, keys, deletedEarlier, cancellationToken);
                var left = await _data.CountTableRowsAsync(run.Session, null, stay, cancellationToken);
                run.Notes.Add($"{stay.Table}: {rows.Going - left.Going:N0} row(s) that rows of other tables still pointed at were deleted first, with the foreign keys on, so each key did what its delete rule says");
                deletedEarlier += rows.Going - left.Going;
                rows = left;
            }

            choice = CleanupToolCatalog.Choose(run.Engine, rows, stay, traits, batchSize: BatchSizeFor(run, stay.Table), triggerRefused: _refusedByTrigger.Contains(stay.Table));
            way = choice.Strategy;
            await LogToolAsync(run, stay.Table, steps, choice, cancellationToken);
            if (way == CleanupStrategy.Batches)
            {
                whyBatches = choice.Describe();
            }
            else
            {
                keys = await DropKeysAsync(run, keys, key => !key.IsSelfReference, cancellationToken);
                try
                {
                    removed = way == CleanupStrategy.Truncate
                        ? await TruncateAsync(run, stay, steps, rows, deletedEarlier, cancellationToken)
                        : await CarryAsync(run, stay, steps, rows, deletedEarlier, cancellationToken);
                    whyBatches = "the rows that were put back were not the rows that were carried out";
                }
                catch (Exception refused) when (IsRefusal(refused, cancellationToken))
                {
                    whyBatches = refused.Message;
                }

                if (removed < 0)
                {
                    _refused++;
                    way = CleanupStrategy.Batches;
                    run.Notes.Add($"{stay.Table}: the rows are deleted in batches, because the server refused the faster way and nothing was changed by it: {whyBatches}");
                    _onlyBatches[stay.Table] = $"{choice.Strategy} refused by server: {whyBatches}";
                    choice = CleanupToolCatalog.Choose(run.Engine, rows, stay, traits, _onlyBatches[stay.Table], BatchSizeFor(run, stay.Table), _refusedByTrigger.Contains(stay.Table));
                    await LogToolAsync(run, stay.Table, steps, choice, cancellationToken);
                    whyBatches = choice.Describe();
                }
            }
        }

        if (removed < 0)
        {
            removed = await DeleteInBatchesAsync(run, stay, steps, rows, traits, keys, whyBatches!, choice, deletedEarlier, cancellationToken);
        }

        await _borrowed.ReleaseTriggersAsync(run.Session, run.RunId, stay.Table, held, cancellationToken);
        return new CleanupEmptiedTable(removed, way);
    }

    private async Task LogToolAsync(CleanupRunContext run, string table, IReadOnlyList<int> steps, CleanupToolChoice choice, CancellationToken cancellationToken)
    {
        await _journal.SaveToolAsync(run.Session, run.RunId, steps, choice, false, cancellationToken);
        await _journal.AppendRunLogAsync(run.Session, run.RunId, [$"{table}: {choice.Describe()}"], cancellationToken);
    }

    private static bool IsTheHierarchy(CleanupIncomingKey key, string? hierarchy)
    {
        return key.IsSelfReference && key.Columns.Count == 1 && Names.Equals(key.Columns[0].Child, hierarchy);
    }

    private async Task<bool> RowsThatStayPointAtRowsThatGoAsync(CleanupRunContext run, CleanupTableStay stay, CleanupTableRows rows, IReadOnlyList<CleanupIncomingKey> keys, CancellationToken cancellationToken)
    {
        string? hierarchy = run.HierarchyOf(stay.Table);
        foreach (var key in keys.Where(key => !key.IsDisabled && (key.IsSelfReference
            ? rows.Standing > rows.Going && !IsTheHierarchy(key, hierarchy)
            : !run.Waiting.Contains(key.ChildTable))))
        {
            var child = run.StayOf(key.ChildTable);
            if (child.Kind != CleanupStayKind.NothingStays && await _data.StayingRowPointsAtGoingRowAsync(run.Session, child, key, stay, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<IReadOnlyList<CleanupIncomingKey>> LetKeysActAsync(
        CleanupRunContext run,
        CleanupTableStay stay,
        IReadOnlyList<int> steps,
        CleanupTableRows rows,
        IReadOnlyList<CleanupIncomingKey> keys,
        long deletedEarlier,
        CancellationToken cancellationToken)
    {
        int batchSize = BatchSizeFor(run, stay.Table);
        var harmless = new HashSet<CleanupIncomingKey>();
        foreach (var key in keys.Where(key => key.IsSelfReference && !key.IsDisabled))
        {
            if (!await _data.StayingRowPointsAtGoingRowAsync(run.Session, stay, key, stay, cancellationToken))
            {
                harmless.Add(key);
            }
        }

        keys = await DropKeysAsync(run, keys, key => !key.IsDisabled && (harmless.Contains(key) || LosesRowsLater(run, key, rows, batchSize, null)), cancellationToken);
        long deleted = 0;
        foreach (var key in keys.Where(key => !key.IsDisabled).OrderByDescending(key => key.IsSelfReference).ThenByDescending(key => key.RefusesDelete))
        {
            long batch;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var transaction = await run.Session.BeginTransactionAsync(cancellationToken);
                batch = await _data.DeleteGoingRowsPointedAtAsync(run.Session, transaction, stay, key, batchSize, cancellationToken);
                deleted += batch;
                await _journal.MarkStepAsync(run.Session, transaction, run.RunId, steps[0], "running", deletedEarlier + rows.Going, deletedEarlier + deleted, null, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            while (batch >= batchSize);
        }

        return keys;
    }

    private static bool LosesRowsLater(CleanupRunContext run, CleanupIncomingKey key, CleanupTableRows rows, int batchSize, string? hierarchy)
    {
        return key.IsSelfReference
            ? rows.Going > batchSize && !IsTheHierarchy(key, hierarchy)
            : run.Waiting.Contains(key.ChildTable);
    }

    private async Task<IReadOnlyList<CleanupIncomingKey>> DropKeysAsync(CleanupRunContext run, IReadOnlyList<CleanupIncomingKey> keys, Func<CleanupIncomingKey, bool> goes, CancellationToken cancellationToken)
    {
        var going = keys.Where(key => key.MayDrop && goes(key)).ToList();
        foreach (var key in going)
        {
            await _borrowed.DropKeyAsync(run.Session, run.RunId, key, cancellationToken);
        }

        return keys.Except(going).ToList();
    }

    private async Task<long> TruncateAsync(CleanupRunContext run, CleanupTableStay stay, IReadOnlyList<int> steps, CleanupTableRows rows, long deletedEarlier, CancellationToken cancellationToken)
    {
        await using var transaction = await run.Session.BeginTransactionAsync(cancellationToken);
        var truncated = await _data.TruncateTableAsync(run.Session, transaction, stay.Table, cancellationToken);
        await ContinueNumbersAsync(run, transaction, stay.Table, truncated, cancellationToken);
        long removed = deletedEarlier + truncated.Rows;
        await MarkDoneAsync(run, transaction, steps, deletedEarlier + rows.Going, removed, CleanupStrategy.Truncate.Describe(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _truncated++;
        return removed;
    }

    private async Task ContinueNumbersAsync(CleanupRunContext run, ICleanupDbTransaction transaction, string table, CleanupTruncatedTable truncated, CancellationToken cancellationToken)
    {
        if (truncated.NextNumber is not null)
        {
            await _data.ContinueNumbersAsync(run.Session, transaction, table, truncated.NextNumber, cancellationToken);
        }
    }

    private async Task<long> CarryAsync(CleanupRunContext run, CleanupTableStay stay, IReadOnlyList<int> steps, CleanupTableRows rows, long deletedEarlier, CancellationToken cancellationToken)
    {
        await using var transaction = await run.Session.BeginTransactionAsync(cancellationToken);
        long carried = await _data.CopyStayingRowsAsync(run.Session, transaction, stay, cancellationToken);
        var triggers = await _schema.SuspendInsertTriggersAsync(run.Session, transaction, stay.Table, cancellationToken);
        var truncated = await _data.TruncateTableAsync(run.Session, transaction, stay.Table, cancellationToken);
        long putBack = await _data.PutRowsBackAsync(run.Session, transaction, stay.Table, cancellationToken);
        if (putBack != carried || truncated.Rows - putBack < rows.Going)
        {
            return -1;
        }

        await ContinueNumbersAsync(run, transaction, stay.Table, truncated, cancellationToken);
        long removed = deletedEarlier + truncated.Rows - putBack;
        await _schema.ResumeTriggersAsync(run.Session, transaction, stay.Table, triggers, cancellationToken);
        await MarkDoneAsync(run, transaction, steps, deletedEarlier + rows.Going, removed, $"{CleanupStrategy.Carry.Describe()}: {putBack:N0} row(s) stay", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _carried++;
        return removed;
    }

    private async Task<long> DeleteInBatchesAsync(
        CleanupRunContext run,
        CleanupTableStay stay,
        IReadOnlyList<int> steps,
        CleanupTableRows rows,
        CleanupTableTraits traits,
        IReadOnlyList<CleanupIncomingKey> keys,
        string why,
        CleanupToolChoice choice,
        long deletedEarlier,
        CancellationToken cancellationToken)
    {
        string? hierarchy = run.HierarchyOf(stay.Table);
        int batchSize = BatchSizeFor(run, stay.Table);
        await DropKeysAsync(run, keys, key => !key.IsDisabled && LosesRowsLater(run, key, rows, batchSize, hierarchy), cancellationToken);

        bool severalBatches = rows.Going > batchSize;
        string? index = choice.IdIndex;
        var walk = WalkAlong(severalBatches ? index : null);
        CleanupIdWalk? WalkAlong(string? along)
        {
            return along is null ? null : new CleanupIdWalk(along, hierarchy, batchSize, traits.HasInsteadOfDeleteTrigger);
        }

        async Task<long> DeleteAllBatchesAsync(CleanupTableRows left, long deleted, bool last)
        {
            long removedNow = 0;
            if (walk is null)
            {
                (removedNow, bool refused) = await DeleteFromTheStartAsync(run, stay, steps, left, traits, hierarchy, batchSize, why, deleted, last, severalBatches, cancellationToken);
                if (!refused)
                {
                    return deleted + removedNow;
                }

                walk = WalkAlong(traits.OtherIdIndex);
                choice = CleanupToolCatalog.Choose(run.Engine, left, stay, traits, why, batchSize, triggerRefused: true);
                await LogToolAsync(run, stay.Table, steps, choice, cancellationToken);
            }

            return await DeleteInOrderOfIdAsync(run, stay, steps, left, traits, walk!, why, deleted, removedNow, last, cancellationToken);
        }

        long removed = await DeleteAllBatchesAsync(rows, deletedEarlier, hierarchy is null);
        if (hierarchy is not null)
        {
            var last = await _data.ReadLoopRowAsync(run.Session, stay, cancellationToken);
            if (last is not null)
            {
                removed += run.LoopsCanBeOpened(stay.Table)
                    ? await DeleteOpenedLoopsAsync(run, stay, hierarchy, last, batchSize, DeleteAllBatchesAsync, removed, cancellationToken)
                    : await DeleteLoopsAtOnceAsync(run, stay, keys, traits, cancellationToken);
            }

            await using var transaction = await run.Session.BeginTransactionAsync(cancellationToken);
            await MarkDoneAsync(run, transaction, steps, rows.Going, removed, $"{CleanupStrategy.Batches.Describe()}: {why}", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        _walked += walk is null ? 0 : 1;
        _batched++;
        return removed;
    }

    private async Task<long> DeleteOpenedLoopsAsync(
        CleanupRunContext run,
        CleanupTableStay stay,
        string hierarchy,
        CleanupIdBorder last,
        int batchSize,
        Func<CleanupTableRows, long, bool, Task<long>> deleteAllBatches,
        long deletedEarlier,
        CancellationToken cancellationToken)
    {
        long changed;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var pointing = await run.Session.BeginTransactionAsync(cancellationToken);
            var held = _holdsUpdateTriggers
                ? await run.HoldUpdateTriggersAsync(_schema, pointing, stay.Table, cancellationToken)
                : [];
            changed = await _data.PointLoopRowsAtAsync(run.Session, pointing, stay, hierarchy, last, batchSize, cancellationToken);
            await _schema.ResumeTriggersAsync(run.Session, pointing, stay.Table, held, cancellationToken);
            await pointing.CommitAsync(cancellationToken);
        }
        while (changed >= batchSize);

        long deleted = await deleteAllBatches(await _data.CountTableRowsAsync(run.Session, null, stay, cancellationToken), deletedEarlier, false);
        await using var transaction = await run.Session.BeginTransactionAsync(cancellationToken);
        deleted += await _data.DeleteLastLoopRowAsync(run.Session, transaction, stay, hierarchy, last, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return deleted - deletedEarlier;
    }

    private async Task<long> DeleteLoopsAtOnceAsync(CleanupRunContext run, CleanupTableStay stay, IReadOnlyList<CleanupIncomingKey> keys, CleanupTableTraits traits, CancellationToken cancellationToken)
    {
        long before = traits.HasInsteadOfDeleteTrigger ? (await _data.CountTableRowsAsync(run.Session, null, stay, cancellationToken)).Going : 0;
        var resolved = new HashSet<string>(Names);
        while (true)
        {
            try
            {
                await using var transaction = await run.Session.BeginTransactionAsync(cancellationToken);
                long deleted = await _data.DeleteLoopRowsAsync(run.Session, transaction, stay, cancellationToken);
                if (traits.HasInsteadOfDeleteTrigger)
                {
                    deleted = before - (await _data.CountTableRowsAsync(run.Session, transaction, stay, cancellationToken)).Going;
                }

                await transaction.CommitAsync(cancellationToken);
                return deleted;
            }
            catch (Exception refused) when (IsRefusal(refused, cancellationToken))
            {
                string? key = KeyOfAnotherTable(refused, keys);
                string? released = key is not null && resolved.Add(key)
                    ? await _links.ReleaseConflictingReferenceAsync(run, stay.Table, key, cancellationToken)
                    : null;
                if (released is null)
                {
                    run.Notes.Add($"{stay.Table}: the rows that point at themselves or at each other could not be deleted in one statement and were kept: {refused.Message}");
                    return 0;
                }

                run.Notes.Add($"{stay.Table}: foreign key {key} held back the rows that point at themselves or at each other; the delete was repeated after deleting {released}");
            }
        }
    }

    private string? KeyOfAnotherTable(Exception error, IReadOnlyList<CleanupIncomingKey> keys)
    {
        if (_errors.Classify(error) != CleanupDbFailure.ReferenceConflict)
        {
            return null;
        }

        string? key = _errors.ReadConflictingConstraint(error);
        return keys.Any(one => one.IsSelfReference && Names.Equals(one.Name, key)) ? null : key;
    }

    private async Task<(long Removed, bool Refused)> DeleteFromTheStartAsync(
        CleanupRunContext run,
        CleanupTableStay stay,
        IReadOnlyList<int> steps,
        CleanupTableRows rows,
        CleanupTableTraits traits,
        string? hierarchy,
        int batchSize,
        string why,
        long deletedEarlier,
        bool last,
        bool severalBatches,
        CancellationToken cancellationToken)
    {
        long affected = deletedEarlier;
        long left = rows.Going;
        bool finished = false;
        while (!finished)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var transaction = await run.Session.BeginTransactionAsync(cancellationToken);
            long batch = await _data.DeleteGoingRowsAsync(run.Session, transaction, stay, hierarchy, batchSize, cancellationToken);
            if (traits.HasInsteadOfDeleteTrigger)
            {
                long now = (await _data.CountTableRowsAsync(run.Session, transaction, stay, cancellationToken)).Going;
                bool refused = severalBatches && left - now < batch;
                batch = left - now;
                left = now;
                if (refused && _refusedByTrigger.Add(stay.Table))
                {
                    run.Notes.Add(traits.OtherIdIndex is null
                        ? $"{stay.Table}: a trigger did not let every row go, and no index begins with Id to go on by, so every batch starts from the beginning and rows behind the refused ones may stay"
                        : $"{stay.Table}: a trigger did not let every row go, so the batches go on in order of Id");
                }

                if (refused && traits.OtherIdIndex is not null)
                {
                    affected += Math.Max(batch, 0);
                    await _journal.MarkStepAsync(run.Session, transaction, run.RunId, steps[0], "running", rows.Going, affected, null, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return (affected - deletedEarlier, true);
                }
            }

            affected += Math.Max(batch, 0);
            finished = batch <= 0 || (traits.HasInsteadOfDeleteTrigger ? left == 0 : hierarchy is null && batch < batchSize);
            if (finished && last)
            {
                await MarkDoneAsync(run, transaction, steps, rows.Going, affected, $"{CleanupStrategy.Batches.Describe()}: {why}", cancellationToken);
            }
            else
            {
                await _journal.MarkStepAsync(run.Session, transaction, run.RunId, steps[0], "running", rows.Going, affected, null, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        return (affected - deletedEarlier, false);
    }

    private async Task<long> DeleteInOrderOfIdAsync(
        CleanupRunContext run,
        CleanupTableStay stay,
        IReadOnlyList<int> steps,
        CleanupTableRows rows,
        CleanupTableTraits traits,
        CleanupIdWalk walk,
        string why,
        long deletedEarlier,
        long removedFromTheStart,
        bool last,
        CancellationToken cancellationToken)
    {
        bool mayGoWithoutId = traits.IdMayBeEmpty && stay.Kind != CleanupStayKind.BySet;
        bool withoutId = mayGoWithoutId;
        bool repeated = false;
        bool finished = false;
        CleanupIdBorder? border = null;
        long affected = deletedEarlier + removedFromTheStart;
        long deleted = 0;
        while (!finished)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var transaction = await run.Session.BeginTransactionAsync(cancellationToken);
            var range = withoutId
                ? new CleanupWalkedRange(await _data.DeleteGoingRowsWithoutIdAsync(run.Session, transaction, stay, walk, cancellationToken), null)
                : await _data.DeleteNextGoingRowsAsync(run.Session, transaction, stay, walk, border, cancellationToken);
            border = range.UpTo;
            affected += range.Deleted;
            deleted += range.Deleted;
            if (withoutId)
            {
                withoutId = range.Deleted >= walk.BatchSize;
            }
            else if (border is null)
            {
                bool again = deleted > 0 && (walk.SelfReferenceColumn is not null || (traits.HasLiveDeleteTrigger && !repeated));
                if (traits.HasInsteadOfDeleteTrigger)
                {
                    long left = (await _data.CountTableRowsAsync(run.Session, transaction, stay, cancellationToken)).Going;
                    affected = deletedEarlier + Math.Max(rows.Going - left, 0);
                    again = again && left > 0;
                }

                finished = !again;
                repeated = true;
                withoutId = mayGoWithoutId;
                deleted = 0;
            }

            if (finished && last)
            {
                await MarkDoneAsync(run, transaction, steps, rows.Going, affected, $"{CleanupStrategy.Batches.Describe()}: {why}", cancellationToken);
            }
            else
            {
                await _journal.MarkStepAsync(run.Session, transaction, run.RunId, steps[0], "running", rows.Going, affected, null, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        return affected;
    }

    private async Task MarkDoneAsync(CleanupRunContext run, ICleanupDbTransaction transaction, IReadOnlyList<int> steps, long planned, long affected, string message, CancellationToken cancellationToken)
    {
        await _journal.MarkStepAsync(run.Session, transaction, run.RunId, steps[0], "done", planned, affected, message, cancellationToken);
        await _journal.MarkStepsAsync(run.Session, transaction, run.RunId, steps.Skip(1).ToList(), "done", 0, 0, DoneBy(steps[0]), cancellationToken);
    }

    internal static CleanupStrategy PlannedWay(CleanupAction action)
    {
        return CleanupSurvivors.DecidesWhatGoes(action) ? CleanupStrategy.ChosenAtRunTime
            : action == CleanupAction.CollectUnusedBlobs ? CleanupStrategy.Batches
            : CleanupStrategy.SingleStatement;
    }

    internal static string DoneBy(int step)
    {
        return $"the rows of this step went with step {step}, which empties the table once for every reason";
    }

    private static int BatchSizeFor(CleanupRunContext run, string table)
    {
        int cascades = run.Introspection.ForeignKeys.Count(key =>
            Names.Equals(key.ReferencedTable, table)
            && !key.IsSelfReference
            && !key.IsDisabled
            && Names.Equals(key.DeleteAction, "CASCADE"));
        return cascades >= CleanupBorrowedSchema.HeavyCascadeThreshold ? HeavyCascadeBatchSize : run.BatchSize;
    }

    private bool IsRefusal(Exception error, CancellationToken cancellationToken)
    {
        return !cancellationToken.IsCancellationRequested
            && _errors.Classify(error) is not (CleanupDbFailure.NotFromDatabase or CleanupDbFailure.Transient or CleanupDbFailure.UnsupportedSql);
    }
}
