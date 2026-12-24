using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class CleanupSurvivors
{
    private const string ProtectionFinished = "*";
    private const int ConditionIdLimit = 100;

    private readonly ICleanupJournalRepository _journal;
    private readonly ICleanupSchemaRepository _schema;
    private readonly ICleanupWorkingSetRepository _sets;
    private readonly ICleanupDataRepository _data;

    public CleanupSurvivors(ICleanupJournalRepository journal, ICleanupSchemaRepository schema, ICleanupWorkingSetRepository sets, ICleanupDataRepository data)
    {
        _journal = journal;
        _schema = schema;
        _sets = sets;
        _data = data;
    }

    public async Task<CleanupSurvivorsResult> ResolveAsync(
        ICleanupDbSession session,
        Guid runId,
        CleanupPlan plan,
        CleanupProfile profile,
        SchemaIntrospectionResult introspection,
        bool nothingDeletedYet,
        CancellationToken cancellationToken)
    {
        var notes = new List<string>();
        var present = new HashSet<string>(await _schema.ReadObjectNamesAsync(session, cancellationToken), StringComparer.OrdinalIgnoreCase);
        var staged = new Dictionary<string, List<CleanupPlanStep>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in CleanupExecutor.DeleteTablesOf(plan))
        {
            if (!present.Contains(group.Key))
            {
                notes.Add($"{group.Key}: the table disappeared between planning and execution, its steps are skipped");
                continue;
            }

            if (group.Any(step => step.UsesStaging))
            {
                staged[group.Key] = group.OrderBy(step => step.Order).ToList();
            }
        }

        var dataLinks = CleanupExecutor.DataLinksOf(plan).Where(link => present.Contains(link.Table) && present.Contains(link.ParentTable)).ToList();
        var withoutId = plan.Steps.Where(step => DecidesWhatGoes(step.Action) && !step.UsesStaging).Select(step => step.Table).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outgoing = dataLinks
            .Where(link => !withoutId.Contains(link.Table) && !withoutId.Contains(link.ParentTable))
            .GroupBy(link => link.ParentTable, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(links => links.Key, links => links.ToList(), StringComparer.OrdinalIgnoreCase);
        Guid? ownCompany = present.Contains(CleanupExecutor.AccountTable)
            ? await _data.ReadOwnCompanyAccountAsync(session, CleanupExecutor.KeptRowIds(profile, CleanupExecutor.AccountTable), cancellationToken)
            : null;

        var finished = await _journal.ReadTableStaysAsync(session, runId, cancellationToken);
        var protection = await _journal.ReadMaterializedTablesAsync(session, runId, CleanupExecutor.KeepStage, cancellationToken);
        if (protection.Contains(ProtectionFinished))
        {
            notes.Add($"the preparation carries on: what stays in {finished.Count:N0} table(s) was already decided before the stop and is not read again");
        }
        else
        {
            await _sets.ReleaseSetAsync(session, CleanupSetKind.Stay, string.Empty, cancellationToken);
            await ProtectAsync(session, runId, plan, NamingLinksOf(plan, profile, introspection, ownCompany), CleanupPlanner.GuardsOf(introspection), staged, dataLinks, outgoing, FiltersThatHold(plan, profile, introspection, staged, outgoing), profile, notes, cancellationToken);
            await _journal.MarkTableMaterializedAsync(session, runId, CleanupExecutor.KeepStage, ProtectionFinished, cancellationToken);
        }

        var holding = new HashSet<string>(await _sets.ReadNonEmptySetsAsync(session, CleanupSetKind.Keep, cancellationToken), StringComparer.OrdinalIgnoreCase);
        var holdingWithoutData = new HashSet<string>(await _sets.ReadNonEmptySetsAsync(session, CleanupSetKind.KeepWithoutData, cancellationToken), StringComparer.OrdinalIgnoreCase);
        var searchable = (await _schema.ReadLinksToSearchAsync(session, cancellationToken)).Select(link => NameOf(link.Table, link.Column, link.ParentTable)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int searchedFromParents = 0;
        var tables = new Dictionary<string, TableRules>(StringComparer.OrdinalIgnoreCase);
        var nullable = CleanupPlanner.NullableColumns(introspection);
        var keptTables = (plan.KeptTables ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        withoutId.UnionWith(introspection.Tables.Where(table => table.IdMayBeEmpty).Select(table => table.Name));
        var holdingLinks = dataLinks
            .Where(link => withoutId.Contains(link.Table) && holding.Contains(CleanupExecutor.KeepPrefix + link.ParentTable))
            .ToLookup(link => link.Table, StringComparer.OrdinalIgnoreCase);
        var neededToTheEnd = holdingLinks.SelectMany(links => links).Select(link => link.ParentTable).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fedByLinks = dataLinks.Select(link => link.Table).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unique = introspection.Tables
            .Where(table => table.HasUniqueId)
            .Select(table => table.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var named = NamingLinksOf(plan, profile, introspection, ownCompany).Select(link => link.ParentTable).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in plan.Steps
            .Where(step => DecidesWhatGoes(step.Action) && present.Contains(step.Table) && (step.ParentTable is null || present.Contains(step.ParentTable)))
            .GroupBy(step => step.Table, StringComparer.OrdinalIgnoreCase))
        {
            tables[group.Key] = new TableRules(
                group.Key,
                group.OrderBy(step => step.Order).ToList(),
                profile,
                introspection,
                ownCompany,
                unique.Contains(group.Key),
                holding.Contains(CleanupExecutor.KeepPrefix + group.Key),
                holdingWithoutData.Contains(CleanupExecutor.KeepWithoutDataPrefix + group.Key),
                nullable,
                keptTables.Contains(group.Key),
                holdingLinks[group.Key].ToList(),
                fedByLinks.Contains(group.Key),
                named.Contains(group.Key));
        }

        var stays = finished.ToDictionary(stay => stay.Table, StringComparer.OrdinalIgnoreCase);
        CleanupRefusal? refusal = null;
        foreach (var group in ParentsFirst(tables))
        {
            var open = group.Where(table => !stays.ContainsKey(table)).ToList();
            if (open.Count == 0)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await _journal.SetPhaseAsync(session, runId, $"deciding what stays: {stays.Count:N0} of {tables.Count:N0} table(s) done, now {open[0]}", cancellationToken);
            searchedFromParents += await SettleAsync(session, tables, open, stays, searchable, cancellationToken);
            foreach (string table in open)
            {
                stays[table] = tables[table].WithRowsWithoutAnId(stays);
                stays[table] = await CountAsync(session, stays[table], unique.Contains(table), cancellationToken) with { HoldsKeptRows = tables[table].HoldsKeptRows };
            }

            foreach (string table in open)
            {
                refusal = await WhyRefusedAsync(session, tables[table], stays, ownCompany, cancellationToken);
                if (refusal is not null)
                {
                    break;
                }
            }

            if (refusal is not null)
            {
                notes.Add(refusal.Reason);
                break;
            }

            foreach (string table in open)
            {
                await _journal.MarkTableStayAsync(session, runId, stays[table], cancellationToken);
                if (!neededToTheEnd.Contains(table))
                {
                    await _sets.DropSetAsync(session, CleanupSetKind.Keep, table, cancellationToken);
                }

                await _sets.DropSetAsync(session, CleanupSetKind.KeepWithoutData, table, cancellationToken);
            }
        }

        if (refusal is null)
        {
            if (neededToTheEnd.Count == 0)
            {
                await _sets.ReleaseSetAsync(session, CleanupSetKind.Keep, string.Empty, cancellationToken);
            }

            await _sets.ReleaseSetAsync(session, CleanupSetKind.KeepWithoutData, string.Empty, cancellationToken);
            refusal = nothingDeletedYet ? await KeyThatBlocksAsync(session, plan, introspection, present, stays, cancellationToken) : null;
            if (refusal is not null)
            {
                notes.Add(refusal.Reason);
            }
        }

        if (searchedFromParents > 0)
        {
            notes.Add($"{searchedFromParents:N0} table(s) were searched for the rows that stay from the records that stay, so they were not read whole for it");
        }

        var size = await _sets.MeasureStaySetsAsync(session, cancellationToken);
        notes.Add(Describe(stays.Values, size));
        return new CleanupSurvivorsResult(stays, size.Rows, notes, refusal);
    }

    private async Task<CleanupRefusal?> KeyThatBlocksAsync(
        ICleanupDbSession session,
        CleanupPlan plan,
        SchemaIntrospectionResult introspection,
        IReadOnlySet<string> present,
        IReadOnlyDictionary<string, CleanupTableStay> stays,
        CancellationToken cancellationToken)
    {
        var covered = CleanupCoveredKeys.Of(plan.Steps);
        var composite = introspection.ForeignKeys
            .GroupBy(fk => fk.ParentTable + "|" + fk.Name, StringComparer.OrdinalIgnoreCase)
            .Where(columns => columns.Count() > 1)
            .Select(columns => columns.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var blocking = new List<string>();
        foreach (var key in introspection.ForeignKeys
            .Where(fk => !fk.IsDisabled
                && string.Equals(fk.DeleteAction, "NO_ACTION", StringComparison.OrdinalIgnoreCase)
                && string.Equals(fk.ReferencedColumn, "Id", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(fk.ParentTable, fk.ReferencedTable, StringComparison.OrdinalIgnoreCase)
                && !composite.Contains(fk.ParentTable + "|" + fk.Name)
                && present.Contains(fk.ParentTable)
                && !covered.Contains(CleanupCoveredKeys.Key(fk.ParentTable, fk.ParentColumn, fk.ReferencedTable)))
            .DistinctBy(fk => (fk.ParentTable.ToUpperInvariant(), fk.ParentColumn.ToUpperInvariant(), fk.ReferencedTable.ToUpperInvariant())))
        {
            if (!stays.TryGetValue(key.ReferencedTable, out var parent) || parent.Kind == CleanupStayKind.EverythingStays)
            {
                continue;
            }

            long holding = await _data.CountStayingRowsPointingAtGoingRowsAsync(session, key.ParentTable, stays.GetValueOrDefault(key.ParentTable), key.ParentColumn, parent, cancellationToken);
            if (holding > 0)
            {
                blocking.Add($"{key.ParentTable}.{key.ParentColumn} -> {key.ReferencedTable}: {holding:N0} row(s)");
            }
        }

        return blocking.Count == 0
            ? null
            : new CleanupRefusal(CleanupRunStatus.KeyBlocksDelete,
                $"nothing was deleted: enabled foreign keys that no step of the plan covers are held by rows that stay and point at records this run deletes, so the server would refuse those deletes halfway through the run: {string.Join("; ", blocking)}. Keep the records these rows point at, or mark the tables these rows are in to be cleaned so their rows go with those records, then build the plan again");
    }

    private async Task ProtectAsync(
        ICleanupDbSession session,
        Guid runId,
        CleanupPlan plan,
        IReadOnlyList<CleanupDataLink> namingLinks,
        IReadOnlyDictionary<string, string> guards,
        Dictionary<string, List<CleanupPlanStep>> staged,
        List<CleanupDataLink> dataLinks,
        Dictionary<string, List<CleanupDataLink>> outgoing,
        Dictionary<string, CleanupRowFilter> filters,
        CleanupProfile profile,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        await _sets.ReleaseSetAsync(session, CleanupSetKind.Keep, string.Empty, cancellationToken);
        await _sets.ReleaseSetAsync(session, CleanupSetKind.KeepFrontier, string.Empty, cancellationToken);
        await _sets.ReleaseSetAsync(session, CleanupSetKind.KeepPending, string.Empty, cancellationToken);
        await _sets.ReleaseSetAsync(session, CleanupSetKind.KeepWithoutData, string.Empty, cancellationToken);
        var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        var queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;

        void TakeIn(string table, long rows)
        {
            if (!outgoing.ContainsKey(table))
            {
                total += staged.ContainsKey(table) ? rows : 0;
            }
            else if (rows > 0 && queued.Add(table))
            {
                queue.Enqueue(table);
            }
        }

        foreach (string table in staged.Keys.Union(outgoing.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var ids = CleanupExecutor.KeptWithDataIds(profile, table);
            if (ids.Count == 0)
            {
                continue;
            }

            await CreateKeepSetsAsync(session, table, outgoing, created, cancellationToken);
            TakeIn(table, await _sets.SeedKeptRowsAsync(session, table, ids, WhereKeptRowsGo(table, outgoing), cancellationToken));
        }

        foreach (var (table, rows) in await HoldBackAsync(session, runId, filters, outgoing, profile, false, created, notes, cancellationToken))
        {
            TakeIn(table, rows);
        }

        int walked = 0;
        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string table = queue.Dequeue();
            queued.Remove(table);
            walked++;
            await _journal.SetPhaseAsync(session, runId, $"protecting kept records: {walked:N0} table(s) done, {queue.Count:N0} queued, now {table} ({total:N0} row(s) held)", cancellationToken);
            long promoted = await _sets.PromoteAsync(session, table, CleanupSetKind.Keep, CleanupSetKind.KeepFrontier, CleanupSetKind.KeepPending, cancellationToken);
            total += staged.ContainsKey(table) ? promoted : 0;
            if (promoted == 0)
            {
                continue;
            }

            foreach (var link in outgoing[table])
            {
                await CreateKeepSetsAsync(session, link.Table, outgoing, created, cancellationToken);
                TakeIn(link.Table, await _sets.PushKeptEdgeAsync(session, link.Table, link.Column, link.ParentTable, link.FilterColumn, link.FilterValue, WhereKeptRowsGo(link.Table, outgoing), cancellationToken));
            }
        }

        if (total > 0)
        {
            notes.Add($"{total:N0} row(s) are held back because they belong to a record kept with its data: they stay and their links to deleted records are released");
        }

        await HoldBackAsync(session, runId, filters, outgoing, profile, true, created, notes, cancellationToken);
        await KeepNamedRecordsAsync(session, plan, namingLinks, guards, dataLinks, outgoing, filters, profile, created, notes, cancellationToken);
        await _sets.ReleaseSetAsync(session, CleanupSetKind.KeepFrontier, string.Empty, cancellationToken);
        await _sets.ReleaseSetAsync(session, CleanupSetKind.KeepPending, string.Empty, cancellationToken);
    }

    private static IReadOnlyList<CleanupDataLink> NamingLinksOf(CleanupPlan plan, CleanupProfile profile, SchemaIntrospectionResult introspection, Guid? ownCompany)
    {
        if (plan.NamingLinks is not null)
        {
            return plan.NamingLinks;
        }

        var nullable = CleanupPlanner.NullableColumns(introspection);
        var guards = CleanupPlanner.GuardsOf(introspection);
        return CleanupExecutor.DataLinksOf(plan)
            .Where(link => guards.ContainsKey(link.Table + "." + link.Column)
                || (!nullable.Contains(link.Table + "." + link.Column) && CleanupExecutor.ReplacementFor(profile, link.ParentTable, ownCompany) is null))
            .Where(link => !(CleanupClassifier.HoldsRights(link.Table) && CleanupClassifier.NamesTheRecord(link.Column)))
            .ToList();
    }

    private async Task KeepNamedRecordsAsync(
        ICleanupDbSession session,
        CleanupPlan plan,
        IReadOnlyList<CleanupDataLink> namingLinks,
        IReadOnlyDictionary<string, string> guards,
        List<CleanupDataLink> dataLinks,
        Dictionary<string, List<CleanupDataLink>> outgoing,
        Dictionary<string, CleanupRowFilter> filters,
        CleanupProfile profile,
        HashSet<string> created,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var links = namingLinks.ToLookup(link => link.Table, StringComparer.OrdinalIgnoreCase);
        var withoutId = plan.Steps.Where(step => !step.UsesStaging).Select(step => step.Table).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var counted = namingLinks.ToDictionary(link => link, _ => 0L);
        var queue = new Queue<string>(links.Select(group => group.Key));
        while (queue.Count > 0)
        {
            string table = queue.Dequeue();
            bool everyRow = plan.KeptTables?.Contains(table, StringComparer.OrdinalIgnoreCase) == true;
            bool hasId = !withoutId.Contains(table);
            var holding = dataLinks.Where(data => string.Equals(data.Table, table, StringComparison.OrdinalIgnoreCase) && created.Contains(data.ParentTable)).ToList();
            foreach (var link in links[table])
            {
                await CreateKeepSetsAsync(session, link.ParentTable, outgoing, created, cancellationToken);
                await CreateWithoutDataSetAsync(session, link.ParentTable, created, cancellationToken);
                var marked = new CleanupStayRules(table, hasId, false, hasId && created.Contains(table), [], [], [], [], [],
                    hasId ? CleanupExecutor.KeepScopeOf(profile, table).ProtectedIds.ToList() : [], hasId ? DropDataIdsOf(profile, table) : [],
                    null, filters.GetValueOrDefault(table), hasId && created.Contains(CleanupExecutor.KeepWithoutDataPrefix + table), holding);
                long named = await _sets.SeedNamedRecordsAsync(session, everyRow ? null : marked, link, cancellationToken);
                if (named == 0)
                {
                    continue;
                }

                counted[link] += named;
                if (links.Contains(link.ParentTable) && !queue.Contains(link.ParentTable, StringComparer.OrdinalIgnoreCase))
                {
                    queue.Enqueue(link.ParentTable);
                }
            }
        }

        notes.AddRange(counted.Where(pair => pair.Value > 0).Select(pair => $"{pair.Value:N0} record(s) of {pair.Key.ParentTable} stay because kept rows of {pair.Key.Table} point at them: {CleanupPlanner.WhyTheLinkStays(pair.Key, guards)}. They stay without their data"));
    }

    private async Task CreateWithoutDataSetAsync(ICleanupDbSession session, string table, HashSet<string> created, CancellationToken cancellationToken)
    {
        if (created.Add(CleanupExecutor.KeepWithoutDataPrefix + table))
        {
            await _sets.CreateSetAsync(session, CleanupSetKind.KeepWithoutData, table, cancellationToken);
        }
    }

    private static CleanupSetKind WhereKeptRowsGo(string table, Dictionary<string, List<CleanupDataLink>> outgoing)
    {
        return outgoing.ContainsKey(table) ? CleanupSetKind.KeepPending : CleanupSetKind.Keep;
    }

    private async Task<List<(string Table, long Rows)>> HoldBackAsync(
        ICleanupDbSession session,
        Guid runId,
        Dictionary<string, CleanupRowFilter> filters,
        Dictionary<string, List<CleanupDataLink>> outgoing,
        CleanupProfile profile,
        bool withoutData,
        HashSet<string> created,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var holding = new List<(string Table, long Rows)>();
        long byDate = 0;
        long asNewest = 0;
        foreach (var (table, filter) in filters)
        {
            var withoutDataByHand = DropDataIdsOf(profile, table);
            if (withoutData ? !filter.DropData && withoutDataByHand.Count == 0 : filter.DropData)
            {
                continue;
            }

            await _journal.SetPhaseAsync(session, runId, $"holding back rows by the row condition: {table}, {byDate + asNewest:N0} held so far", cancellationToken);
            await CreateKeepSetsAsync(session, table, outgoing, created, cancellationToken);
            var into = withoutData ? CleanupSetKind.KeepWithoutData : WhereKeptRowsGo(table, outgoing);
            if (withoutData)
            {
                await CreateWithoutDataSetAsync(session, table, created, cancellationToken);
            }

            IReadOnlyList<string> except = withoutData ? [] : withoutDataByHand;
            long dated = await _sets.SeedKeptRowsByDateAsync(session, table, filter, into, except, cancellationToken);
            long newest = await _sets.SeedKeptNewestRowsAsync(session, table, filter.KeepNewest ?? 0, into, except, cancellationToken);
            byDate += dated;
            asNewest += newest;
            holding.Add((table, dated + newest));
        }

        string data = withoutData ? "their linked data goes" : "their linked data stays with them";
        if (byDate > 0)
        {
            notes.Add($"{byDate:N0} row(s) are held back by the date condition of the run: rows the condition does not select, and rows with no CreatedOn value, stay; {data}");
        }

        if (asNewest > 0)
        {
            notes.Add($"{asNewest:N0} row(s) stay because the run was asked to keep the newest of their table, rows with no CreatedOn value included; {data}");
        }

        return holding;
    }

    private async Task CreateKeepSetsAsync(ICleanupDbSession session, string table, Dictionary<string, List<CleanupDataLink>> outgoing, HashSet<string> created, CancellationToken cancellationToken)
    {
        if (!created.Add(table))
        {
            return;
        }

        await _sets.CreateSetAsync(session, CleanupSetKind.Keep, table, cancellationToken);
        if (!outgoing.ContainsKey(table))
        {
            return;
        }

        await _sets.CreateSetAsync(session, CleanupSetKind.KeepFrontier, table, cancellationToken);
        await _sets.CreateSetAsync(session, CleanupSetKind.KeepPending, table, cancellationToken);
    }

    private async Task<int> SettleAsync(
        ICleanupDbSession session,
        Dictionary<string, TableRules> tables,
        List<string> group,
        Dictionary<string, CleanupTableStay> stays,
        IReadOnlySet<string> searchable,
        CancellationToken cancellationToken)
    {
        int searchedFromParents = 0;
        foreach (string table in group)
        {
            stays[table] = new CleanupTableStay(table, CleanupStayKind.EverythingStays);
        }

        var queue = new Queue<string>(group);
        var waiting = group.ToDictionary(table => table, _ => (HashSet<string>?)null, StringComparer.OrdinalIgnoreCase);
        var limited = new Queue<string>(group.Where(table => tables[table].Limit is not null));
        while (queue.Count + limited.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string table;
            bool lost;
            bool fromParents;
            if (queue.Count > 0)
            {
                table = queue.Dequeue();
                waiting.Remove(table, out var changedParents);
                (lost, fromParents) = await LoseRowsAsync(session, tables[table], changedParents, null, stays, searchable, cancellationToken);
            }
            else
            {
                table = limited.Dequeue();
                (lost, fromParents) = await LoseLimitedRowsAsync(session, tables[table], stays, searchable, cancellationToken);
            }

            searchedFromParents += fromParents ? 1 : 0;
            if (!lost)
            {
                continue;
            }

            foreach (string other in group.Where(other => tables[other].Limit is not null && !limited.Contains(other)))
            {
                limited.Enqueue(other);
            }

            foreach (string child in group.Where(child => tables[child].DependsOn.Contains(table)))
            {
                if (!waiting.TryGetValue(child, out var parents))
                {
                    waiting[child] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { table };
                    queue.Enqueue(child);
                }
                else
                {
                    parents?.Add(table);
                }
            }
        }

        return searchedFromParents;
    }

    private async Task<(bool Lost, bool FromParents)> LoseLimitedRowsAsync(
        ICleanupDbSession session,
        TableRules table,
        Dictionary<string, CleanupTableStay> stays,
        IReadOnlySet<string> searchable,
        CancellationToken cancellationToken)
    {
        if (table.Left == 0 || stays[table.Name].Kind is CleanupStayKind.NothingStays or CleanupStayKind.ByCondition)
        {
            return (false, false);
        }

        var border = await _sets.ReadSharedLimitBorderAsync(
            session,
            table.Build(stays, null, new CleanupLimitBorder(0, null)),
            table.Build(stays, null),
            stays[table.Name].Kind == CleanupStayKind.BySet,
            table.Left,
            table.OrderedByDate,
            cancellationToken);
        bool isReached = border.Taken >= table.Left;
        table.Left -= border.Taken;
        return await LoseRowsAsync(session, table, null, isReached ? border : new CleanupLimitBorder(border.Taken, null), stays, searchable, cancellationToken);
    }

    private async Task<(bool Lost, bool FromParents)> LoseRowsAsync(
        ICleanupDbSession session,
        TableRules table,
        HashSet<string>? changedParents,
        CleanupLimitBorder? share,
        Dictionary<string, CleanupTableStay> stays,
        IReadOnlySet<string> searchable,
        CancellationToken cancellationToken)
    {
        var current = stays[table.Name];
        if (current.Kind == CleanupStayKind.NothingStays)
        {
            return (false, false);
        }

        var rules = table.Build(stays, changedParents, share);
        if (rules.Selections.Count + rules.Orphans.Count + rules.Links.Count + rules.Owners.Count == 0)
        {
            return (false, false);
        }

        if (current.Kind == CleanupStayKind.BySet)
        {
            long changed = await _sets.NarrowStaySetAsync(session, rules, table.Hierarchy is not null, cancellationToken);
            return (changed + await KeepRowsAboveAsync(session, table, stays, cancellationToken) > 0, false);
        }

        if (TakesWholeTable(rules))
        {
            stays[table.Name] = current with { Kind = CleanupStayKind.NothingStays };
            return (true, false);
        }

        if (!await _sets.AnyRowIsMarkedAsync(session, rules, cancellationToken))
        {
            return (false, false);
        }

        if (table.IsDescribedByCondition)
        {
            var described = current with { Kind = CleanupStayKind.ByCondition, Condition = rules with { HasKeepSet = false, HasWithoutDataSet = false } };
            if (table.Hierarchy is null || !await _sets.StayingRowHangsOnAGoingOneAsync(session, described, table.Hierarchy, cancellationToken))
            {
                stays[table.Name] = described;
                return (true, false);
            }
        }

        var whole = table.Build(stays, null, share);
        var searchFrom = LinkToSearchFrom(whole, searchable);
        await _sets.FillStaySetAsync(session, whole, searchFrom, cancellationToken);
        stays[table.Name] = current with { Kind = CleanupStayKind.BySet };
        await KeepRowsAboveAsync(session, table, stays, cancellationToken);
        return (true, searchFrom is not null);
    }

    private static CleanupStayLink? LinkToSearchFrom(CleanupStayRules rules, IReadOnlySet<string> searchable)
    {
        return !rules.IdIsUnique || rules.RemovableUnitTypes is not null
            ? null
            : rules.Links
                .Where(link => link.FilterColumn is null
                    && link.Parent.Kind is CleanupStayKind.BySet or CleanupStayKind.NothingStays
                    && searchable.Contains(NameOf(rules.Table, link.Column, link.Parent.Table)))
                .MinBy(link => link.Parent.Kind == CleanupStayKind.NothingStays ? 0 : link.Parent.StayingRows ?? long.MaxValue);
    }

    private static string NameOf(string table, string column, string parentTable)
    {
        return $"{table}.{column}>{parentTable}";
    }

    private async Task<long> KeepRowsAboveAsync(ICleanupDbSession session, TableRules table, Dictionary<string, CleanupTableStay> stays, CancellationToken cancellationToken)
    {
        if (table.Hierarchy is null)
        {
            return 0;
        }

        var (changed, above) = await _sets.KeepRowsAboveStayingOnesAsync(session, table.Build(stays, null), table.Hierarchy, cancellationToken);
        stays[table.Name] = stays[table.Name] with { RowsAbove = above };
        return changed;
    }

    private static bool TakesWholeTable(CleanupStayRules rules)
    {
        return rules.Selections.Any(selection => selection.FilterColumn is null && selection.Border is null)
            && !rules.HasKeepSet
            && !rules.HasWithoutDataSet
            && rules.ProtectedIds.Count + rules.DropDataIds.Count == 0
            && rules.RemovableUnitTypes is null
            && rules.RowFilter is null
            && rules.HoldingLinks is not { Count: > 0 };
    }

    private async Task<CleanupTableStay> CountAsync(ICleanupDbSession session, CleanupTableStay stay, bool idIsUnique, CancellationToken cancellationToken)
    {
        if (stay.Kind == CleanupStayKind.EverythingStays)
        {
            return stay;
        }

        if (stay.Kind == CleanupStayKind.NothingStays)
        {
            return stay with { StayingRows = 0 };
        }

        long staying = stay is { Kind: CleanupStayKind.BySet, Condition: null } && idIsUnique
            ? await _sets.CountSetAsync(session, CleanupSetKind.Stay, stay.Table, cancellationToken)
            : 0;
        if (staying == 0)
        {
            staying = await _sets.CountStayingRowsAsync(session, stay, cancellationToken);
        }

        if (staying > 0)
        {
            return stay with { StayingRows = staying };
        }

        await _sets.DropSetAsync(session, CleanupSetKind.Stay, stay.Table, cancellationToken);
        return new CleanupTableStay(stay.Table, CleanupStayKind.NothingStays, 0);
    }

    private async Task<CleanupRefusal?> WhyRefusedAsync(
        ICleanupDbSession session,
        TableRules table,
        Dictionary<string, CleanupTableStay> stays,
        Guid? ownCompany,
        CancellationToken cancellationToken)
    {
        var stay = stays[table.Name];
        if (stay.Kind == CleanupStayKind.EverythingStays)
        {
            return null;
        }

        string? replacement = CleanupKeepProtection.ReplacementFor(table.Name, ownCompany);
        if (replacement is not null && await _sets.RecordGoesAsync(session, stay, replacement, cancellationToken))
        {
            return new CleanupRefusal(CleanupRunStatus.KeepConflict, CleanupExecutor.ReplacementGoesRefusal(table.Name, replacement));
        }

        if (table.RowFilter is null)
        {
            return null;
        }

        long kept = await _sets.CountSetAsync(session, CleanupSetKind.Keep, table.Name, cancellationToken)
            + await _sets.CountSetAsync(session, CleanupSetKind.KeepWithoutData, table.Name, cancellationToken);
        if (kept < CleanupExecutor.KeepShareRefusalFloor)
        {
            return null;
        }

        long marked = await _data.CountRowsAsync(session, table.Name, cancellationToken) - stay.StayingRows!.Value;
        return marked == 0 || kept < CleanupExecutor.KeepShareRefusalFactor * marked
            ? null
            : new CleanupRefusal(CleanupRunStatus.KeepConflict, CleanupExecutor.KeepShareRefusal(table.Name, kept, marked));
    }

    private static List<List<string>> ParentsFirst(Dictionary<string, TableRules> tables)
    {
        var groups = new List<List<string>>();
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var lowest = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string table)
        {
            index[table] = lowest[table] = index.Count;
            stack.Push(table);
            onStack.Add(table);
            foreach (string parent in tables[table].DependsOn.Where(tables.ContainsKey))
            {
                if (!index.ContainsKey(parent))
                {
                    Visit(parent);
                    lowest[table] = Math.Min(lowest[table], lowest[parent]);
                }
                else if (onStack.Contains(parent))
                {
                    lowest[table] = Math.Min(lowest[table], index[parent]);
                }
            }

            if (lowest[table] != index[table])
            {
                return;
            }

            var group = new List<string>();
            string member;
            do
            {
                member = stack.Pop();
                onStack.Remove(member);
                group.Add(member);
            }
            while (!string.Equals(member, table, StringComparison.OrdinalIgnoreCase));
            groups.Add(group);
        }

        foreach (string table in tables.Keys)
        {
            if (!index.ContainsKey(table))
            {
                Visit(table);
            }
        }

        return groups;
    }

    private static string Describe(IEnumerable<CleanupTableStay> stays, CleanupSetSize size)
    {
        var count = stays.GroupBy(stay => stay.Kind).ToDictionary(group => group.Key, group => group.Count());
        return $"what stays is decided before anything is deleted: {count.GetValueOrDefault(CleanupStayKind.NothingStays):N0} table(s) are emptied, {count.GetValueOrDefault(CleanupStayKind.EverythingStays):N0} keep every row, {count.GetValueOrDefault(CleanupStayKind.ByCondition):N0} keep the rows a condition names, {count.GetValueOrDefault(CleanupStayKind.BySet):N0} keep listed rows: {size.Rows:N0} row(s) are listed and take {size.SizeMb:N0} MB until the run ends";
    }

    internal static bool DecidesWhatGoes(CleanupAction action)
    {
        return action is CleanupAction.DeleteAllRows
            or CleanupAction.DeleteLinkedRows
            or CleanupAction.DeleteOrphans
            or CleanupAction.CollectOwnedRows
            or CleanupAction.CollectOwnedHolderRows
            or CleanupAction.ReverseGarbageCollect;
    }

    private static IReadOnlyList<string> DropDataIdsOf(CleanupProfile profile, string table)
    {
        return profile.KeepRecordDropDataIds.TryGetValue(table, out var dropped) ? dropped : [];
    }

    private static Dictionary<string, CleanupRowFilter> FiltersThatHold(
        CleanupPlan plan,
        CleanupProfile profile,
        SchemaIntrospectionResult introspection,
        Dictionary<string, List<CleanupPlanStep>> staged,
        Dictionary<string, List<CleanupDataLink>> outgoing)
    {
        var filters = staged
            .Select(pair => (Table: pair.Key, Filter: FilterOf(pair.Value)))
            .Where(entry => entry.Filter is not null)
            .ToDictionary(entry => entry.Table, entry => entry.Filter!, StringComparer.OrdinalIgnoreCase);
        if (plan.DataLinks is null)
        {
            return filters;
        }

        var dated = introspection.Tables.Where(table => table.HasCreatedOnColumn).Select(table => table.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string table in outgoing.Keys.Where(table => dated.Contains(table)
            && (!staged.ContainsKey(table) || plan.KeptTables?.Contains(table, StringComparer.OrdinalIgnoreCase) == true)))
        {
            if (profile.Overrides.TryGetValue(table, out var decision) && decision.RowFilter is { HoldsRowsBack: true, DropData: false } filter)
            {
                filters[table] = filter;
            }
        }

        return filters;
    }

    private static CleanupRowFilter? FilterOf(IEnumerable<CleanupPlanStep> steps)
    {
        return steps.Select(step => step.RowFilter).FirstOrDefault(filter => filter is { HoldsRowsBack: true });
    }

    private sealed class TableRules
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

        private readonly bool _hasId;
        private readonly bool _idIsUnique;
        private readonly bool _hasKeepSet;
        private readonly bool _hasWithoutDataSet;
        private readonly bool _isKept;
        private readonly bool _hasRowsWithoutId;
        private readonly IReadOnlyList<CleanupDataLink> _holdingLinks;
        private readonly CleanupKeepScope _scope;
        private readonly IReadOnlyList<string> _dropDataIds;
        private readonly List<CleanupStayOrphan> _orphans;
        private readonly List<CleanupStayLink> _links;
        private readonly List<CleanupColumnRef> _owners;
        private readonly List<CleanupColumnRef> _holders;

        public TableRules(
            string name,
            List<CleanupPlanStep> steps,
            CleanupProfile profile,
            SchemaIntrospectionResult introspection,
            Guid? ownCompany,
            bool idIsUnique,
            bool hasKeepSet,
            bool hasWithoutDataSet,
            HashSet<string> nullable,
            bool isKept,
            IReadOnlyList<CleanupDataLink> holdingLinks,
            bool isFedByLinks,
            bool isNamed)
        {
            Name = name;
            ReplacementFor = parent => CleanupExecutor.ReplacementFor(profile, parent, ownCompany);
            _isKept = isKept;
            _holdingLinks = holdingLinks;
            _hasRowsWithoutId = introspection.Tables.Any(table => table.IdMayBeEmpty && Names.Equals(table.Name, name));
            _hasId = steps[0].UsesStaging || introspection.Tables.Any(table => table.HasIdColumn && Names.Equals(table.Name, name));
            _idIsUnique = idIsUnique;
            _hasKeepSet = hasKeepSet;
            _hasWithoutDataSet = hasWithoutDataSet;
            _scope = _hasId ? CleanupExecutor.KeepScopeOf(profile, name) : new CleanupKeepScope([], null);
            _dropDataIds = _hasId ? DropDataIdsOf(profile, name) : [];
            bool isSystem = name.StartsWith("Sys", StringComparison.OrdinalIgnoreCase);
            RowFilter = FilterOf(steps);
            Hierarchy = steps.Select(step => step.SelfReferenceColumn).FirstOrDefault(column => column is not null);
            var limited = steps.FirstOrDefault(step => step.RowFilter is { HasLimit: true });
            Limit = limited?.RowFilter!.MaxRows;
            Left = Limit ?? 0;
            OrderedByDate = limited?.HasCreatedOnColumn ?? false;
            Selections = steps
                .Where(step => step.Action == CleanupAction.DeleteAllRows)
                .Select(step => new CleanupStaySelection(step.FilterColumn, step.FilterValue))
                .Distinct()
                .ToList();
            var linked = steps.Where(step => step.Column is not null && step.ParentTable is not null).ToList();
            _orphans = linked
                .Where(step => step.Action == CleanupAction.DeleteOrphans)
                .Select(step => new CleanupStayOrphan(step.Column!, step.ParentTable!, step.FilterColumn, step.FilterValue))
                .Distinct()
                .ToList();
            _links = linked
                .Where(step => step.Action is CleanupAction.DeleteLinkedRows or CleanupAction.CollectOwnedHolderRows)
                .DistinctBy(step => (step.Column!.ToUpperInvariant(), step.ParentTable!.ToUpperInvariant(), step.FilterColumn, step.FilterValue))
                .Select(step => new CleanupStayLink(
                    step.Column!,
                    new CleanupTableStay(step.ParentTable!, CleanupStayKind.EverythingStays),
                    step.FilterColumn,
                    step.FilterValue,
                    step.Action == CleanupAction.DeleteLinkedRows && !isKept && !isSystem,
                    !nullable.Contains(name + "." + step.Column) && ReplacementFor(step.ParentTable!) is null,
                    step is { Action: CleanupAction.DeleteLinkedRows, TableClass: CleanupTableClass.Platform } && CleanupClassifier.HoldsRights(name) && CleanupClassifier.NamesTheRecord(step.Column!),
                    step is { Action: CleanupAction.DeleteLinkedRows, RowFilter.HasLimit: true }))
                .ToList();
            _owners = linked
                .Where(step => step.Action is CleanupAction.CollectOwnedRows or CleanupAction.ReverseGarbageCollect)
                .Select(step => new CleanupColumnRef(step.ParentTable!, step.Column!))
                .Distinct()
                .ToList();
            _holders = steps.Any(step => step.Action == CleanupAction.ReverseGarbageCollect)
                ? introspection.ForeignKeys
                    .Where(key => !key.IsDisabled && Names.Equals(key.ReferencedTable, name))
                    .Select(key => new CleanupColumnRef(key.ParentTable, key.ParentColumn))
                    .Concat(_owners)
                    .DistinctBy(key => key.Table + "." + key.Column, Names)
                    .ToList()
                : _owners;
            DependsOn = _links.Select(link => link.Parent.Table)
                .Concat(_owners.Select(owner => owner.Table))
                .Concat(_holders.Select(holder => holder.Table).Where(holder => !Names.Equals(holder, name)))
                .ToHashSet(Names);
            IsDescribedByCondition = !_hasId
                || (_idIsUnique
                    && RowFilter is not { HasKeepNewest: true }
                    && _orphans.Count + _links.Count + _owners.Count + _holdingLinks.Count == 0
                    && !(_hasKeepSet && isFedByLinks)
                    && !(_hasWithoutDataSet && isNamed)
                    && _scope.ProtectedIds.Count + _dropDataIds.Count <= ConditionIdLimit);
        }

        public string Name { get; }

        public IReadOnlySet<string> DependsOn { get; }

        public CleanupRowFilter? RowFilter { get; }

        public string? Hierarchy { get; }

        public long? Limit { get; }

        public long Left { get; set; }

        public Func<string, string?> ReplacementFor { get; }

        public bool OrderedByDate { get; }

        public bool IsDescribedByCondition { get; }

        public bool HoldsKeptRows => _isKept || _holdingLinks.Count > 0 || _hasKeepSet || _hasWithoutDataSet || _scope.ProtectedIds.Count > 0 || _scope.AllowedAdminUnitTypes is not null;

        public IReadOnlyList<CleanupStaySelection> Selections { get; }

        public CleanupTableStay WithRowsWithoutAnId(Dictionary<string, CleanupTableStay> stays)
        {
            var stay = stays[Name];
            return !_hasRowsWithoutId || stay.Kind != CleanupStayKind.BySet
                ? stay
                : stay with
                {
                    Condition = Build(stays, null) with
                    {
                        HasId = false,
                        HasKeepSet = false,
                        HasWithoutDataSet = false,
                        ProtectedIds = [],
                        DropDataIds = []
                    }
                };
        }

        public CleanupStayRules Build(Dictionary<string, CleanupTableStay> stays, HashSet<string>? changedParents, CleanupLimitBorder? share = null)
        {
            CleanupTableStay StayOf(string table)
            {
                if (!stays.TryGetValue(table, out var stay))
                {
                    return new CleanupTableStay(table, CleanupStayKind.EverythingStays);
                }

                return stay.Kind == CleanupStayKind.BySet ? stay with { Condition = null } : stay;
            }

            var links = _links
                .Where(link => changedParents is null || changedParents.Contains(link.Parent.Table))
                .Select(link => link with { Parent = StayOf(link.Parent.Table), Limit = link.SharesTheLimit ? share : null })
                .Where(link => link.Parent.Kind != CleanupStayKind.EverythingStays)
                .ToList();
            var owners = _owners
                .Select(owner => new CleanupStayPointer(StayOf(owner.Table), owner.Column))
                .Where(owner => owner.Table.Kind != CleanupStayKind.EverythingStays)
                .ToList();
            var holders = owners.Count == 0
                ? []
                : _holders
                    .Select(holder => new CleanupStayPointer(StayOf(holder.Table), holder.Column))
                    .Where(holder => holder.Table.Kind != CleanupStayKind.NothingStays)
                    .ToList();
            return new CleanupStayRules(
                Name,
                _hasId,
                _idIsUnique,
                _hasKeepSet,
                SelectionsOf(changedParents, share),
                changedParents is null ? _orphans : [],
                links,
                owners,
                holders,
                _scope.ProtectedIds.ToList(),
                _dropDataIds,
                _scope.AllowedAdminUnitTypes?.ToList(),
                RowFilter,
                _hasWithoutDataSet,
                _holdingLinks);
        }

        private IReadOnlyList<CleanupStaySelection> SelectionsOf(HashSet<string>? changedParents, CleanupLimitBorder? share)
        {
            if (changedParents is not null || (Limit is not null && share is null))
            {
                return [];
            }

            return share is null ? Selections : Selections.Select(selection => selection with { Border = share.Border }).ToList();
        }
    }
}
