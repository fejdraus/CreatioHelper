using System.Diagnostics;
using System.Text.RegularExpressions;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class CleanupBorrowedSchema
{
    internal const int HeavyCascadeThreshold = 20;

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    private readonly ICleanupJournalRepository _journal;
    private readonly ICleanupSchemaRepository _schema;
    private readonly ICleanupDbErrors _errors;

    public CleanupBorrowedSchema(ICleanupJournalRepository journal, ICleanupSchemaRepository schema, ICleanupDbErrors errors)
    {
        _journal = journal;
        _schema = schema;
        _errors = errors;
    }

    public async Task ReturnOfClosedRunsAsync(ICleanupDbSession session, List<string> notes, CancellationToken cancellationToken)
    {
        await _journal.AdoptDroppedKeysAsync(session, cancellationToken);
        foreach (var runId in await _journal.ReadClosedRunsWithPendingSchemaChangesAsync(session, cancellationToken))
        {
            notes.Add($"run {runId} ended without putting back everything it had changed in the schema, so that is done now");
            await ReturnAsync(session, runId, notes, cancellationToken);
        }
    }

    public async Task ReturnAsync(ICleanupDbSession session, Guid runId, List<string> notes, CancellationToken cancellationToken)
    {
        var pending = await _journal.ReadPendingSchemaChangesAsync(session, runId, cancellationToken);
        if (pending.Count == 0)
        {
            return;
        }

        var watch = Stopwatch.StartNew();
        var returned = new Dictionary<string, long>(Names);
        var failures = new List<string>();
        int done = 0;
        foreach (var change in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _journal.SetPhaseAsync(session, runId, $"putting the schema back, {++done} of {pending.Count}", cancellationToken);
            try
            {
                await _schema.RunSchemaScriptAsync(session, change.RevertScript, cancellationToken);
                await _journal.MarkSchemaChangeRevertedAsync(session, change.Id, cancellationToken);
                returned[change.ChangeKind] = returned.GetValueOrDefault(change.ChangeKind) + 1;
            }
            catch (Exception ex) when (IsFromDatabase(ex, cancellationToken))
            {
                failures.Add($"{change.ObjectName}: {ex.Message}");
            }
        }

        await _journal.SetPhaseAsync(session, runId, string.Empty, cancellationToken);
        if (returned.Count > 0)
        {
            notes.Add($"the cleanup put the schema back as it was found, in {watch.Elapsed.TotalMinutes:F1} minute(s): {Describe(returned, false)}");
        }

        if (failures.Count > 0)
        {
            notes.Add($"WARNING: {failures.Count:N0} schema change(s) could not be put back, and the database stays without them: {string.Join("; ", failures.Take(5))}. The scripts that put them back are kept in _ch_cleanup_schema_change, and the next run tries them again");
        }
    }

    public async Task<string?> DescribeAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken)
    {
        var counted = await _journal.CountPendingSchemaChangesByKindAsync(session, runId, cancellationToken);
        return counted.Count == 0 ? null : Describe(counted, true);
    }

    private static string Describe(IReadOnlyDictionary<string, long> counted, bool stillChanged)
    {
        return string.Join("; ", counted.OrderBy(pair => pair.Key, Names).Select(pair => $"{pair.Value:N0} {NameOf(pair.Key)}{(stillChanged ? EffectOf(pair.Key) : string.Empty)}"));
    }

    private static string EffectOf(string kind)
    {
        return kind switch
        {
            CleanupSchemaChangeKind.KeyDropped => ", so nothing checks their references",
            CleanupSchemaChangeKind.CascadeSuspended => ", so deleting a record leaves the rows it should have taken with it",
            _ => string.Empty
        };
    }

    private static string NameOf(string kind)
    {
        return kind switch
        {
            CleanupSchemaChangeKind.KeyDropped => "foreign key(s) were dropped",
            CleanupSchemaChangeKind.CascadeSuspended => "foreign key(s) were switched off",
            CleanupSchemaChangeKind.TriggerHeld => "delete trigger(s) were held",
            CleanupSchemaChangeKind.IndexHeld => "index(es) were switched off",
            CleanupSchemaChangeKind.IndexRestored => "disabled index(es) were rebuilt",
            CleanupSchemaChangeKind.IndexUnfiltered => "index(es) were rebuilt without their condition",
            _ => $"change(s) of the kind {kind}"
        };
    }

    public async Task DropKeyAsync(ICleanupDbSession session, Guid runId, CleanupIncomingKey key, CancellationToken cancellationToken)
    {
        if (!key.MayDrop)
        {
            throw new InvalidOperationException($"{key.Name}: ALTER permission on {key.ChildTable} is required to drop and restore this foreign key");
        }
        await _journal.RecordSchemaChangeAsync(session, runId, key.ChildTable + "." + key.Name, CleanupSchemaChangeKind.KeyDropped, key.RestoreScript, cancellationToken);
        await _schema.RunSchemaScriptAsync(session, key.DropScript, cancellationToken);
    }

    public async Task HoldTriggersAsync(ICleanupDbSession session, Guid runId, string table, IReadOnlyCollection<string> triggers, CancellationToken cancellationToken)
    {
        if (triggers.Count == 0)
        {
            return;
        }

        foreach (string name in await _schema.ReadEnabledTriggersAsync(session, table, triggers, cancellationToken))
        {
            await _journal.RecordSchemaChangeAsync(session, runId, table + "." + name, CleanupSchemaChangeKind.TriggerHeld, _schema.ResumeTriggerScript(table, name), cancellationToken);
            await _schema.SuspendTriggersAsync(session, null, table, [name], cancellationToken);
        }
    }

    public async Task ReleaseTriggersAsync(ICleanupDbSession session, Guid runId, string table, IReadOnlyCollection<string> triggers, CancellationToken cancellationToken)
    {
        if (triggers.Count == 0)
        {
            return;
        }

        await RevertAsync(session, runId, CleanupSchemaChangeKind.TriggerHeld, triggers.Select(name => table + "." + name), cancellationToken);
    }

    private async Task RevertAsync(ICleanupDbSession session, Guid runId, string kind, IEnumerable<string> objects, CancellationToken cancellationToken)
    {
        var wanted = objects.ToHashSet(Names);
        foreach (var change in await _journal.ReadPendingSchemaChangesAsync(session, runId, cancellationToken))
        {
            if (change.ChangeKind == kind && wanted.Contains(change.ObjectName))
            {
                await _schema.RunSchemaScriptAsync(session, change.RevertScript, cancellationToken);
                await _journal.MarkSchemaChangeRevertedAsync(session, change.Id, cancellationToken);
            }
        }
    }

    public async Task<string?> DropFiltersReachedByTriggersAsync(ICleanupDbSession session, Guid runId, string table, CancellationToken cancellationToken)
    {
        var dropped = new List<string>();
        foreach (var index in await _schema.ReadFilteredIndexesReachedByTriggersAsync(session, table, cancellationToken))
        {
            if (await UnfilterIndexAsync(session, runId, index.Table, index.Index, index.Filter, cancellationToken))
            {
                dropped.Add(index.Table + "." + index.Index);
            }
        }

        return dropped.Count == 0 ? null : string.Join(", ", dropped);
    }

    private async Task<bool> UnfilterIndexAsync(ICleanupDbSession session, Guid runId, string table, string index, string filter, CancellationToken cancellationToken)
    {
        var scripts = await _schema.BuildIndexFilterScriptsAsync(session, table, index, filter, cancellationToken);
        if (scripts is null)
        {
            return false;
        }

        await _journal.RecordSchemaChangeAsync(session, runId, table + "." + index, CleanupSchemaChangeKind.IndexUnfiltered, scripts.WithFilter, cancellationToken);
        await _schema.RunSchemaScriptAsync(session, scripts.WithoutFilter, cancellationToken);
        return true;
    }

    public async Task SuspendHeavyCascadesAsync(
        ICleanupDbSession session,
        SchemaIntrospectionResult introspection,
        Guid runId,
        CleanupPlan plan,
        IReadOnlySet<int> alreadyDone,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var covered = new HashSet<string>(Names);
        foreach (var step in plan.Steps)
        {
            if (step.Column is null)
            {
                continue;
            }

            if (step.Action == CleanupAction.ReverseGarbageCollect)
            {
                if (step.ParentTable is not null)
                {
                    covered.Add(step.ParentTable + "." + step.Column);
                }

                continue;
            }

            covered.Add(step.Table + "." + step.Column);
        }

        var targets = plan.Steps
            .Where(step => !alreadyDone.Contains(step.Order)
                && step.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows or CleanupAction.DeleteOrphans or CleanupAction.ReverseGarbageCollect)
            .Select(step => step.Table)
            .ToHashSet(Names);
        var suspendable = new List<CleanupForeignKeyInfo>();
        var uncovered = new List<string>();
        foreach (string target in targets)
        {
            var cascades = introspection.ForeignKeys
                .Where(key => Names.Equals(key.ReferencedTable, target)
                    && !key.IsSelfReference
                    && !key.IsDisabled
                    && (Names.Equals(key.DeleteAction, "CASCADE") || Names.Equals(key.DeleteAction, "NO_ACTION")))
                .ToList();
            if (cascades.Count < HeavyCascadeThreshold)
            {
                continue;
            }

            foreach (var key in cascades)
            {
                if (covered.Contains(key.ParentTable + "." + key.ParentColumn))
                {
                    suspendable.Add(key);
                }
                else
                {
                    uncovered.Add(key.ParentTable + "." + key.ParentColumn);
                }
            }
        }

        if (suspendable.Count == 0)
        {
            return;
        }

        var watch = Stopwatch.StartNew();
        int suspended = 0;
        var failures = new List<string>();
        foreach (var key in suspendable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _journal.SetPhaseAsync(session, runId, $"suspending cascade {suspended + failures.Count + 1} of {suspendable.Count}", cancellationToken);
            try
            {
                await _journal.RecordSchemaChangeAsync(
                    session,
                    runId,
                    key.ParentTable + "." + key.Name,
                    CleanupSchemaChangeKind.CascadeSuspended,
                    _schema.ResumeForeignKeyScript(key.ParentTable, key.Name, !key.IsNotTrusted),
                    cancellationToken);
                await _schema.SuspendForeignKeyAsync(session, key.ParentTable, key.Name, cancellationToken);
                suspended++;
            }
            catch (Exception ex) when (IsFromDatabase(ex, cancellationToken))
            {
                failures.Add($"{key.ParentTable}.{key.Name}: {ex.Message}");
            }
        }

        await _journal.SetPhaseAsync(session, runId, string.Empty, cancellationToken);
        notes.Add($"the cleanup suspended {suspended} referential key(s) whose rows the plan clears with its own steps, in {watch.Elapsed.TotalMinutes:F1} minute(s). Left in place, the server either expands each of them into the delete of the parent row or reads the child table to prove nothing points at it, which turns one statement into a plan over hundreds of tables. They are switched back on when this run finishes or is closed, each to the trusted state it was found in");
        if (uncovered.Count > 0)
        {
            notes.Add($"{uncovered.Count} referential key(s) stay in place because no step of this plan clears them, so the server keeps honouring them: " + string.Join("; ", uncovered.Take(5)));
        }

        if (failures.Count > 0)
        {
            notes.Add($"{failures.Count} referential key(s) could not be suspended and stay in place: " + string.Join("; ", failures.Take(5)));
        }
    }

    public async Task RestoreDisabledIndexesAsync(
        ICleanupDbSession session,
        Guid runId,
        CleanupPlan plan,
        IReadOnlySet<int> alreadyDone,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var wanted = BuildWantedIndexKeys(plan, alreadyDone);
        if (wanted.Count == 0)
        {
            return;
        }

        var candidates = new List<(string Table, string Index, long Rows)>();
        foreach (var disabled in await _schema.ReadDisabledIndexesAsync(session, cancellationToken))
        {
            if (wanted.TryGetValue((disabled.Table, disabled.Column), out long rows))
            {
                candidates.Add((disabled.Table, disabled.Index, rows));
            }
        }

        if (candidates.Count == 0)
        {
            return;
        }

        candidates.Sort((a, b) => b.Rows.CompareTo(a.Rows));
        var watch = Stopwatch.StartNew();
        int rebuilt = 0;
        var failures = new List<string>();
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _journal.SetPhaseAsync(
                session,
                runId,
                $"restoring disabled index {rebuilt + failures.Count + 1} of {candidates.Count}: {candidate.Table}.{candidate.Index}",
                cancellationToken);
            try
            {
                await _journal.RecordSchemaChangeAsync(
                    session,
                    runId,
                    candidate.Table + "." + candidate.Index,
                    CleanupSchemaChangeKind.IndexRestored,
                    _schema.DisableIndexScript(candidate.Table, candidate.Index),
                    cancellationToken);
                await _schema.EnableIndexAsync(session, candidate.Table, candidate.Index, cancellationToken);
                rebuilt++;
            }
            catch (Exception ex) when (IsFromDatabase(ex, cancellationToken))
            {
                failures.Add($"{candidate.Table}.{candidate.Index}: {ex.Message}");
            }
        }

        await _journal.SetPhaseAsync(session, runId, string.Empty, cancellationToken);

        notes.Add($"the cleanup rebuilt {rebuilt} disabled index(es) that the remaining steps search by, in {watch.Elapsed.TotalMinutes:F1} minute(s). A step that filters by a column whose index is disabled scans the whole table instead of seeking");
        if (failures.Count > 0)
        {
            notes.Add($"{failures.Count} disabled index(es) could not be rebuilt and stay disabled, so their steps still scan: " + string.Join("; ", failures.Take(5)));
        }
    }

    public async Task RebuildEmptyFilteredIndexesAsync(
        ICleanupDbSession session,
        Guid runId,
        CleanupPlan plan,
        IReadOnlySet<int> alreadyDone,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var wanted = BuildWantedIndexKeys(plan, alreadyDone);
        if (wanted.Count == 0)
        {
            return;
        }

        var notNullColumns = new HashSet<(string Table, string Column)>(IndexKeyComparer.Instance);
        foreach (var column in await _schema.ReadNotNullColumnsOfFilteredTablesAsync(session, cancellationToken))
        {
            notNullColumns.Add((column.Table, column.Column));
        }

        var candidates = new List<(string Table, string Index, string Filter, long Rows)>();
        foreach (var filtered in await _schema.ReadFilteredIndexesAsync(session, cancellationToken))
        {
            if (filtered.Filter.Length == 0 || !IsUnsatisfiableFilter(filtered.Filter, notNullColumns, filtered.Table))
            {
                continue;
            }

            if (wanted.TryGetValue((filtered.Table, filtered.Column), out long rows))
            {
                candidates.Add((filtered.Table, filtered.Index, filtered.Filter, rows));
            }
        }

        if (candidates.Count == 0)
        {
            return;
        }

        candidates.Sort((a, b) => b.Rows.CompareTo(a.Rows));
        var watch = Stopwatch.StartNew();
        int rebuilt = 0;
        var failures = new List<string>();
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _journal.SetPhaseAsync(
                session,
                runId,
                $"rebuilding index {rebuilt + failures.Count + 1} of {candidates.Count} without its unsatisfiable filter: {candidate.Table}.{candidate.Index}",
                cancellationToken);
            try
            {
                if (await UnfilterIndexAsync(session, runId, candidate.Table, candidate.Index, candidate.Filter, cancellationToken))
                {
                    rebuilt++;
                }
                else
                {
                    failures.Add($"{candidate.Table}.{candidate.Index}: its definition could not be read");
                }
            }
            catch (Exception ex) when (IsFromDatabase(ex, cancellationToken))
            {
                failures.Add($"{candidate.Table}.{candidate.Index}: {ex.Message}");
            }
        }

        await _journal.SetPhaseAsync(session, runId, string.Empty, cancellationToken);

        notes.Add($"the cleanup rebuilt {rebuilt} index(es) without a filter that no row can satisfy, in {watch.Elapsed.TotalMinutes:F1} minute(s). Such an index counts as enabled and holds nothing, so a step searching by its column reads the whole table");
        if (failures.Count > 0)
        {
            notes.Add($"{failures.Count} index(es) keep their unsatisfiable filter and hold nothing, so their steps still scan: " + string.Join("; ", failures.Take(5)));
        }
    }

    private bool IsFromDatabase(Exception error, CancellationToken cancellationToken)
    {
        return !cancellationToken.IsCancellationRequested && _errors.Classify(error) != CleanupDbFailure.NotFromDatabase;
    }

    private static bool IsUnsatisfiableFilter(
        string filter,
        HashSet<(string Table, string Column)> notNullColumns,
        string table)
    {
        if (filter.Contains(" OR ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var nulls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(filter, @"\[([^\]]+)\]\s+IS\s+NULL", RegexOptions.IgnoreCase))
        {
            nulls.Add(match.Groups[1].Value);
        }
        if (nulls.Count == 0)
        {
            return false;
        }

        foreach (string column in nulls)
        {
            if (notNullColumns.Contains((table, column)))
            {
                return true;
            }
        }

        foreach (Match match in Regex.Matches(filter, @"\[([^\]]+)\]\s*=", RegexOptions.IgnoreCase))
        {
            if (nulls.Contains(match.Groups[1].Value))
            {
                return true;
            }
        }
        return false;
    }

    private static Dictionary<(string Table, string Column), long> BuildWantedIndexKeys(
        CleanupPlan plan,
        IReadOnlySet<int> alreadyDone)
    {
        var wanted = new Dictionary<(string Table, string Column), long>(IndexKeyComparer.Instance);
        foreach (var step in plan.Steps)
        {
            if (alreadyDone.Contains(step.Order) || string.IsNullOrEmpty(step.Column))
            {
                continue;
            }
            wanted[(step.Table, step.Column!)] = step.TableRows;
        }
        return wanted;
    }

    private sealed class IndexKeyComparer : IEqualityComparer<(string Table, string Column)>
    {
        internal static readonly IndexKeyComparer Instance = new();

        public bool Equals((string Table, string Column) x, (string Table, string Column) y)
        {
            return string.Equals(x.Table, y.Table, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Column, y.Column, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode((string Table, string Column) value)
        {
            return HashCode.Combine(
                value.Table.ToUpperInvariant(),
                value.Column.ToUpperInvariant());
        }
    }
}
