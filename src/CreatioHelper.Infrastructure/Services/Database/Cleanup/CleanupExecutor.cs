using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Methods;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class CleanupExecutor : ICleanupExecutor
{

    private const int DefaultBatchSize = 100000;

    private const int HeavyCascadeBatchSize = 500;
    private const int HeavyCascadeThreshold = 20;
    private const int OrphanPassLimit = 6;
    private const long KeepShareRefusalFactor = 1000;
    private const long KeepShareRefusalFloor = 50000;
    private const int OrphanProbeBatch = 25;
    private const string IndexRestoreChangeKind = "index-restored";
    private const string IndexUnfilterChangeKind = "index-unfiltered";
    private const string CascadeSuspendChangeKind = "cascade-suspended";
    private const string TriggerHoldChangeKind = "trigger-held";

    private const string IndexHoldChangeKind = "index-held";
    private static readonly string[] IndexChangeKinds = [IndexRestoreChangeKind, IndexUnfilterChangeKind];

    private static readonly string[] RevertableChangeKinds =
        [IndexRestoreChangeKind, IndexUnfilterChangeKind, CascadeSuspendChangeKind, TriggerHoldChangeKind];

    private const int HeartbeatSeconds = 30;

    private const int CancellingHeartbeatSeconds = 5;
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(10);

    private const int HeartbeatStaleSeconds = 180;
    private const int DefaultOrphanProbeLanes = 4;
    private const string AccountTable = "Account";
    private const string SupervisorUserId = CleanupKeepProtection.SupervisorUserId;
    private const string SupervisorContactId = CleanupKeepProtection.SupervisorContactId;
    private const string AccountUnitTypes = "4, 5, 7";
    private const string StagingPrefix = "_ch_del_";
    private const string ReverseStagingPrefix = "_ch_rgc_";
    private const string KeepPrefix = "_ch_keep_";

    private const string SurvivorPrefix = "_ch_srv_";
    private const string KeepStage = "keep";
    private const string DeleteStage = "delete";

    private static readonly JsonSerializerOptions ResumeJson = new();

    private readonly IAppSettingsManager? _appSettings;

    private readonly ICleanupJournalRepository _journal;
    private readonly ICleanupSchemaRepository _schema;
    private readonly ICleanupSessionFactory _sessions;
    private readonly ICleanupWorkingSetRepository _sets;
    private readonly ICleanupDataRepository _data;
    private readonly ICleanupDbErrors _errors;

    public CleanupExecutor(IAppSettingsManager? appSettings, ICleanupJournalRepository journal, ICleanupSchemaRepository schema, ICleanupSessionFactory sessions, ICleanupWorkingSetRepository sets, ICleanupDataRepository data, ICleanupDbErrors errors)
    {
        _appSettings = appSettings;
        _journal = journal;
        _schema = schema;
        _sessions = sessions;
        _sets = sets;
        _data = data;
        _errors = errors;
    }

    private int BatchSize
    {
        get
        {
            if (_appSettings is null)
            {
                return DefaultBatchSize;
            }

            int configured = _appSettings.Load().CleanupBatchSize;
            return configured < 100 ? 100 : configured;
        }
    }

    private int OrphanProbeLanes
    {
        get
        {
            if (_appSettings is null)
            {
                return DefaultOrphanProbeLanes;
            }
            int configured = _appSettings.Load().OrphanProbeLanes;
            return configured < 1 ? 1 : configured;
        }
    }

    private bool SuspendUpdateTriggers
    {
        get
        {
            if (_appSettings is null)
            {
                return false;
            }
            return _appSettings.Load().SuspendUpdateTriggersOnRepoint;
        }
    }

    private bool RestoreDisabledIndexes
    {
        get
        {
            if (_appSettings is null)
            {
                return false;
            }
            return _appSettings.Load().RestoreDisabledIndexes;
        }
    }

    private bool RebuildEmptyFilteredIndexes
    {
        get
        {
            if (_appSettings is null)
            {
                return false;
            }
            return _appSettings.Load().RebuildEmptyFilteredIndexes;
        }
    }

    public async Task<CleanupRunResult> ExecuteAsync(
        string connectionString,
        SchemaIntrospectionResult introspection,
        CleanupPlan plan,
        CleanupProfile profile,
        bool dryRun,
        bool removeJournal,
        bool resume,
        CancellationToken cancellationToken)
    {

        var notes = new List<string>();
        var stepResults = new List<CleanupStepResult>();
        var invariants = new List<CleanupInvariantResult>();
        var started = DateTimeOffset.Now;

        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);

        await using var ownership = await _schema.TakeRunLockAsync(session, LockWait, notes.Add, cancellationToken);
        if (!ownership.Held)
        {
            return new CleanupRunResult(Guid.Empty, session.Database, plan.ProfileName, dryRun, started, DateTimeOffset.Now,
                "database-busy", 0, 0, 0, 0, stepResults, invariants,
                new List<string> { "another cleanup owns this database right now: it holds the cleanup lock, so starting a second one could run the same steps twice or remove the tables this one needs. Wait for it to finish" });
        }

        await _journal.EnsureJournalAsync(session, cancellationToken);
        await _journal.EnsureResumeColumnsAsync(session, cancellationToken);
        await _journal.EnsureProgressColumnsAsync(session, cancellationToken);

        await RevertClosedRunIndexChangesAsync(session, notes, cancellationToken);

        var unfinished = await _journal.ReadUnfinishedRunAsync(session, cancellationToken);

        string liveFingerprint = await _schema.ReadFingerprintAsync(session, cancellationToken);
        if (!string.Equals(liveFingerprint, plan.SchemaFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return new CleanupRunResult(Guid.Empty, session.Database, plan.ProfileName, dryRun, started, DateTimeOffset.Now,
                "stale-plan", 0, 0, 0, 0, stepResults, invariants,
                new List<string> { "the schema changed after the plan was built: run the planner again" });
        }

        if (!string.IsNullOrWhiteSpace(plan.Database)
            && !string.Equals(plan.Database, session.Database, StringComparison.OrdinalIgnoreCase))
        {
            return new CleanupRunResult(Guid.Empty, session.Database, plan.ProfileName, dryRun, started, DateTimeOffset.Now,
                "other-database", 0, 0, 0, 0, stepResults, invariants,
                new List<string> { $"this plan was built for {plan.Database} and this connection opens {session.Database}: the decisions and the step list belong to the database they were built from, and two databases restored from one backup carry the same schema, so the fingerprint cannot tell them apart. Build the plan again for {session.Database}" });
        }

        var withoutTarget = TablesWithoutRepointTarget(plan, profile);
        if (withoutTarget.Count > 0)
        {
            return new CleanupRunResult(Guid.Empty, session.Database, plan.ProfileName, dryRun, started, DateTimeOffset.Now,
                "no-repoint-target", 0, 0, 0, 0, stepResults, invariants,
                new List<string> { "no kept record is marked as the target of the repoint for: " + string.Join(", ", withoutTarget) + ". References of surviving rows to deleted records of these tables would be emptied. Mark one kept record per table as the target, then build the plan again" });
        }

        if (unfinished is not null && await _journal.IsRunAliveAsync(session, unfinished.Value, cancellationToken))
        {
            return new CleanupRunResult(Guid.Empty, session.Database, plan.ProfileName, dryRun, started, DateTimeOffset.Now,
                "run-in-progress", 0, 0, 0, 0, stepResults, invariants,
                new List<string> { $"run {unfinished.Value} of this database is being executed right now by another cleanup: it reported itself alive less than {HeartbeatStaleSeconds / 60} minute(s) ago. Starting a second one would run the same steps twice. Wait for it, or cancel the run if you know the process behind it is gone" });
        }

        var probes = profile.CountOrphansAroundTheRun
            ? BuildOrphanProbes(introspection)
            : new List<CleanupOrphanProbe>();
        if (!profile.CountOrphansAroundTheRun)
        {
            notes.Add("the run does not count the rows left pointing at nothing, before or after: the owner turned that measurement off, so the report cannot say whether their number grew. Nothing else about the run changes");
        }

        int lanes = OrphanProbeLanes;
        Guid runId;
        CleanupSnapshot before;
        long materialized;
        var alreadyDone = new HashSet<int>();

        var carried = unfinished is null ? null : await _journal.ReadPlanOfRunAsync(session, unfinished.Value, cancellationToken);
        if (carried is not null && carried.Before.Fingerprint.Length == 0)
        {
            carried = null;
        }

        if (unfinished is not null
            && (carried is null
                || !string.Equals(carried.Fingerprint, liveFingerprint, StringComparison.OrdinalIgnoreCase)))
        {
            notes.Add($"run {unfinished.Value} cannot be continued: its journal holds no measurement of its own, no decisions of its own or a different schema, so it is closed and the cleanup starts a new one");
            await RevertIndexChangesAsync(session, unfinished.Value, notes, cancellationToken);
            await _journal.CloseRunAsync(session, unfinished.Value, "cancelled", cancellationToken);
            carried = null;
            unfinished = null;
        }

        runId = carried is not null ? unfinished!.Value : Guid.NewGuid();
        if (carried is null)
        {
            await _journal.InsertRunAsync(session, runId, plan, profile, dryRun, cancellationToken);
        }

        string? logRisk = await DescribeTransactionLogRiskAsync(session, cancellationToken);
        if (logRisk is not null)
        {
            notes.Add(logRisk);
            await _journal.AppendRunLogAsync(session, runId, new List<string> { logRisk }, cancellationToken);
        }

        int databaseSessionId = await _schema.ReadSessionIdAsync(session, cancellationToken);
        await using var heartbeat = new RunHeartbeat(_sessions, _journal, _schema, _errors, session.ConnectionString, runId, databaseSessionId);
        using var stopNotice = cancellationToken.Register(heartbeat.OnCancelling);

        if (carried is not null)
        {
            before = carried.Before;
            alreadyDone = carried.FinishedSteps;
            materialized = carried.Materialized;
            plan = carried.Plan;
            profile = carried.Profile;
            notes.Add(carried.MaterializationFinished
                ? $"the cleanup carries on from what the database records: the plan and the decisions are restored from the journal of run {runId}, {alreadyDone.Count} of {plan.Steps.Count} step(s) are already marked done, the working sets are reused as they are"
                : $"the cleanup carries on inside the preparation of run {runId}: the measurement and the step list are restored from the journal, the tables whose rows were already marked are not read again, and the rest of the preparation continues from there");
            await _journal.ResumeRunAsync(session, runId, cancellationToken);
        }
        else
        {
            await _journal.SetPhaseAsync(session, runId, "measuring the database before the run", cancellationToken);
            before = await SnapshotAsync(session, session.ConnectionString, probes, lanes, runId, "measuring the database before the run", cancellationToken);
            await _journal.SaveBeforeAsync(session, runId, before, cancellationToken);
            await _journal.SetPhaseAsync(session, runId, $"writing the step list: {plan.Steps.Count:N0} step(s)", cancellationToken);
            await _journal.InsertStepsAsync(session, runId, plan, cancellationToken);
            materialized = 0;
        }

        var staged = await StagedTablesAsync(session, DeleteTablesOf(plan), notes, cancellationToken);
        var outgoing = BuildOutgoing(staged, notes);
        if (carried is null || !carried.MaterializationFinished)
        {
            materialized += await MaterializeAsync(session, runId, introspection, plan, profile, staged, outgoing, carried is not null, dryRun, notes, cancellationToken);
            await _journal.SaveMaterializedAsync(session, runId, materialized, cancellationToken);
            await _journal.SetPhaseAsync(session, runId, string.Empty, cancellationToken);
        }

        string? keepConflict = await WhyTheKeptRecordsConflictAsync(session, staged, profile, cancellationToken);
        if (keepConflict is not null)
        {
            notes.Add(keepConflict);
            await _journal.AppendRunLogAsync(session, runId, new List<string> { keepConflict }, cancellationToken);
            if (!dryRun)
            {
                await _journal.CloseRunAsync(session, runId, "keep-conflict", cancellationToken);
                return new CleanupRunResult(runId, session.Database, plan.ProfileName, false, started, DateTimeOffset.Now,
                    "keep-conflict", materialized, 0, before.TotalRows, before.TotalRows, stepResults, invariants, notes);
            }
        }

        var present = new HashSet<string>(await _schema.ReadObjectNamesAsync(session, cancellationToken), StringComparer.OrdinalIgnoreCase);
        var holdingBack = new HashSet<string>(await _sets.ReadNonEmptySetsAsync(session, CleanupSetKind.Keep, cancellationToken), StringComparer.OrdinalIgnoreCase);
        var carriedWhole = new HashSet<string>(await _journal.ReadMaterializedTablesAsync(session, runId, CarriedWholeStage, cancellationToken), StringComparer.OrdinalIgnoreCase);
        var partitioned = new HashSet<string>(await _schema.ReadPartitionedTablesAsync(session, false, cancellationToken), StringComparer.OrdinalIgnoreCase);
        var aligned = new HashSet<string>(await _schema.ReadPartitionedTablesAsync(session, true, cancellationToken), StringComparer.OrdinalIgnoreCase);
        long affectedTotal = 0;
        if (dryRun)
        {
            foreach (var step in plan.Steps)
            {
                long planned = carriedWhole.Contains(step.Table)
                    ? await _data.CountRowsAsync(session, step.Table, cancellationToken) - await _sets.CountSetAsync(session, CleanupSetKind.Keep, step.Table, cancellationToken)
                    : await CountStagingAsync(session, introspection, profile, step, present, cancellationToken);
                stepResults.Add(new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), step.Strategy.ToString(), planned, 0, "dry-run", null));
                await _journal.MarkStepAsync(session, null, runId, step.Order, "skipped", planned, 0, "dry run", cancellationToken);
            }
            await _journal.CloseRunAsync(session, runId, "dry-run", cancellationToken);
        }
        else
        {
            if (RestoreDisabledIndexes)
            {
                await RestoreDisabledIndexesAsync(session, runId, plan, alreadyDone, notes, cancellationToken);
            }
            if (RebuildEmptyFilteredIndexes)
            {
                await RebuildEmptyFilteredIndexesAsync(session, runId, plan, alreadyDone, notes, cancellationToken);
            }

            await SuspendHeavyCascadesAsync(session, introspection, runId, plan, alreadyDone, notes, cancellationToken);

            var supervisor = await _data.ReadSupervisorContactAsync(session, cancellationToken);
            var supervisorUnit = await _data.ReadSupervisorUnitAsync(session, cancellationToken);
            var ownCompany = await ReadOwnCompanyAsync(session, profile, cancellationToken);
            var carrying = await CarryingKeptRowsAsync(session, outgoing, cancellationToken);
            var releasedFor = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var step in plan.Steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (alreadyDone.Contains(step.Order))
                {
                    continue;
                }
                heartbeat.OnStep(step);
                if (!present.Contains(step.Table))
                {
                    stepResults.Add(new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), step.Strategy.ToString(), 0, 0, "skipped", "the table no longer exists: the schema changed after the plan was built"));
                    await _journal.MarkStepAsync(session, null, runId, step.Order, "skipped", 0, 0, "table is gone", cancellationToken);
                    continue;
                }

                if (step.ParentTable is not null && !present.Contains(step.ParentTable))
                {
                    stepResults.Add(new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), step.Strategy.ToString(), 0, 0, "skipped", "the referenced table no longer exists: the schema changed after the plan was built"));
                    await _journal.MarkStepAsync(session, null, runId, step.Order, "skipped", 0, 0, "referenced table is gone", cancellationToken);
                    continue;
                }

                long planned = carriedWhole.Contains(step.Table)
                    ? await _data.CountRowsAsync(session, step.Table, cancellationToken) - await _sets.CountSetAsync(session, CleanupSetKind.Keep, step.Table, cancellationToken)
                    : await CountStagingAsync(session, introspection, profile, step, present, cancellationToken);
                if (planned == 0)
                {
                    stepResults.Add(new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), step.Strategy.ToString(), 0, 0, "skipped", "nothing to do"));
                    await _journal.MarkStepAsync(session, null, runId, step.Order, "skipped", 0, 0, "nothing to do", cancellationToken);
                    continue;
                }

                if (outgoing.TryGetValue(step.Table, out var inbound) && releasedFor.Add(step.Table))
                {
                    long releasedHere = await ReleaseKeptLinksOfAsync(session, runId, introspection, inbound, carrying, ownCompany, cancellationToken);
                    if (releasedHere > 0)
                    {
                        notes.Add($"{releasedHere:N0} link(s) of held back rows were released before {step.Table} was deleted: the column was emptied or moved to the replacement so the row it points at can go");
                        await _journal.SetPhaseAsync(session, runId, string.Empty, cancellationToken);
                    }
                }

                try
                {
                    long affected = 0;
                    int attempt = 0;
                    var releasedConstraints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    bool filtersDropped = false;
                    while (true)
                    {
                        try
                        {
                            affected = await RunStepAsync(session, introspection, runId, step, supervisor, supervisorUnit, ownCompany, planned, profile, SuspendUpdateTriggers, ContentTriggersOf(plan, step.Table), holdingBack, partitioned, aligned, carriedWhole, cancellationToken);
                            break;
                        }
                        catch (Exception transientError) when (_errors.Classify(transientError) == CleanupDbFailure.Transient && attempt < TransientRetries)
                        {
                            attempt++;
                            notes.Add($"step {step.Order} {step.Table}: {_errors.DescribeTransient(transientError)} on attempt {attempt}, retrying after {attempt} second(s); another process holds locks on this database");
                            await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
                        }
                        catch (Exception conflict) when (_errors.Classify(conflict) == CleanupDbFailure.ReferenceConflict && releasedConstraints.Count < ReferenceConflictReleases)
                        {
                            string? constraint = _errors.ReadConflictingConstraint(conflict);
                            if (constraint is null || !releasedConstraints.Add(constraint))
                            {
                                throw;
                            }
                            string? released = await ReleaseConflictingReferenceAsync(session, step, constraint, cancellationToken);
                            if (released is null)
                            {
                                throw;
                            }
                            notes.Add($"step {step.Order} {step.Table}: foreign key {constraint} held the delete back because a row still pointed at a record this run deletes, which the plan could not see when it was built {(int)(DateTimeOffset.Now - started).TotalMinutes} minute(s) earlier; the step was repeated after deleting {released}, because the record it described is deleted by this run and no reference can take its place");
                        }
                        catch (Exception options) when (_errors.Classify(options) == CleanupDbFailure.SetOptionsConflict && !filtersDropped)
                        {
                            filtersDropped = true;
                            string? dropped = await DropFiltersReachedByTriggersAsync(session, runId, step.Table, cancellationToken);
                            if (dropped is null)
                            {
                                throw;
                            }
                            notes.Add($"step {step.Order} {step.Table}: a trigger of this table was created with ANSI_NULLS OFF and the server refuses to let it write to a table that carries a filtered index, whatever this run sets on its own connection; the filter was taken off {dropped} and the step was repeated, and the filter is put back the way it was found when the run ends");
                        }
                    }
                    affectedTotal += affected;
                    stepResults.Add(new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), step.Strategy.ToString(), planned, affected, "done", null));
                }
                catch (Exception ex) when (_errors.Classify(ex) != CleanupDbFailure.NotFromDatabase)
                {
                    stepResults.Add(new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), step.Strategy.ToString(), planned, 0, "failed", ex.Message));
                    await _journal.MarkStepAsync(session, null, runId, step.Order, "failed", planned, 0, ex.Message, cancellationToken);
                    await _journal.CloseRunAsync(session, runId, "failed", cancellationToken);
                    var failedAfter = await SnapshotAsync(session, session.ConnectionString, probes, lanes, runId, "measuring the database after the run", cancellationToken);
                    invariants.AddRange(await VerifyAsync(session, plan, before, failedAfter, false, profile, cancellationToken));
                    notes.Add("the working sets are kept in the database because the run failed: they show what the plan had marked, and the next run reuses their names");
                    notes.Add("the indexes this run rebuilt stay rebuilt for now, because a run that carries on searches by them: the next run returns them to the state they were found in before it starts");
                    return new CleanupRunResult(runId, session.Database, plan.ProfileName, false, started, DateTimeOffset.Now,
                        "failed", materialized, affectedTotal, before.TotalRows, failedAfter.TotalRows, stepResults, invariants, notes);
                }
            }
            await RevertIndexChangesAsync(session, runId, notes, cancellationToken);
            var stillDisabled = await _schema.ReadDisabledIndexesAsync(session, cancellationToken);
            notes.Add(stillDisabled.Count == 0
                ? "every index the run took off is back: the database carries no disabled nonclustered index"
                : $"WARNING: {stillDisabled.Count:N0} nonclustered index(es) are still disabled after the run and searches by them will be slow until they are rebuilt: {string.Join(", ", stillDisabled.Take(8).Select(index => index.Table + "." + index.Index))}");
            await _journal.CloseRunAsync(session, runId, "done", cancellationToken);
        }

        var after = await SnapshotAsync(session, session.ConnectionString, probes, lanes, runId, "measuring the database after the run", cancellationToken);
        invariants.AddRange(await VerifyAsync(session, plan, before, after, dryRun, profile, cancellationToken));
        await _journal.SaveOutcomeAsync(
                session, runId, after.TotalRows, affectedTotal, invariants, cancellationToken);
        if (invariants.All(i => i.Passed) && !dryRun)
        {
            notes.Add(await _sets.ReleaseAllSetsAsync(session, cancellationToken));
        }
        else if (dryRun)
        {
            notes.Add("the working sets are kept after a dry run: they are what the plan would delete, and they can be inspected before committing to a real run");
        }
        else
        {
            notes.Add("the working sets are kept in the database because an invariant failed: they hold the identifiers the plan marked, so the failure can be investigated. Release them with a later successful run");
        }
        if (removeJournal)
        {
            notes.Add(await _journal.RemoveJournalAsync(session, cancellationToken));
        }

        return new CleanupRunResult(
            runId,
            session.Database,
            plan.ProfileName,
            dryRun,
            started,
            DateTimeOffset.Now,
            dryRun ? "dry-run" : "done",
            materialized,
            affectedTotal,
            before.TotalRows,
            after.TotalRows,
            stepResults,
            invariants,
            notes);
    }

    public async Task<CleanupOpenRun?> ReadOpenRunAsync(string connectionString, CancellationToken cancellationToken)
    {

        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        if (!await _schema.ObjectExistsAsync(session, "_ch_cleanup_run", cancellationToken))
        {
            return null;
        }

        var open = await _journal.ReadUnfinishedRunAsync(session, cancellationToken);
        if (open is null)
        {
            return null;
        }

        var carried = await _journal.ReadResumeStateAsync(session, open.Value, cancellationToken);
        if (carried is null)
        {
            return null;
        }

        return new CleanupOpenRun(open.Value, carried.Plan, carried.Profile, carried.FinishedSteps.Count, true, await _journal.ReadOutcomeAsync(session, open.Value, cancellationToken));
    }

    public async Task<CleanupOpenRun?> ReadLastPlanAsync(string connectionString, CancellationToken cancellationToken)
    {

        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        if (!await _schema.ObjectExistsAsync(session, "_ch_cleanup_run", cancellationToken))
        {
            return null;
        }

        var found = await _journal.ReadLastPlannedRunAsync(session, cancellationToken);
        if (found is not Guid runId)
        {
            return null;
        }

        var carried = await _journal.ReadPlanOfRunAsync(session, runId, cancellationToken);
        if (carried is null)
        {
            return null;
        }

        bool stillOpen = (await _journal.ReadUnfinishedRunAsync(session, cancellationToken)) == runId;
        return new CleanupOpenRun(
            runId,
            carried.Plan,
            carried.Profile,
            stillOpen ? carried.FinishedSteps.Count : 0,
            stillOpen,
            await _journal.ReadOutcomeAsync(session, runId, cancellationToken));
    }

    public async Task<int> StorePlanAsync(string connectionString, CleanupPlan plan, CleanupProfile profile, CancellationToken cancellationToken = default)
    {
        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        await using var ownership = await _schema.TakeRunLockAsync(session, LockWait, null, cancellationToken);
        if (!ownership.Held)
        {
            throw new InvalidOperationException("the plan was not kept: a cleanup owns this database right now, and replacing the stored plan under it would take away the plan that run plans to resume. Wait for it to finish, then press Build plan again");
        }

        return await _journal.StorePlanOnlyAsync(session, Guid.NewGuid(), plan, profile, cancellationToken);
    }

    public async Task<CleanupTableRemoval> RemoveOwnTablesAsync(string connectionString, CancellationToken cancellationToken = default)
    {

        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        await using var ownership = await _schema.TakeRunLockAsync(session, LockWait, null, cancellationToken);
        if (!ownership.Held)
        {
            return new CleanupTableRemoval(false, "a cleanup owns this database right now: it holds the cleanup lock, and dropping the tables under it would destroy the records needed to finish or undo that run, so the cleanup tables stay");
        }

        bool journalIsThere = await _schema.ObjectExistsAsync(session, "_ch_cleanup_run", cancellationToken);
        Guid? open = null;
        var notes = new List<string>();
        if (journalIsThere)
        {
            open = await _journal.ReadUnfinishedRunAsync(session, cancellationToken);
            if (open is not null && await _journal.IsRunAliveAsync(session, open.Value, cancellationToken))
            {
                return new CleanupTableRemoval(false, $"run {open.Value} of this database is alive right now, so the cleanup tables stay: stop it and cancel the run first");
            }

            await RevertClosedRunIndexChangesAsync(session, notes, cancellationToken);
            if (open is not null)
            {
                await RevertIndexChangesAsync(session, open.Value, notes, cancellationToken);
            }
        }

        if (await _schema.ObjectExistsAsync(session, "_ch_cleanup_schema_change", cancellationToken))
        {
            long pending = await _journal.CountAllPendingSchemaChangesAsync(session, cancellationToken);
            if (pending > 0)
            {
                return new CleanupTableRemoval(false, $"{pending:N0} index or trigger change(s) of earlier runs are still waiting to be put back, and their revert scripts live in the tables you are removing, so the cleanup tables stay: cancel the run that borrowed them, or put them back by hand from _ch_cleanup_schema_change");
            }
        }

        var outcome = await _journal.RemoveAllOwnTablesAsync(session, cancellationToken);
        return notes.Count > 0
            ? outcome with { Note = string.Join("; ", notes) + "; " + outcome.Note }
            : outcome;
    }

    public async Task AppendRunLogAsync(string connectionString, Guid runId, IReadOnlyList<string> lines, CancellationToken cancellationToken = default)
    {
        if (lines.Count == 0)
        {
            return;
        }

        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        await _journal.AppendRunLogAsync(session, runId, lines, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ReadRunLogAsync(string connectionString, Guid runId, int limit, CancellationToken cancellationToken = default)
    {
        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        return await _journal.ReadRunLogAsync(session, runId, limit, cancellationToken);
    }

    public async Task<CleanupRunProgress> ReadProgressAsync(string connectionString, int afterStep, CancellationToken cancellationToken)
    {
        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        return await _journal.ReadProgressAsync(session, afterStep, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ReadOtherSessionsAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        var sessions = await _schema.ReadOtherSessionsAsync(session, cancellationToken);
        return sessions
            .Select(found => $"{found.Program} from {found.HostName}: {found.Sessions} session(s)")
            .ToList();
    }

    public async Task<string> DisconnectOtherSessionsAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        var result = await _schema.DisconnectOtherSessionsAsync(session, cancellationToken);
        if (result.Failed == 0)
        {
            return $"{result.Closed} connection(s) closed";
        }

        return $"{result.Closed} connection(s) closed, {result.Failed} refused to close";
    }

    public async Task<string> CancelOpenRunAsync(string connectionString, CancellationToken cancellationToken)
    {

        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);

        await using var ownership = await _schema.TakeRunLockAsync(session, LockWait, null, cancellationToken);
        if (!ownership.Held)
        {
            return "a cleanup owns this database right now: it holds the cleanup lock, so closing its run from here would leave it writing into a journal that says it is over. Wait for it to finish";
        }

        await _journal.EnsureJournalAsync(session, cancellationToken);

        var closedNotes = new List<string>();
        await RevertClosedRunIndexChangesAsync(session, closedNotes, cancellationToken);

        var open = await _journal.ReadUnfinishedRunAsync(session, cancellationToken);
        if (open is null)
        {
            return closedNotes.Count > 0
                ? "no open run in this database; " + string.Join("; ", closedNotes)
                : "no open run in this database";
        }

        var indexNotes = new List<string>();
        await RevertIndexChangesAsync(session, open.Value, indexNotes, cancellationToken);

        long pendingSchemaChanges = await _journal.CountPendingSchemaChangesAsync(session, open.Value, cancellationToken);
        if (pendingSchemaChanges > 0)
        {
            return $"run {open.Value} still holds {pendingSchemaChanges} schema change(s) that were never reverted: apply the revert script before closing it";
        }

        await _journal.CancelUnfinishedStepsAsync(session, open.Value, cancellationToken);
        await _journal.CloseRunAsync(session, open.Value, "cancelled", cancellationToken);
        if (indexNotes.Count > 0)
        {
            return $"run {open.Value} closed as cancelled; " + string.Join("; ", indexNotes);
        }
        return $"run {open.Value} closed as cancelled";
    }

    private async Task<long> MaterializeAsync(
        ICleanupDbSession session,
        Guid runId,
        SchemaIntrospectionResult introspection,
        CleanupPlan plan,
        CleanupProfile profile,
        Dictionary<string, List<CleanupPlanStep>> staged,
        Dictionary<string, List<CleanupPlanStep>> outgoing,
        bool resumed,
        bool dryRun,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        long total = 0;
        var keepDone = await ResumedTablesAsync(session, runId, KeepStage, resumed, cancellationToken);
        var deleteDone = await ResumedTablesAsync(session, runId, DeleteStage, resumed, cancellationToken);
        int prepared = 0;
        foreach (string table in staged.Keys)
        {
            await _journal.SetPhaseAsync(session, runId, $"preparing the working sets: {++prepared:N0} of {staged.Count:N0} table(s) done, {deleteDone.Count:N0} already marked, now {table}", cancellationToken);
            if (deleteDone.Contains(table))
            {
                await _sets.EnsureSetAsync(session, CleanupSetKind.Staging, table, cancellationToken);
            }
            else
            {
                await _sets.CreateSetAsync(session, CleanupSetKind.Staging, table, cancellationToken);
            }

            await _sets.CreateSetAsync(session, CleanupSetKind.Frontier, table, cancellationToken);
            if (resumed)
            {
                await _sets.EnsureSetAsync(session, CleanupSetKind.Pending, table, cancellationToken);
            }
            else
            {
                await _sets.CreateSetAsync(session, CleanupSetKind.Pending, table, cancellationToken);
            }
        }

        if (resumed)
        {
            notes.Add($"the rows a stopped run had already marked are kept: {keepDone.Count:N0} table(s) of held back records and {deleteDone.Count:N0} table(s) of records to delete are not read again, and the preparation carries on with the rest");
        }

        await ProtectAsync(session, runId, staged, outgoing, profile, keepDone, resumed, notes, cancellationToken);
        foreach (string table in await DecideCarriedWholeAsync(session, runId, introspection, plan, profile, notes, cancellationToken))
        {
            deleteDone.Add(table);
        }

        total += await CollectAsync(session, runId, staged, outgoing, profile, deleteDone, introspection, resumed, notes, cancellationToken);
        await ResolveKeptLinkConflictsAsync(session, runId, introspection, outgoing, profile, dryRun, notes, cancellationToken);

        var seededSets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in plan.Steps.Where(s => s.Action is CleanupAction.ReverseGarbageCollect or CleanupAction.CollectOwnedRows))
        {
            if (step.Column is null || step.ParentTable is null)
            {
                continue;
            }

            string staging = ReverseStagingPrefix + step.Table;
            if (seededSets.Add(step.Table))
            {
                await _sets.CreateSetAsync(session, CleanupSetKind.ReverseStaging, step.Table, cancellationToken);
            }
            string parentStaging = StagingPrefix + step.ParentTable;
            if (!await _schema.ObjectExistsAsync(session, parentStaging, cancellationToken))
            {
                notes.Add($"step {step.Order}: reverse set for {step.Table} skipped, {parentStaging} does not exist");
                continue;
            }

            total += await _sets.SeedOwnedHoldersAsync(session, staging, step.ParentTable, step.Column, parentStaging, cancellationToken);
        }

        return total;
    }

    private async Task<HashSet<string>> ResumedTablesAsync(ICleanupDbSession session, Guid runId, string stage, bool resumed, CancellationToken cancellationToken)
    {
        return resumed
            ? new HashSet<string>(await _journal.ReadMaterializedTablesAsync(session, runId, stage, cancellationToken), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> KeptWithDataIds(CleanupProfile profile, string table)
    {
        if (!profile.KeepIds.TryGetValue(table, out var ids) || ids.Count == 0)
        {
            return new List<string>();
        }

        if (!profile.KeepRecordDropDataIds.TryGetValue(table, out var dropData) || dropData.Count == 0)
        {
            return ids.ToList();
        }

        var cascadeOnly = new HashSet<string>(dropData, StringComparer.OrdinalIgnoreCase);
        return ids.Where(id => !cascadeOnly.Contains(id)).ToList();
    }

    private async Task ProtectAsync(
        ICleanupDbSession session,
        Guid runId,
        Dictionary<string, List<CleanupPlanStep>> staged,
        Dictionary<string, List<CleanupPlanStep>> outgoing,
        CleanupProfile profile,
        HashSet<string> done,
        bool resumed,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        foreach (string table in staged.Keys)
        {
            if (resumed)
            {
                await _sets.EnsureSetAsync(session, CleanupSetKind.Keep, table, cancellationToken);
            }
            else
            {
                await _sets.CreateSetAsync(session, CleanupSetKind.Keep, table, cancellationToken);
            }

            await _sets.CreateSetAsync(session, CleanupSetKind.KeepFrontier, table, cancellationToken);
            if (resumed)
            {
                await _sets.EnsureSetAsync(session, CleanupSetKind.KeepPending, table, cancellationToken);
            }
            else
            {
                await _sets.CreateSetAsync(session, CleanupSetKind.KeepPending, table, cancellationToken);
            }
        }

        var queue = new Queue<string>();
        var queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (string table in staged.Keys)
        {
            var ids = KeptWithDataIds(profile, table);
            if (ids.Count == 0 || done.Contains(table))
            {
                continue;
            }

            if (await _sets.SeedKeptRowsAsync(session, table, ids, cancellationToken) > 0 && queued.Add(table))
            {
                queue.Enqueue(table);
            }
        }

        long heldByDate = 0;
        foreach (var pair in staged)
        {
            var filter = pair.Value.Select(step => step.RowFilter).FirstOrDefault(f => f is not null && f.HoldsRowsBack);
            if (filter is null || done.Contains(pair.Key))
            {
                continue;
            }

            long held = await _sets.SeedKeptRowsByDateAsync(session, pair.Key, filter, cancellationToken);
            await _journal.MarkTableMaterializedAsync(session, runId, KeepStage, pair.Key, cancellationToken);
            if (held == 0)
            {
                continue;
            }

            heldByDate += held;
            if (queued.Add(pair.Key))
            {
                queue.Enqueue(pair.Key);
            }
        }

        if (heldByDate > 0)
        {
            notes.Add($"{heldByDate:N0} row(s) are held back by the date condition of the run: rows the condition does not select, and rows with no CreatedOn value, stay");
        }

        long heldAsNewest = 0;
        foreach (var pair in staged)
        {
            var newest = pair.Value.Select(step => step.RowFilter).FirstOrDefault(f => f is not null && f.HasKeepNewest);
            if (newest is null || done.Contains(pair.Key))
            {
                continue;
            }

            await _journal.SetPhaseAsync(session, runId, $"holding back the newest rows: {pair.Key}, {heldAsNewest:N0} held so far", cancellationToken);
            heldAsNewest += await _sets.SeedKeptNewestRowsAsync(session, pair.Key, newest.KeepNewest!.Value, cancellationToken);
            await _journal.MarkTableMaterializedAsync(session, runId, KeepStage, pair.Key, cancellationToken);
        }

        if (heldAsNewest > 0)
        {
            notes.Add($"{heldAsNewest:N0} row(s) stay because the run was asked to keep the newest of their table: they keep their place but not their data, so the records that belong to them go unless something else holds them back");
        }

        var refilled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (resumed)
        {
            foreach (string table in staged.Keys)
            {
                if (queued.Add(table))
                {
                    queue.Enqueue(table);
                }
            }
        }

        int walked = 0;
        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string table = queue.Dequeue();
            queued.Remove(table);
            walked++;
            await _journal.SetPhaseAsync(session, runId, $"protecting kept records: {walked:N0} table(s) done, {queue.Count:N0} queued, now {table} ({total:N0} row(s) held)", cancellationToken);
            bool refill = resumed && refilled.Add(table);
            long promoted = refill
                ? await _sets.RefillFrontierAsync(session, table, CleanupSetKind.Keep, CleanupSetKind.KeepFrontier, cancellationToken)
                : await _sets.PromoteAsync(session, table, CleanupSetKind.Keep, CleanupSetKind.KeepFrontier, CleanupSetKind.KeepPending, cancellationToken);
            if (refill && queued.Add(table))
            {
                queue.Enqueue(table);
            }

            if (promoted == 0)
            {
                continue;
            }

            if (!refill)
            {
                total += promoted;
            }

            if (!outgoing.TryGetValue(table, out var edges))
            {
                continue;
            }

            foreach (var step in edges)
            {
                if (step.Column is null || step.ParentTable is null)
                {
                    continue;
                }

                if (await _sets.PushKeptEdgeAsync(session, step.Table, step.Column, step.ParentTable, step.FilterColumn, step.FilterValue, cancellationToken) > 0 && queued.Add(step.Table))
                {
                    queue.Enqueue(step.Table);
                }
            }
        }

        await _sets.ReleaseSetAsync(session, CleanupSetKind.KeepFrontier, string.Empty, cancellationToken);
        await _sets.ReleaseSetAsync(session, CleanupSetKind.KeepPending, string.Empty, cancellationToken);
        if (total > 0)
        {
            notes.Add($"{total:N0} row(s) are held back because they belong to a record kept with its data: they stay out of the delete set and their links to deleted records are released");
        }
    }

    private static string CancellingPhase(double? progress)
    {
        return progress is null
            ? "stopping: the database is undoing the statement that was running, the run cannot end before it finishes"
            : $"stopping: the database is undoing the statement that was running, {progress.Value:F1}% done";
    }

    private static string ReleasingPhase(string parentTable, long released, string? edge)
    {
        string head = $"releasing links of kept rows before deleting {parentTable}";
        return edge is null
            ? $"{head}: {released:N0} released so far"
            : $"{head}: {edge}, {released:N0} released so far";
    }

    private static string GivingUpPhase(int pass, long given)
    {
        return $"resolving kept rows that cannot let go of a deleted record: pass {pass + 1} of {OrphanPassLimit}, {given:N0} given up so far";
    }

    private async Task<long> ReleaseKeptLinkInBatchesAsync(
        ICleanupDbSession session,
        Guid runId,
        CleanupPlanStep step,
        string? replacement,
        long released,
        CancellationToken cancellationToken)
    {
        long cleared = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long batch = await _sets.ReleaseKeptLinkAsync(session, step.Table, step.Column!, step.ParentTable!, replacement, BatchSize, cancellationToken);
            cleared += batch;
            if (batch == 0)
            {
                return cleared;
            }

            await _journal.SetPhaseAsync(session, runId, ReleasingPhase(step.ParentTable!, released + cleared, $"{step.Table}.{step.Column}"), cancellationToken);
            if (batch < BatchSize)
            {
                return cleared;
            }
        }
    }

    private static List<IGrouping<string, CleanupPlanStep>> DeleteTablesOf(CleanupPlan plan)
    {
        return plan.Steps
            .Where(s => s.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows or CleanupAction.DeleteOrphans)
            .GroupBy(s => s.Table, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Min(s => s.Order))
            .ToList();
    }

    private async Task<HashSet<string>> CarryingKeptRowsAsync(
        ICleanupDbSession session,
        Dictionary<string, List<CleanupPlanStep>> outgoing,
        CancellationToken cancellationToken)
    {
        var carrying = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var edges in outgoing.Values)
        {
            foreach (var step in edges)
            {
                if (!seen.Add(step.Table))
                {
                    continue;
                }

                string keep = KeepPrefix + step.Table;
                if (!await _schema.ObjectExistsAsync(session, keep, cancellationToken))
                {
                    continue;
                }

                if (await _sets.CountSetAsync(session, CleanupSetKind.Keep, step.Table, cancellationToken) > 0)
                {
                    carrying.Add(step.Table);
                }
            }
        }

        return carrying;
    }

    private async Task<long> ReleaseKeptLinksOfAsync(
        ICleanupDbSession session,
        Guid runId,
        SchemaIntrospectionResult introspection,
        List<CleanupPlanStep> inbound,
        HashSet<string> carrying,
        Guid? ownCompany,
        CancellationToken cancellationToken)
    {
        long released = 0;
        foreach (var step in inbound)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (step.Column is null || step.ParentTable is null || !carrying.Contains(step.Table))
            {
                continue;
            }

            string? replacement = CleanupKeepProtection.ReplacementFor(step.ParentTable, ownCompany);
            if (!IsNullableColumn(introspection, step.Table, step.Column) && replacement is null)
            {
                continue;
            }

            released += await ReleaseKeptLinkInBatchesAsync(session, runId, step, replacement, released, cancellationToken);
        }

        return released;
    }

    private async Task ResolveKeptLinkConflictsAsync(
        ICleanupDbSession session,
        Guid runId,
        SchemaIntrospectionResult introspection,
        Dictionary<string, List<CleanupPlanStep>> outgoing,
        CleanupProfile profile,
        bool dryRun,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var ownCompany = await ReadOwnCompanyAsync(session, profile, cancellationToken);
        var carrying = await CarryingKeptRowsAsync(session, outgoing, cancellationToken);
        if (carrying.Count == 0)
        {
            return;
        }

        await RefuseDateHeldGiveUpsAsync(session, runId, introspection, outgoing, carrying, ownCompany, cancellationToken);

        var dropped = new List<string>();
        long counted = 0;
        long forced = 0;
        for (int pass = 0; pass < OrphanPassLimit; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _journal.SetPhaseAsync(session, runId, GivingUpPhase(pass, forced), cancellationToken);
            long moved = 0;
            foreach (var edges in outgoing.Values)
            {
                foreach (var step in edges)
                {
                    if (step.Column is null || step.ParentTable is null || !carrying.Contains(step.Table))
                    {
                        continue;
                    }

                    string? replacement = CleanupKeepProtection.ReplacementFor(step.ParentTable, ownCompany);
                    bool nullable = IsNullableColumn(introspection, step.Table, step.Column);
                    if (nullable || replacement is not null)
                    {
                        if (dryRun && pass == 0)
                        {
                            counted += await _sets.CountKeptLinksToReleaseAsync(session, step.Table, step.Column, step.ParentTable, cancellationToken);
                        }

                        continue;
                    }

                    if (step.RowFilter is { HoldsRowsBack: true } dateFilter)
                    {
                        long held = await _sets.CountDateHeldGiveUpsAsync(session, step.Table, step.Column, step.ParentTable, dateFilter, cancellationToken);
                        if (held > 0)
                        {
                            await _journal.CloseRunAsync(session, runId, "failed", cancellationToken);
                            throw new InvalidOperationException(DateHeldRefusal(held, step.Table, step.Column, step.ParentTable));
                        }
                    }

                    var protectedIds = ProtectedIds(profile, step.Table);
                    long named = await _sets.CountProtectedGiveUpsAsync(session, step.Table, step.Column, step.ParentTable, protectedIds, cancellationToken);
                    if (named > 0)
                    {
                        await _journal.CloseRunAsync(session, runId, "failed", cancellationToken);
                        throw new InvalidOperationException(ProtectedGiveUpRefusal(named, step.Table, step.Column, step.ParentTable));
                    }

                    long given = await _sets.GiveUpKeptRowsAsync(session, step.Table, step.Column, step.ParentTable, cancellationToken);
                    if (given == 0)
                    {
                        continue;
                    }

                    moved += given;
                    forced += given;
                    dropped.Add($"{step.Table}.{step.Column} -> {step.ParentTable}");
                }
            }

            if (moved == 0)
            {
                break;
            }
        }

        if (counted > 0)
        {
            notes.Add($"{counted:N0} link(s) of held back rows would be released by a real run: the column would be emptied or moved to the replacement so the parent row can go. A dry run counts them and writes nothing");
        }

        if (forced > 0)
        {
            notes.Add($"{forced:N0} held back row(s) are deleted after all because the column that points at a deleted record cannot be emptied and has no replacement: " + string.Join("; ", dropped.Distinct().Take(5)));
        }
    }

    private static string ProtectedGiveUpRefusal(long named, string table, string column, string parentTable)
    {
        return $"The run was stopped before anything was deleted: {named:N0} record(s) of {table} that are on the keep list point at rows of {parentTable} that the plan deletes, through {table}.{column}, which cannot be emptied and has no replacement. The only way to delete those rows of {parentTable} is to delete the kept record with them, which is the opposite of what the keep list says, so the run refuses to decide this on its own. Take those rows of {parentTable} out of the plan, or take the record out of the keep list if it may go after all.";
    }

    private async Task<string?> WhyTheKeptRecordsConflictAsync(
        ICleanupDbSession session,
        Dictionary<string, List<CleanupPlanStep>> staged,
        CleanupProfile profile,
        CancellationToken cancellationToken)
    {
        var ownCompany = await ReadOwnCompanyAsync(session, profile, cancellationToken);
        foreach (var pair in staged)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? replacement = CleanupKeepProtection.ReplacementFor(pair.Key, ownCompany);
            if (replacement is null
                || CascadeOnlyScope(profile, pair.Key).ProtectedIds.Contains(replacement, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var inDeleteSet = await _sets.SelectSetMembersAsync(session, CleanupSetKind.Staging, pair.Key, new List<string> { replacement }, cancellationToken);
            if (inDeleteSet.Count > 0)
            {
                return $"The run was stopped before anything was deleted: the record of {pair.Key} that every released link is moved to, {replacement}, is itself marked for deletion by this plan. Every link the run moves to it would point at a row that is deleted later in the same run, and the delete of that row would then fail or take the links with it. Take that record out of the plan, or name another kept record of {pair.Key} as the target of the repoint, then build the plan again.";
            }
        }

        foreach (var pair in staged)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var filter = pair.Value.Select(step => step.RowFilter).FirstOrDefault(f => f is not null && f.HoldsRowsBack);
            if (filter is null)
            {
                continue;
            }

            long held = await _sets.CountSetAsync(session, CleanupSetKind.Keep, pair.Key, cancellationToken);
            long marked = await _sets.CountSetAsync(session, CleanupSetKind.Staging, pair.Key, cancellationToken);
            if (marked == 0 || held < KeepShareRefusalFloor || held < KeepShareRefusalFactor * marked)
            {
                continue;
            }

            return $"The run was stopped before anything was deleted: the date condition on {pair.Key} holds back {held:N0} row(s) and marks only {marked:N0} for deletion. The links of every held back row to records this run deletes have to be moved or emptied first, so the run would rewrite {held:N0} row(s) to delete {marked:N0}. A date condition that keeps all but a thousandth of a table is almost always the opposite of what was meant: check which date condition the plan carries for {pair.Key} and which day it names, then build the plan again.";
        }

        return null;
    }

    private async Task RefuseDateHeldGiveUpsAsync(
        ICleanupDbSession session,
        Guid runId,
        SchemaIntrospectionResult introspection,
        Dictionary<string, List<CleanupPlanStep>> outgoing,
        HashSet<string> carrying,
        Guid? ownCompany,
        CancellationToken cancellationToken)
    {
        foreach (var edges in outgoing.Values)
        {
            foreach (var step in edges)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (step.Column is null || step.ParentTable is null || !carrying.Contains(step.Table))
                {
                    continue;
                }

                if (step.RowFilter is not { HoldsRowsBack: true } dateFilter)
                {
                    continue;
                }

                if (IsNullableColumn(introspection, step.Table, step.Column)
                    || CleanupKeepProtection.ReplacementFor(step.ParentTable, ownCompany) is not null)
                {
                    continue;
                }

                long held = await _sets.CountDateHeldGiveUpsAsync(session, step.Table, step.Column, step.ParentTable, dateFilter, cancellationToken);
                if (held > 0)
                {
                    await _journal.CloseRunAsync(session, runId, "failed", cancellationToken);
                    throw new InvalidOperationException(DateHeldRefusal(held, step.Table, step.Column, step.ParentTable));
                }
            }
        }
    }

    private static string DateHeldRefusal(long held, string table, string column, string parentTable)
    {
        return $"The run was stopped before anything was deleted and before any link was changed: {held:N0} row(s) of {table} that the date condition of the run keeps point at rows of {parentTable} that the plan deletes, through {table}.{column}, which cannot be emptied and has no replacement. Deleting them would go past the date the run was given. Narrow the plan so {parentTable} stays, or drop the date condition if those rows may go after all.";
    }

    private static bool IsNullableColumn(SchemaIntrospectionResult introspection, string table, string column)
    {
        return introspection.ForeignKeys.Any(fk =>
            string.Equals(fk.ParentTable, table, StringComparison.OrdinalIgnoreCase)
            && string.Equals(fk.ParentColumn, column, StringComparison.OrdinalIgnoreCase)
            && fk.IsParentColumnNullable);
    }

    private async Task<Dictionary<string, List<CleanupPlanStep>>> StagedTablesAsync(
        ICleanupDbSession session,
        List<IGrouping<string, CleanupPlanStep>> tables,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var staged = new Dictionary<string, List<CleanupPlanStep>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in tables)
        {
            if (!group.Any(s => s.UsesStaging))
            {
                continue;
            }

            if (!await _schema.ObjectExistsAsync(session, group.Key, cancellationToken))
            {
                notes.Add($"{group.Key}: the table disappeared between planning and execution, its steps are skipped");
                continue;
            }

            staged[group.Key] = group.Where(s => s.UsesStaging).OrderBy(s => s.Order).ToList();
        }

        return staged;
    }

    private static Dictionary<string, List<CleanupPlanStep>> BuildOutgoing(
        Dictionary<string, List<CleanupPlanStep>> staged,
        List<string> notes)
    {
        var outgoing = new Dictionary<string, List<CleanupPlanStep>>(StringComparer.OrdinalIgnoreCase);
        var unreachable = new List<string>();
        foreach (var steps in staged.Values)
        {
            foreach (var step in steps)
            {
                if (step.Action != CleanupAction.DeleteLinkedRows || step.ParentTable is null || step.Column is null)
                {
                    continue;
                }

                if (!staged.ContainsKey(step.ParentTable))
                {
                    unreachable.Add($"{step.Table}.{step.Column} -> {step.ParentTable}");
                    continue;
                }

                if (!outgoing.TryGetValue(step.ParentTable, out var list))
                {
                    list = new List<CleanupPlanStep>();
                    outgoing[step.ParentTable] = list;
                }

                list.Add(step);
            }
        }

        if (unreachable.Count > 0)
        {
            notes.Add($"{unreachable.Count} edge(s) point at a parent that has no working set and were never walked: " + string.Join("; ", unreachable.Take(5)));
        }

        return outgoing;
    }

    private async Task<long> CollectAsync(
        ICleanupDbSession session,
        Guid runId,
        Dictionary<string, List<CleanupPlanStep>> staged,
        Dictionary<string, List<CleanupPlanStep>> outgoing,
        CleanupProfile profile,
        HashSet<string> done,
        SchemaIntrospectionResult introspection,
        bool resumed,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var queue = new Queue<string>();
        var queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        long edgesRun = 0;
        long edgesCarrying = 0;

        int seedDone = 0;
        foreach (var pair in staged)
        {
            seedDone++;
            if (done.Contains(pair.Key))
            {
                continue;
            }

            await _journal.SetPhaseAsync(session, runId, $"marking rows to delete: {pair.Key}, table {seedDone:N0} of {staged.Count:N0}", cancellationToken);
            long seeded = 0;
            long? budget = pair.Value
                .Select(step => step.RowFilter)
                .FirstOrDefault(filter => filter is not null && filter.HasLimit)?.MaxRows;
            var seededWholesale = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var step in pair.Value)
            {
                if (budget is <= 0)
                {
                    break;
                }

                if (step.Action == CleanupAction.DeleteAllRows)
                {
                    string wholesaleKey = step.Table + "|" + (step.FilterColumn ?? string.Empty) + "|" + (step.FilterValue ?? string.Empty);
                    if (!seededWholesale.Add(wholesaleKey))
                    {
                        continue;
                    }

                    long taken = await _sets.SeedAllRowsAsync(
                        session,
                        step.Table,
                        KeepScopeOf(profile, step.Table),
                        step.FilterColumn,
                        step.FilterValue,
                        budget,
                        step.HasCreatedOnColumn ? "CreatedOn" : null,
                        cancellationToken);
                    seeded += taken;
                    budget -= budget is null ? 0 : taken;
                    continue;
                }

                if (step.Action == CleanupAction.DeleteOrphans)
                {
                    if (step.Column is null || step.ParentTable is null)
                    {
                        continue;
                    }

                    long taken = await _sets.SeedOrphansAsync(
                        session,
                        step.Table,
                        step.Column,
                        step.ParentTable,
                        step.FilterColumn,
                        step.FilterValue,
                        budget,
                        cancellationToken);
                    seeded += taken;
                    budget -= budget is null ? 0 : taken;
                }
            }

            await _journal.MarkTableMaterializedAsync(session, runId, DeleteStage, pair.Key, cancellationToken);
            if (seeded > 0 && queued.Add(pair.Key))
            {
                queue.Enqueue(pair.Key);
            }
        }

        var refilled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (resumed)
        {
            foreach (string table in staged.Keys)
            {
                if (queued.Add(table))
                {
                    queue.Enqueue(table);
                }
            }
        }

        while (queue.Count > 0)
        {
            string table = queue.Dequeue();
            queued.Remove(table);
            visits[table] = visits.TryGetValue(table, out int seen) ? seen + 1 : 1;
            await _journal.SetPhaseAsync(session, runId, $"following links to delete: {table}, {total:N0} row(s) marked, {queue.Count:N0} table(s) queued", cancellationToken);

            bool refill = resumed && refilled.Add(table);
            long promoted = refill
                ? await _sets.RefillFrontierAsync(session, table, CleanupSetKind.Staging, CleanupSetKind.Frontier, cancellationToken)
                : await _sets.PromoteAsync(session, table, CleanupSetKind.Staging, CleanupSetKind.Frontier, CleanupSetKind.Pending, cancellationToken);
            if (refill && queued.Add(table))
            {
                queue.Enqueue(table);
            }

            if (promoted == 0)
            {
                continue;
            }

            if (!refill)
            {
                total += promoted;
            }

            if (!outgoing.TryGetValue(table, out var edges))
            {
                continue;
            }

            foreach (var step in edges)
            {
                edgesRun++;
                long added = await PushEdgeOfStepAsync(session, step, profile, introspection, cancellationToken);
                if (added == 0)
                {
                    continue;
                }

                edgesCarrying++;
                if (queued.Add(step.Table))
                {
                    queue.Enqueue(step.Table);
                }
            }
        }

        var deepest = visits.OrderByDescending(v => v.Value).FirstOrDefault();
        notes.Add($"the delete set closed on an empty queue, so the order the tables were walked in cannot leave rows behind: {edgesRun:N0} edge(s) executed, {edgesCarrying:N0} carried rows, the longest chain made {deepest.Value} round(s) through {deepest.Key}");
        await _sets.ReleaseSetAsync(session, CleanupSetKind.Frontier, string.Empty, cancellationToken);
        await _sets.ReleaseSetAsync(session, CleanupSetKind.Pending, string.Empty, cancellationToken);
        return total;
    }





    private async Task<long> PushEdgeOfStepAsync(
        ICleanupDbSession session,
        CleanupPlanStep step,
        CleanupProfile profile,
        SchemaIntrospectionResult introspection,
        CancellationToken cancellationToken)
    {
        if (step.Column is null || step.ParentTable is null)
        {
            return 0;
        }

        var keptParents = step.Table.StartsWith("Sys", StringComparison.OrdinalIgnoreCase)
            ? KeptRowIds(profile, step.ParentTable)
            : new List<string>();
        var request = new CleanupPushEdgeRequest(
            step.Table,
            step.Column,
            step.ParentTable,
            KeepScopeOf(profile, step.Table),
            keptParents,
            step.FilterColumn,
            step.FilterValue,
            introspection.Tables.Any(t => string.Equals(t.Name, step.Table, StringComparison.OrdinalIgnoreCase) && t.HasUniqueId));
        return await _sets.PushEdgeAsync(session, request, cancellationToken);
    }

    private static List<string> KeptRowIds(CleanupProfile profile, string table)
    {
        var always = AlwaysKeptIds(table);
        if (!profile.KeepIds.TryGetValue(table, out var ids) || ids.Count == 0)
        {
            return always;
        }

        return ids.Concat(always).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> AlwaysKeptIds(string table)
    {
        if (string.Equals(table, "SysAdminUnit", StringComparison.OrdinalIgnoreCase))
        {
            return new List<string> { SupervisorUserId };
        }

        if (string.Equals(table, "Contact", StringComparison.OrdinalIgnoreCase))
        {
            return new List<string> { SupervisorContactId };
        }

        return new List<string>();
    }

    private static List<string> ProtectedIds(CleanupProfile profile, string table)
    {
        var always = AlwaysKeptIds(table);
        if (!profile.KeepIds.TryGetValue(table, out var ids) || ids.Count == 0)
        {
            return always;
        }

        if (!profile.KeepRecordDropDataIds.TryGetValue(table, out var dropData) || dropData.Count == 0)
        {
            return ids.Concat(always).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        var cascadeOnly = new HashSet<string>(dropData, StringComparer.OrdinalIgnoreCase);
        return ids.Concat(always)
            .Where(id => !cascadeOnly.Contains(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string CascadeOnlyExclusion(CleanupProfile profile, string table, string alias)
    {
        string structural = StructuralKeepPredicate(table, alias);
        var spared = new List<string>(AlwaysKeptIds(table));
        if (profile.KeepRecordDropDataIds.TryGetValue(table, out var ids))
        {
            spared.AddRange(ids);
        }

        var unique = spared.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (unique.Count == 0)
        {
            return structural;
        }

        var values = unique.Select(id => "'" + id.Replace("'", "''") + "'");
        return structural + " AND " + alias + ".Id NOT IN (" + string.Join(", ", values) + ")";
    }

    private const string CarriedWholeStage = "carried-whole";

    private async Task<HashSet<string>> DecideCarriedWholeAsync(
        ICleanupDbSession session,
        Guid runId,
        SchemaIntrospectionResult introspection,
        CleanupPlan plan,
        CleanupProfile profile,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        if (_appSettings is null || !_appSettings.Load().CleanupEmptyWholeTables)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var decided = await _journal.ReadMaterializedTablesAsync(session, runId, CarriedWholeStage, cancellationToken);
        if (decided.Count > 0)
        {
            return new HashSet<string>(decided, StringComparer.OrdinalIgnoreCase);
        }

        var roots = new HashSet<string>(plan.AcceptedRoots, StringComparer.OrdinalIgnoreCase);
        var covered = new HashSet<string>(plan.AcceptedRoots, StringComparer.OrdinalIgnoreCase);
        var carried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = plan.Steps.GroupBy(step => step.Table, StringComparer.OrdinalIgnoreCase).ToList();
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (var group in groups)
            {
                if (carried.Contains(group.Key))
                {
                    continue;
                }

                var deletes = group
                    .Where(entry => entry.Action is CleanupAction.DeleteAllRows or CleanupAction.DeleteLinkedRows)
                    .ToList();
                var step = deletes.FirstOrDefault(entry => entry.Action == CleanupAction.DeleteAllRows) ?? deletes.FirstOrDefault();
                if (step is null || deletes.Count(entry => entry.Action == CleanupAction.DeleteAllRows) > 1)
                {
                    continue;
                }

                bool wholeTableGoes = roots.Contains(group.Key) && step.Action == CleanupAction.DeleteAllRows;
                if (!wholeTableGoes
                    && deletes.Select(entry => entry.ParentTable ?? string.Empty).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                {
                    continue;
                }

                if (deletes.Any(entry => entry.FilterColumn is not null
                        || entry.RowFilter is { HasLimit: true }
                        || entry.RowFilter is { Unrestricted: true }
                        || entry.SelfReferenceColumn is not null)
                    || introspection.Engine is { CanTruncate: false }
                    || introspection.Triggers.Any(trigger => string.Equals(trigger.Table, group.Key, StringComparison.OrdinalIgnoreCase) && trigger.FiresOnDelete && !trigger.IsDisabled)
                    || await _schema.HasGeneratedColumnsAsync(session, group.Key, cancellationToken))
                {
                    continue;
                }

                bool isRoot = wholeTableGoes;
                bool childOfCovered = step.Column is not null
                    && step.ParentTable is not null
                    && covered.Contains(step.ParentTable);
                if (!isRoot && !childOfCovered)
                {
                    continue;
                }

                await _sets.EnsureSetAsync(session, CleanupSetKind.Keep, group.Key, cancellationToken);
                if (!isRoot)
                {
                    await _sets.SeedSurvivorsOfCoveredParentAsync(session, group.Key, step.Column!, step.ParentTable!, cancellationToken);
                }

                carried.Add(group.Key);
                covered.Add(group.Key);
                grew = true;
            }
        }

        notes.Add($"emptying whole: {carried.Count:N0} table(s) qualify out of {groups.Count:N0} in the plan, roots {string.Join(", ", roots)}");
        foreach (string table in carried)
        {
            await _journal.MarkTableMaterializedAsync(session, runId, CarriedWholeStage, table, cancellationToken);
        }

        if (carried.Count > 0)
        {
            notes.Add($"{carried.Count:N0} table(s) are emptied whole and their survivors carried back, so the rows to delete in them are never listed one by one: {string.Join(", ", carried.Take(5))}");
        }

        return carried;
    }

    private static IReadOnlyList<CleanupForeignKeyInfo> KeysPointingAt(SchemaIntrospectionResult introspection, string table)
    {
        return introspection.ForeignKeys
            .Where(key => string.Equals(key.ReferencedTable, table, StringComparison.OrdinalIgnoreCase) && !key.IsSelfReference)
            .ToList();
    }

    private static long RowsInChildTablesOf(SchemaIntrospectionResult introspection, string table)
    {
        var children = KeysPointingAt(introspection, table)
            .Select(key => key.ParentTable)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return introspection.Tables.Where(info => children.Contains(info.Name)).Sum(info => info.Rows);
    }

    private async Task<long> ReloadSurvivorsAsync(
        ICleanupDbSession session,
        Guid runId,
        CleanupPlanStep step,
        long planned,
        CleanupMethodChoice choice,
        bool decidedAtPreparation,
        CancellationToken cancellationToken)
    {
        string survivors = SurvivorPrefix + step.Table;
        long standing = await _data.CountRowsAsync(session, step.Table, cancellationToken);
        long marked = await _sets.CountSetAsync(session, CleanupSetKind.Staging, step.Table, cancellationToken);
        long surviving = await _sets.CountSetAsync(session, CleanupSetKind.Keep, step.Table, cancellationToken);
        if (!decidedAtPreparation && standing != marked + surviving)
        {
            await _journal.AppendRunLogAsync(session, runId, new List<string>
            {
                $"step {step.Order} {step.Table}: {choice.Chosen.Method} was refused because the table holds {standing:N0} row(s) while the run marked {marked:N0} and holds back {surviving:N0}, so {standing - marked - surviving:N0} row(s) the plan never reached would be emptied with the rest"
            }, cancellationToken);
            return -1;
        }

        var keys = await _schema.ReadKeysReferencingAsync(session, step.Table, cancellationToken);
        try
        {
            await _journal.RecordDroppedKeysAsync(session, runId, keys, cancellationToken);
            foreach (var key in keys)
            {
                await _schema.RunSchemaScriptAsync(session, $"ALTER TABLE {Quote(key.ParentTable)} DROP CONSTRAINT {Quote(key.Name)};", cancellationToken);
            }

            await _schema.RunSchemaScriptAsync(session, $@"
DROP TABLE IF EXISTS {Quote(survivors)};
SELECT t.* INTO {Quote(survivors)} FROM {Quote(step.Table)} t
WHERE EXISTS (SELECT 1 FROM {Quote(KeepPrefix + step.Table)} h WHERE h.Id = t.Id);
TRUNCATE TABLE {Quote(step.Table)};
INSERT INTO {Quote(step.Table)} WITH (TABLOCK) SELECT * FROM {Quote(survivors)};
DROP TABLE {Quote(survivors)};", cancellationToken);
            await RestoreDroppedKeysAsync(session, runId, keys, cancellationToken);
            long carried = await _data.CountRowsAsync(session, step.Table, cancellationToken);
            await _journal.MarkStepAsync(session, null, runId, step.Order, "done", planned, standing - carried, choice.Explain(), cancellationToken);
            return standing - carried;
        }
        catch (Exception refused) when (_errors.Classify(refused) != CleanupDbFailure.NotFromDatabase)
        {
            await RestoreDroppedKeysAsync(session, runId, keys, cancellationToken);
            await _journal.AppendRunLogAsync(session, runId, new List<string>
            {
                $"step {step.Order} {step.Table}: {choice.Chosen.Method} failed and the rows are deleted in batches instead, the foreign keys were put back: {refused.Message}"
            }, cancellationToken);
            return -1;
        }
    }

    private async Task RestoreDroppedKeysAsync(ICleanupDbSession session, Guid runId, IReadOnlyList<CleanupDroppedKey> keys, CancellationToken cancellationToken)
    {
        foreach (var key in keys)
        {
            if (await _schema.ObjectExistsAsync(session, key.Name, cancellationToken))
            {
                continue;
            }

            await _schema.RunSchemaScriptAsync(session, key.Definition + ";", cancellationToken);
            if (key.WasTrusted)
            {
                await _schema.RunSchemaScriptAsync(session, $"ALTER TABLE {Quote(key.ParentTable)} WITH CHECK CHECK CONSTRAINT {Quote(key.Name)};", cancellationToken);
            }
        }

        await _journal.ClearDroppedKeysAsync(session, runId, cancellationToken);
    }

    private static int BatchSizeFor(SchemaIntrospectionResult introspection, string table, int batchSize)
    {
        int cascades = introspection.ForeignKeys.Count(key =>
            string.Equals(key.ReferencedTable, table, StringComparison.OrdinalIgnoreCase)
            && !key.IsSelfReference
            && !key.IsDisabled
            && string.Equals(key.DeleteAction, "CASCADE", StringComparison.OrdinalIgnoreCase));
        return cascades >= HeavyCascadeThreshold ? HeavyCascadeBatchSize : batchSize;
    }

    private static IReadOnlyCollection<string> ContentTriggersOf(CleanupPlan plan, string table)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in plan.Steps)
        {
            if (step.Action != CleanupAction.ReverseGarbageCollect || step.Trigger is null)
            {
                continue;
            }

            if (string.Equals(step.ParentTable, table, StringComparison.OrdinalIgnoreCase))
            {
                names.Add(step.Trigger);
            }
        }

        return names;
    }

    private async Task<IReadOnlyList<string>> HoldBackContentTriggersAsync(
        ICleanupDbSession session,
        Guid runId,
        string table,
        IReadOnlyCollection<string> triggers,
        CancellationToken cancellationToken)
    {
        if (triggers.Count == 0)
        {
            return new List<string>();
        }

        var held = await _schema.SuspendNamedTriggersAsync(session, null, table, triggers, cancellationToken);
        foreach (string name in held)
        {
            await _journal.RecordSchemaChangeAsync(
                session,
                runId,
                table + "." + name,
                TriggerHoldChangeKind,
                $"ALTER TABLE {Quote(table)} ENABLE TRIGGER {Quote(name)};",
                cancellationToken);
        }

        return held;
    }

    private async Task<IReadOnlyList<string>> TakeIndexesOffAsync(
        ICleanupDbSession session,
        Guid runId,
        string table,
        CancellationToken cancellationToken)
    {
        var names = await _schema.ReadNonClusteredIndexNamesAsync(session, table, cancellationToken);
        var taken = new List<string>();
        foreach (string name in names)
        {
            await _journal.RecordSchemaChangeAsync(
                session,
                runId,
                table + "." + name,
                IndexHoldChangeKind,
                $"ALTER INDEX {Quote(name)} ON {Quote(table)} REBUILD;",
                cancellationToken);
            await _schema.RunSchemaScriptAsync(session, $"ALTER INDEX {Quote(name)} ON {Quote(table)} DISABLE;", cancellationToken);
            taken.Add(name);
        }

        return taken;
    }

    private async Task PutIndexesBackAsync(
        ICleanupDbSession session,
        Guid runId,
        string table,
        IReadOnlyList<string> names,
        CancellationToken cancellationToken)
    {
        if (names.Count == 0)
        {
            return;
        }

        var pending = await _journal.ReadPendingSchemaChangesAsync(session, runId, new[] { IndexHoldChangeKind }, cancellationToken);
        foreach (var change in pending.Where(entry => names.Any(name => string.Equals(entry.ObjectName, table + "." + name, StringComparison.OrdinalIgnoreCase))))
        {
            await _schema.RunSchemaScriptAsync(session, change.RevertScript, cancellationToken);
            await _journal.MarkSchemaChangeRevertedAsync(session, change.Id, cancellationToken);
        }
    }

    private async Task ReleaseContentTriggersAsync(
        ICleanupDbSession session,
        Guid runId,
        string table,
        IReadOnlyCollection<string> triggers,
        CancellationToken cancellationToken)
    {
        if (triggers.Count == 0)
        {
            return;
        }

        await _schema.ResumeTriggersAsync(session, null, table, triggers, cancellationToken);
        var names = new HashSet<string>(triggers.Select(name => table + "." + name), StringComparer.OrdinalIgnoreCase);
        var pending = await _journal.ReadPendingSchemaChangesAsync(session, runId, IndexChangeKinds, cancellationToken);
        foreach (var change in pending)
        {
            if (string.Equals(change.ChangeKind, TriggerHoldChangeKind, StringComparison.OrdinalIgnoreCase)
                && names.Contains(change.ObjectName))
            {
                await _journal.MarkSchemaChangeRevertedAsync(session, change.Id, cancellationToken);
            }
        }
    }

    private async Task<long> RunStepAsync(
        ICleanupDbSession session,
        SchemaIntrospectionResult introspection,
        Guid runId,
        CleanupPlanStep step,
        Guid? supervisor,
        Guid? supervisorUnit,
        Guid? ownCompany,
        long planned,
        CleanupProfile profile,
        bool suspendTriggers,
        IReadOnlyCollection<string> holdBackTriggers,
        HashSet<string> holdingBack,
        HashSet<string> partitioned,
        HashSet<string> aligned,
        HashSet<string> carriedWhole,
        CancellationToken cancellationToken)
    {
        long affected = 0;

        string heldBack = holdingBack.Contains(KeepPrefix + step.Table)
            ? $"NOT EXISTS (SELECT 1 FROM {Quote(KeepPrefix + step.Table)} h WHERE h.Id = t.Id)"
            : string.Empty;
        var choice = CleanupMethodCatalogue.Default.Choose(new CleanupMethodContext(
            step,
            profile,
            introspection,
            heldBack.Length > 0,
            ProtectedIds(profile, step.Table).Count > 0 || CascadeOnlyScope(profile, step.Table).ProtectedIds.Count > 0,
            introspection.Triggers.Any(trigger => string.Equals(trigger.Table, step.Table, StringComparison.OrdinalIgnoreCase) && trigger.FiresOnDelete && !trigger.IsDisabled),
            heldBack.Length > 0 ? await _sets.CountSetAsync(session, CleanupSetKind.Keep, step.Table, cancellationToken) : 0,
            KeysPointingAt(introspection, step.Table).Count,
            RowsInChildTablesOf(introspection, step.Table),
            !await _schema.HasGeneratedColumnsAsync(session, step.Table, cancellationToken),
            (await _schema.ReadNonClusteredIndexNamesAsync(session, step.Table, cancellationToken)).Count,
            partitioned.Contains(step.Table),
            aligned.Contains(step.Table),
            planned));
        if (choice.Chosen.Strategy == CleanupStrategy.ReloadSurvivors)
        {
            long carried = await ReloadSurvivorsAsync(session, runId, step, planned, choice, false, cancellationToken);
            if (carried >= 0)
            {
                return carried;
            }
        }

        if (choice.Chosen.Strategy == CleanupStrategy.Truncate && !partitioned.Contains(step.Table))
        {
            long standing = await _data.CountRowsAsync(session, step.Table, cancellationToken);
            try
            {
                await _schema.RunSchemaScriptAsync(session, $"TRUNCATE TABLE {Quote(step.Table)};", cancellationToken);
                await _journal.MarkStepAsync(session, null, runId, step.Order, "done", planned, standing, "emptied in one operation", cancellationToken);
                return standing;
            }
            catch (Exception refused) when (_errors.Classify(refused) != CleanupDbFailure.NotFromDatabase)
            {
                await _journal.AppendRunLogAsync(session, runId, new List<string>
                {
                    $"step {step.Order} {step.Table}: {choice.Chosen.Method} was refused by the server and the rows are deleted in batches instead: {refused.Message}"
                }, cancellationToken);
            }
        }
        if (step.Action == CleanupAction.DeleteAllRows && !step.UsesStaging)
        {
            var plainConditions = new List<string>();
            if (heldBack.Length > 0)
            {
                plainConditions.Add(heldBack);
            }

            var plainScope = CascadeOnlyScope(profile, step.Table);
            bool plainExcludeKeep = heldBack.Length > 0;
            while (true)
            {
                var plainSession = session;
                await using var plainTransaction = await plainSession.BeginTransactionAsync(cancellationToken);
                long plainBatch = await _data.DeleteBatchAsync(plainSession, plainTransaction, step.Table, plainScope, plainExcludeKeep, BatchSizeFor(introspection, step.Table, BatchSize), cancellationToken);
                affected += plainBatch;
                await _journal.MarkStepAsync(plainSession, plainTransaction, runId, step.Order, plainBatch == 0 ? "done" : "running", planned, affected, null, cancellationToken);
                await plainTransaction.CommitAsync(cancellationToken);
                if (plainBatch == 0)
                {
                    break;
                }
            }
            return affected;
        }

        if (step.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows or CleanupAction.DeleteOrphans)
        {
            string staging = step.UsesStaging
                ? StagingPrefix + step.Table
                : StagingPrefix + step.ParentTable;
            string joinColumn = step.UsesStaging ? "Id" : step.Column ?? "Id";
            if (!step.UsesStaging && (step.Column is null || step.ParentTable is null))
            {
                return 0;
            }

            var keptParents = step.Table.StartsWith("Sys", StringComparison.OrdinalIgnoreCase) && step.Column is not null && step.ParentTable is not null
                ? KeptRowIds(profile, step.ParentTable)
                : new List<string>();
            int? batchSize = step.Strategy == CleanupStrategy.SingleStatement && step.SelfReferenceColumn is null ? null : BatchSizeFor(introspection, step.Table, BatchSize);

            var request = new CleanupDeleteBySetRequest(
                step.Table,
                staging,
                joinColumn,
                CascadeOnlyScope(profile, step.Table),
                heldBack.Length > 0,
                step.SelfReferenceColumn,
                keptParents.Count > 0 ? step.Column : null,
                keptParents,
                batchSize);
            var heldTriggers = await HoldBackContentTriggersAsync(session, runId, step.Table, holdBackTriggers, cancellationToken);
            var takenOff = choice.Chosen.Strategy == CleanupStrategy.BatchedDeleteWithoutIndexes
                ? await TakeIndexesOffAsync(session, runId, step.Table, cancellationToken)
                : new List<string>();
            try
            {
                while (true)
                {
                    var setSession = session;
                    await using var transaction = await setSession.BeginTransactionAsync(cancellationToken);
                    long batch = await _data.DeleteBatchBySetAsync(setSession, transaction, request, cancellationToken);
                    affected += batch;
                    await _journal.MarkStepAsync(setSession, transaction, runId, step.Order, batch == 0 ? "done" : "running", planned, affected, batch == 0 ? choice.Explain() : null, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    if (batch == 0)
                    {
                        break;
                    }
                }
            }
            finally
            {
                await ReleaseContentTriggersAsync(session, runId, step.Table, heldTriggers, cancellationToken);
                await PutIndexesBackAsync(session, runId, step.Table, takenOff, cancellationToken);
            }

            return affected;
        }

        if (step.Action is CleanupAction.ClearOrphanReference or CleanupAction.RepointOrphanAuthor)
        {
            if (step.Column is null || step.ParentTable is null)
            {
                return 0;
            }

            Guid? author = step.Action == CleanupAction.RepointOrphanAuthor
                ? RepointTarget(profile, step.ParentTable) ?? supervisor
                : null;
            var clearSession = session;
            await using var clearTransaction = await clearSession.BeginTransactionAsync(cancellationToken);
            var clearSuspended = suspendTriggers && step.Action == CleanupAction.RepointOrphanAuthor
                ? await _schema.SuspendUpdateTriggersAsync(clearSession, clearTransaction, step.Table, cancellationToken)
                : new List<string>();
            affected = await _data.ClearDanglingReferenceAsync(clearSession, clearTransaction, step.Table, step.Column, step.ParentTable, author, step.FilterColumn, step.FilterValue, cancellationToken);
            await _schema.ResumeTriggersAsync(clearSession, clearTransaction, step.Table, clearSuspended, cancellationToken);
            await _journal.MarkStepAsync(clearSession, clearTransaction, runId, step.Order, "done", planned, affected, null, cancellationToken);
            await clearTransaction.CommitAsync(cancellationToken);
            return affected;
        }

        if (step.Action is CleanupAction.CollectOwnedRows or CleanupAction.CollectOwnedHolderRows)
        {
            string ownedSetTable = step.Action == CleanupAction.CollectOwnedRows
                ? ReverseStagingPrefix + step.Table
                : ReverseStagingPrefix + (step.ParentTable ?? string.Empty);
            if (!await _schema.ObjectExistsAsync(session, ownedSetTable, cancellationToken))
            {
                await _journal.MarkStepAsync(session, null, runId, step.Order, "skipped", planned, 0, "the set of owned rows is gone", cancellationToken);
                return 0;
            }

            var holders = step.Action == CleanupAction.CollectOwnedRows
                ? introspection.ForeignKeys
                    .Where(fk => string.Equals(fk.ReferencedTable, step.Table, StringComparison.OrdinalIgnoreCase))
                    .Where(fk => !string.Equals(fk.ParentTable, step.Table, StringComparison.OrdinalIgnoreCase))
                    .Where(fk => !fk.IsDisabled)
                    .GroupBy(fk => fk.ParentTable + "." + fk.ParentColumn, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .Select(fk => new CleanupColumnRef(fk.ParentTable, fk.ParentColumn))
                    .ToList()
                : new List<CleanupColumnRef>();
            string ownedJoinColumn = step.Action == CleanupAction.CollectOwnedRows ? "Id" : step.Column!;
            var ownedSession = session;
            await using var ownedTransaction = await ownedSession.BeginTransactionAsync(cancellationToken);
            affected += await _data.DeleteJoinedWithSetAsync(ownedSession, ownedTransaction, step.Table, ownedSetTable, ownedJoinColumn, holders, cancellationToken);
            await _journal.MarkStepAsync(ownedSession, ownedTransaction, runId, step.Order, "done", planned, affected, null, cancellationToken);
            await ownedTransaction.CommitAsync(cancellationToken);
            return affected;
        }

        if (step.Action == CleanupAction.ReverseGarbageCollect)
        {
            var referencedBy = introspection.ForeignKeys
                .Where(fk => string.Equals(fk.ReferencedTable, step.Table, StringComparison.OrdinalIgnoreCase))
                .Where(fk => !fk.IsDisabled)
                .GroupBy(fk => fk.ParentTable + "." + fk.ParentColumn, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .Select(fk => new CleanupColumnRef(fk.ParentTable, fk.ParentColumn))
                .ToList();
            var reverseSession = session;
            await using var transaction = await reverseSession.BeginTransactionAsync(cancellationToken);
            affected = await _data.DeleteUnreferencedFromSetAsync(reverseSession, transaction, step.Table, ReverseStagingPrefix + step.Table, referencedBy, cancellationToken);
            await _journal.MarkStepAsync(reverseSession, transaction, runId, step.Order, "done", planned, affected, null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return affected;
        }

        if (step.Action == CleanupAction.CollectUnusedBlobs)
        {
            string filter = UnusedBlobFilter(introspection, step.Table, profile.UnusedBlobMinBytes);
            while (true)
            {
                long batch = await _data.DeleteBatchMatchingFilterAsync(session, step.Table, filter, BatchSize, cancellationToken);
                affected += batch;
                await _journal.MarkStepAsync(session, null, runId, step.Order, "running", planned, affected, null, cancellationToken);
                if (batch < BatchSize)
                {
                    break;
                }
            }

            await _journal.MarkStepAsync(session, null, runId, step.Order, "done", planned, affected, null, cancellationToken);
            return affected;
        }

        if (step.Action is CleanupAction.SetNull or CleanupAction.RepointToSupervisor)
        {
            if (step.Column is null || step.ParentTable is null)
            {
                return 0;
            }

            string parentStaging = StagingPrefix + step.ParentTable;
            if (!await _schema.ObjectExistsAsync(session, parentStaging, cancellationToken))
            {
                return 0;
            }

            Guid? chosen = RepointTarget(profile, step.ParentTable);
            Guid? replacement = chosen ?? supervisor;
            Guid? keepReplacement = chosen;
            if (chosen is null)
            {
                if (string.Equals(step.ParentTable, "SysAdminUnit", StringComparison.OrdinalIgnoreCase))
                {
                    replacement = supervisorUnit;
                    keepReplacement = supervisorUnit;
                }
                else if (string.Equals(step.ParentTable, AccountTable, StringComparison.OrdinalIgnoreCase))
                {
                    replacement = ownCompany;
                    keepReplacement = ownCompany;
                }
                else if (string.Equals(step.ParentTable, "Contact", StringComparison.OrdinalIgnoreCase))
                {
                    keepReplacement = supervisor;
                }
            }

            var setSession = session;
            await using var transaction = await setSession.BeginTransactionAsync(cancellationToken);
            var suspended = suspendTriggers && step.Action == CleanupAction.RepointToSupervisor
                ? await _schema.SuspendUpdateTriggersAsync(setSession, transaction, step.Table, cancellationToken)
                : new List<string>();
            var survivingIds = new List<string>();
            if (step.Action == CleanupAction.SetNull && keepReplacement is not null)
            {
                var kept = KeptRowIds(profile, step.Table);
                if (kept.Count > 0)
                {
                    survivingIds = kept;
                    affected += await _data.MoveReferenceOfKeptRowsAsync(setSession, transaction, step.Table, step.Column, parentStaging, kept, keepReplacement.Value, cancellationToken);
                }
            }

            Guid? value = step.Action == CleanupAction.SetNull ? null : replacement;
            affected += await _data.SetReferenceBySetAsync(setSession, transaction, step.Table, step.Column, parentStaging, value, survivingIds, keepReplacement, cancellationToken);
            await _schema.ResumeTriggersAsync(setSession, transaction, step.Table, suspended, cancellationToken);
            await _journal.MarkStepAsync(setSession, transaction, runId, step.Order, "done", planned, affected, null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return affected;
        }

        return 0;
    }

    private async Task<long> CountStagingAsync(
        ICleanupDbSession session,
        SchemaIntrospectionResult introspection,
        CleanupProfile profile,
        CleanupPlanStep step,
        HashSet<string> present,
        CancellationToken cancellationToken)
    {
        if (step.Action == CleanupAction.CollectUnusedBlobs)
        {
            return await _data.CountRowsMatchingBlobFilterAsync(session, step.Table, UnusedBlobFilter(introspection, step.Table, profile.UnusedBlobMinBytes), cancellationToken);
        }

        if (step.Action == CleanupAction.DeleteAllRows && !step.UsesStaging)
        {
            return await _data.CountRowsAsync(session, step.Table, cancellationToken);
        }

        if (!step.UsesStaging && step.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows)
        {
            if (step.Column is null || step.ParentTable is null)
            {
                return 0;
            }
            string parentSet = StagingPrefix + step.ParentTable;
            if (!present.Contains(parentSet))
            {
                return 0;
            }
            return await _data.CountRowsJoinedWithSetAsync(session, step.Table, step.Column, CleanupSetKind.Staging, step.ParentTable, step.FilterColumn, step.FilterValue, cancellationToken);
        }

        string staging = step.Action switch
        {
            CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows or CleanupAction.DeleteOrphans => StagingPrefix + step.Table,
            CleanupAction.ReverseGarbageCollect or CleanupAction.CollectOwnedRows => ReverseStagingPrefix + step.Table,
            CleanupAction.CollectOwnedHolderRows => ReverseStagingPrefix + (step.ParentTable ?? string.Empty),
            _ => StagingPrefix + (step.ParentTable ?? string.Empty)
        };

        if (string.IsNullOrEmpty(staging) || !present.Contains(staging))
        {
            return 0;
        }

        if (step.Action is CleanupAction.SetNull or CleanupAction.RepointToSupervisor or CleanupAction.CollectOwnedHolderRows)
        {
            if (step.Column is null)
            {
                return 0;
            }
            return await _data.CountRowsJoinedWithSetNameAsync(session, step.Table, step.Column, staging, cancellationToken);
        }

        return await _data.CountSetRowsAsync(session, staging, cancellationToken);
    }

    private async Task<List<CleanupInvariantResult>> VerifyAsync(
        ICleanupDbSession session,
        CleanupPlan plan,
        CleanupSnapshot before,
        CleanupSnapshot after,
        bool dryRun,
        CleanupProfile profile,
        CancellationToken cancellationToken)
    {
        var results = new List<CleanupInvariantResult>
        {
            new("I1 unfinished process state",
                dryRun || profile.EmptyStateTables || before.ProcessStateRows == after.ProcessStateRows,
                profile.EmptyStateTables
                    ? $"the profile empties process state, so the count is reported rather than required: before {before.ProcessStateRows}"
                    : $"SysProcessData row count unchanged ({before.ProcessStateRows})",
                $"{after.ProcessStateRows} after the run"),
            new("I2 schema identical to the snapshot",
                string.Equals(before.Fingerprint, after.Fingerprint, StringComparison.OrdinalIgnoreCase),
                "foreign keys, their actions and trusted state plus the enabled trigger set match",
                string.Equals(before.Fingerprint, after.Fingerprint, StringComparison.OrdinalIgnoreCase) ? "identical" : "fingerprint differs"),
            new("I3 no new orphans by foreign key",
                after.Orphans <= before.Orphans,
                profile.CountOrphansAroundTheRun
                    ? $"orphan rows do not grow, counted across every foreign key including the disabled ones and across references resolved from platform metadata (before {before.Orphans})"
                    : "not checked: counting the rows left pointing at nothing is turned off for this run, so nothing is known about their number",
                profile.CountOrphansAroundTheRun ? $"{after.Orphans} after the run" : "not counted")
        };

        long leftovers = 0;
        var tables = plan.Steps
            .Where(s => s.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows)
            .Where(s => s.UsesStaging)
            .Select(s => s.Table)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var table in tables)
        {
            string staging = StagingPrefix + table;
            if (!await _schema.ObjectExistsAsync(session, staging, cancellationToken))
            {
                continue;
            }
            leftovers += await _data.CountStagedRowsLeftAsync(
                session,
                table,
                staging,
                CascadeOnlyExclusion(profile, table, "t"),
                cancellationToken);
        }

        results.Add(dryRun
            ? new CleanupInvariantResult(
                "I4 deleted set matches the plan",
                true,
                "not checked in a dry run: nothing was deleted",
                $"{leftovers} rows are marked for deletion and still present, which is the expected dry run state")
            : new CleanupInvariantResult(
                "I4 deleted set matches the plan",
                leftovers == 0,
                "no row that the plan marked for deletion is still present",
                leftovers == 0 ? "every marked row is gone" : $"{leftovers} marked rows are still present"));

        return results;
    }

    private static List<CleanupOrphanProbe> BuildOrphanProbes(SchemaIntrospectionResult introspection)
    {
        var tables = new HashSet<string>(introspection.Tables.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        var withId = new HashSet<string>(introspection.Tables.Where(t => t.HasIdColumn).Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        var probes = new Dictionary<string, CleanupOrphanProbe>(StringComparer.OrdinalIgnoreCase);

        foreach (var fk in introspection.ForeignKeys)
        {
            if (string.Equals(fk.ParentTable, fk.ReferencedTable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string key = fk.ParentTable + "." + fk.ParentColumn;
            probes[key] = new CleanupOrphanProbe(fk.ParentTable, fk.ParentColumn, fk.ReferencedTable, fk.ReferencedColumn, fk.IsDisabled ? "disabled foreign key" : "foreign key");
        }

        foreach (var pair in introspection.PolymorphicPairs)
        {
            foreach (var target in pair.Targets)
            {
                if (!tables.Contains(target.SchemaName)
                    || !withId.Contains(target.SchemaName)
                    || string.Equals(pair.Table, target.SchemaName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string discriminator = pair.SchemaColumnHoldsName ? target.SchemaName : target.SchemaUId;
                if (discriminator.Length == 0)
                {
                    continue;
                }

                string polymorphicKey = pair.Table + "." + pair.IdColumn + "[" + discriminator + "]";
                if (probes.ContainsKey(polymorphicKey))
                {
                    continue;
                }
                probes[polymorphicKey] = new CleanupOrphanProbe(pair.Table, pair.IdColumn, target.SchemaName, "Id", "polymorphic reference", pair.SchemaColumn, discriminator);
            }
        }

        foreach (var column in introspection.GuidColumns)
        {
            if (column.Resolution is GuidColumnResolution.ForeignKey or GuidColumnResolution.Unresolved or GuidColumnResolution.PolymorphicPair)
            {
                continue;
            }
            if (column.ReferencedTable is null
                || !tables.Contains(column.ReferencedTable)
                || !withId.Contains(column.ReferencedTable)
                || string.Equals(column.Table, column.ReferencedTable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string key = column.Table + "." + column.Column;
            if (probes.ContainsKey(key))
            {
                continue;
            }
            probes[key] = new CleanupOrphanProbe(column.Table, column.Column, column.ReferencedTable, "Id", "reference without a foreign key");
        }

        return probes.Values.ToList();
    }

    private async Task<CleanupSnapshot> SnapshotAsync(ICleanupDbSession session, string connectionString, List<CleanupOrphanProbe> probes, int lanes, Guid runId, string what, CancellationToken cancellationToken)
    {
        string fingerprint = await _schema.ReadFingerprintAsync(session, cancellationToken);
        long processRows = 0;
        if (await _schema.ObjectExistsAsync(session, "SysProcessData", cancellationToken))
        {
            processRows = await _data.CountRowsAsync(session, "SysProcessData", cancellationToken);
        }

        long orphans = await CountOrphansAsync(connectionString, probes, lanes, runId, what, cancellationToken);
        long totalRows = await _data.CountMeasuredRowsAsync(session, cancellationToken);
        return new CleanupSnapshot(fingerprint, processRows, orphans, totalRows);
    }

    private async Task<long> CountOrphansAsync(string connectionString, List<CleanupOrphanProbe> probes, int lanes, Guid runId, string what, CancellationToken cancellationToken)
    {
        if (probes.Count == 0)
        {
            return 0;
        }

        var batches = new List<List<CleanupOrphanProbe>>();
        for (int start = 0; start < probes.Count; start += OrphanProbeBatch)
        {
            batches.Add(probes.GetRange(start, Math.Min(OrphanProbeBatch, probes.Count - start)));
        }

        long total = 0;
        int next = -1;
        int done = 0;
        int laneCount = Math.Min(lanes < 1 ? 1 : lanes, batches.Count);
        var workers = new List<Task>(laneCount);
        for (int lane = 0; lane < laneCount; lane++)
        {
            workers.Add(Task.Run(async () =>
            {
                await using var laneSession = await _sessions.OpenAsync(connectionString, cancellationToken);
                while (true)
                {
                    int index = Interlocked.Increment(ref next);
                    if (index >= batches.Count)
                    {
                        break;
                    }
                    long counted = await _data.CountOrphansAsync(laneSession, batches[index], cancellationToken);
                    Interlocked.Add(ref total, counted);
                    int finished = Interlocked.Increment(ref done);
                    if (runId != Guid.Empty)
                    {
                        await _journal.SetPhaseAsync(
                            laneSession,
                            runId,
                            $"{what}: {finished:N0} of {batches.Count:N0} check(s) done",
                            cancellationToken);
                    }
                }
            }, cancellationToken));
        }

        await Task.WhenAll(workers);
        return total;
    }




    private static Guid? RepointTarget(CleanupProfile profile, string? parentTable)
    {
        if (parentTable is null || profile.RepointTargets is null)
        {
            return null;
        }

        if (!profile.RepointTargets.TryGetValue(parentTable, out var raw) || !Guid.TryParse(raw, out var id))
        {
            return null;
        }

        return KeptRowIds(profile, parentTable).Contains(id.ToString(), StringComparer.OrdinalIgnoreCase) ? id : null;
    }

    private static IReadOnlyList<string> TablesWithoutRepointTarget(CleanupPlan plan, CleanupProfile profile)
    {
        var missing = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (plan.MissingRepointTargets is not null)
        {
            foreach (var table in plan.MissingRepointTargets)
            {
                missing.Add(table);
            }
        }

        foreach (var step in plan.Steps)
        {
            if (step.Action is not (CleanupAction.RepointToSupervisor or CleanupAction.RepointOrphanAuthor) || step.ParentTable is null)
            {
                continue;
            }

            if (RepointTarget(profile, step.ParentTable) is not null)
            {
                continue;
            }

            if (KeptRowIds(profile, step.ParentTable).Count > 0)
            {
                missing.Add(step.ParentTable);
            }
        }

        return missing.ToList();
    }










    private sealed record CleanupResumeState(
        string Fingerprint,
        int StepCount,
        CleanupSnapshot Before,
        HashSet<int> FinishedSteps,
        long Materialized,
        CleanupPlan Plan,
        CleanupProfile Profile,
        bool MaterializationFinished);





    private async Task SuspendHeavyCascadesAsync(
        ICleanupDbSession session,
        SchemaIntrospectionResult introspection,
        Guid runId,
        CleanupPlan plan,
        HashSet<int> alreadyDone,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in plan.Steps)
        {
            if (alreadyDone.Contains(step.Order))
            {
                continue;
            }

            if (step.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows
                or CleanupAction.DeleteOrphans or CleanupAction.ReverseGarbageCollect)
            {
                targets.Add(step.Table);
            }
        }

        if (targets.Count == 0)
        {
            return;
        }

        var suspendable = new List<CleanupForeignKeyInfo>();
        var uncovered = new List<string>();
        foreach (string target in targets)
        {
            var cascades = introspection.ForeignKeys
                .Where(key => string.Equals(key.ReferencedTable, target, StringComparison.OrdinalIgnoreCase)
                    && !key.IsSelfReference
                    && !key.IsDisabled
                    && (string.Equals(key.DeleteAction, "CASCADE", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(key.DeleteAction, "NO_ACTION", StringComparison.OrdinalIgnoreCase)))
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

        var watch = System.Diagnostics.Stopwatch.StartNew();
        int suspended = 0;
        var failures = new List<string>();
        foreach (var key in suspendable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _journal.SetPhaseAsync(
                session,
                runId,
                $"suspending cascade {suspended + failures.Count + 1} of {suspendable.Count}: {key.ParentTable}.{key.Name}",
                cancellationToken);
            try
            {
                await _schema.SuspendForeignKeyAsync(session, key.ParentTable, key.Name, cancellationToken);
                suspended++;
                await _journal.RecordSchemaChangeAsync(
                    session,
                    runId,
                    key.ParentTable + "." + key.Name,
                    CascadeSuspendChangeKind,
                    key.IsNotTrusted
                        ? $"ALTER TABLE {Quote(key.ParentTable)} CHECK CONSTRAINT {Quote(key.Name)};"
                        : $"ALTER TABLE {Quote(key.ParentTable)} WITH CHECK CHECK CONSTRAINT {Quote(key.Name)};",
                    cancellationToken);
            }
            catch (Exception ex) when (_errors.Classify(ex) != CleanupDbFailure.NotFromDatabase)
            {
                failures.Add($"{key.ParentTable}.{key.Name}: {ex.Message}");
            }
        }
        watch.Stop();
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

    private async Task RestoreDisabledIndexesAsync(
        ICleanupDbSession session,
        Guid runId,
        CleanupPlan plan,
        HashSet<int> alreadyDone,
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
        var watch = System.Diagnostics.Stopwatch.StartNew();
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
                await _schema.EnableIndexAsync(session, candidate.Table, candidate.Index, cancellationToken);
                rebuilt++;
                await _journal.RecordSchemaChangeAsync(
                    session,
                    runId,
                    candidate.Table + "." + candidate.Index,
                    IndexRestoreChangeKind,
                    $"ALTER INDEX {Quote(candidate.Index)} ON {Quote(candidate.Table)} DISABLE;",
                    cancellationToken);
            }
            catch (Exception ex) when (_errors.Classify(ex) != CleanupDbFailure.NotFromDatabase)
            {
                failures.Add($"{candidate.Table}.{candidate.Index}: {ex.Message}");
            }
        }
        watch.Stop();
        await _journal.SetPhaseAsync(session, runId, string.Empty, cancellationToken);

        notes.Add($"the cleanup rebuilt {rebuilt} disabled index(es) that the remaining steps search by, in {watch.Elapsed.TotalMinutes:F1} minute(s). A step that filters by a column whose index is disabled scans the whole table instead of seeking");
        if (failures.Count > 0)
        {
            notes.Add($"{failures.Count} disabled index(es) could not be rebuilt and stay disabled, so their steps still scan: " + string.Join("; ", failures.Take(5)));
        }
    }

    private async Task RebuildEmptyFilteredIndexesAsync(
        ICleanupDbSession session,
        Guid runId,
        CleanupPlan plan,
        HashSet<int> alreadyDone,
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
        var watch = System.Diagnostics.Stopwatch.StartNew();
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
                string? script = await _schema.BuildIndexWithoutFilterScriptAsync(session, candidate.Table, candidate.Index, cancellationToken);
                if (script is null)
                {
                    failures.Add($"{candidate.Table}.{candidate.Index}: its definition could not be read");
                    continue;
                }
                await _schema.RunSchemaScriptAsync(session, script, cancellationToken);
                rebuilt++;
                await _journal.RecordSchemaChangeAsync(
                    session,
                    runId,
                    candidate.Table + "." + candidate.Index,
                    IndexUnfilterChangeKind,
                    BuildRefilterIndexScript(script, candidate.Filter),
                    cancellationToken);
            }
            catch (Exception ex) when (_errors.Classify(ex) != CleanupDbFailure.NotFromDatabase)
            {
                failures.Add($"{candidate.Table}.{candidate.Index}: {ex.Message}");
            }
        }
        watch.Stop();
        await _journal.SetPhaseAsync(session, runId, string.Empty, cancellationToken);

        notes.Add($"the cleanup rebuilt {rebuilt} index(es) without a filter that no row can satisfy, in {watch.Elapsed.TotalMinutes:F1} minute(s). Such an index counts as enabled and holds nothing, so a step searching by its column reads the whole table");
        if (failures.Count > 0)
        {
            notes.Add($"{failures.Count} index(es) keep their unsatisfiable filter and hold nothing, so their steps still scan: " + string.Join("; ", failures.Take(5)));
        }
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


    private static string BuildRefilterIndexScript(string script, string filter)
    {
        int with = script.LastIndexOf(" WITH (", StringComparison.OrdinalIgnoreCase);
        if (with < 0)
        {
            return script + " WHERE " + filter + ";";
        }
        return script[..with] + " WHERE " + filter + script[with..] + ";";
    }

    private async Task RevertClosedRunIndexChangesAsync(
        ICleanupDbSession session,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var stale = await _journal.ReadRunsWithPendingSchemaChangesAsync(session, true, cancellationToken);
        foreach (var runId in stale)
        {
            notes.Add($"run {runId} ended without returning the indexes it had borrowed, so they are returned now before this run starts");
            await RevertIndexChangesAsync(session, runId, notes, cancellationToken);
        }
    }

    public async Task<string?> WhyRunCannotContinueAsync(string connectionString, Guid runId, CancellationToken cancellationToken)
    {
        if (runId == Guid.Empty)
        {
            return "the database holds no run to continue";
        }

        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        var carried = await _journal.ReadPlanOfRunAsync(session, runId, cancellationToken);
        if (carried is null || carried.Before.Fingerprint.Length == 0)
        {
            return "it stopped before the database was measured, so it holds nothing to carry on from";
        }

        string live = await _schema.ReadFingerprintAsync(session, cancellationToken);
        if (!string.Equals(carried.Fingerprint, live, StringComparison.OrdinalIgnoreCase))
        {
            return "the schema changed after it was prepared, so its step list no longer matches this database";
        }

        return null;
    }

    public async Task<string?> DescribeTransactionLogRiskAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        return await DescribeTransactionLogRiskAsync(session, cancellationToken);
    }

    private async Task<string?> DescribeTransactionLogRiskAsync(ICleanupDbSession session, CancellationToken cancellationToken)
    {
        string? model = await _schema.ReadRecoveryModelAsync(session, cancellationToken);
        if (model is null || string.Equals(model, "SIMPLE", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return $"{session.Database} keeps its transaction log in {model.ToUpperInvariant()} recovery: every row this cleanup deletes stays in the log until a log backup takes it out. A cleanup of this size fills the log and stops halfway unless log backups run for the whole time it runs. In SIMPLE recovery the log reuses its own space and this cannot happen";
    }

    public async Task<string?> DescribeBorrowedSchemaAsync(string connectionString, Guid runId, CancellationToken cancellationToken)
    {
        if (runId == Guid.Empty)
        {
            return null;
        }

        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        if (!await _schema.ObjectExistsAsync(session, "_ch_cleanup_schema_change", cancellationToken))
        {
            return null;
        }

        var counted = await _journal.CountPendingSchemaChangesByKindAsync(session, runId, cancellationToken);
        if (counted.Count == 0)
        {
            return null;
        }

        var parts = new List<string>();
        long indexes = Total(counted, IndexRestoreChangeKind) + Total(counted, IndexUnfilterChangeKind);
        if (indexes > 0)
        {
            parts.Add($"{indexes:N0} index(es) are still dropped or rebuilt without their condition");
        }

        long cascades = Total(counted, CascadeSuspendChangeKind);
        if (cascades > 0)
        {
            parts.Add($"{cascades:N0} delete trigger(s) are still disabled, so deleting a record in the application leaves the rows it should have taken with it");
        }

        long triggers = Total(counted, TriggerHoldChangeKind);
        if (triggers > 0)
        {
            parts.Add($"{triggers:N0} update trigger(s) are still held");
        }

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private static long Total(IReadOnlyDictionary<string, long> counted, string kind)
    {
        return counted.TryGetValue(kind, out long found) ? found : 0;
    }

    private async Task RevertIndexChangesAsync(
        ICleanupDbSession session,
        Guid runId,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var pending = await _journal.ReadPendingSchemaChangesAsync(
            session,
            runId,
            RevertableChangeKinds,
            cancellationToken);
        if (pending.Count == 0)
        {
            return;
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        int reverted = 0;
        var failures = new List<string>();
        foreach (var change in pending)
        {
            await _journal.SetPhaseAsync(
                session,
                runId,
                $"returning index {reverted + failures.Count + 1} of {pending.Count} to the state it was found in: {change.ObjectName}",
                cancellationToken);
            try
            {
                await _schema.RunSchemaScriptAsync(session, change.RevertScript, cancellationToken);
                await _journal.MarkSchemaChangeRevertedAsync(session, change.Id, cancellationToken);
                reverted++;
            }
            catch (Exception ex) when (_errors.Classify(ex) != CleanupDbFailure.NotFromDatabase)
            {
                failures.Add($"{change.ObjectName}: {ex.Message}");
            }
        }
        watch.Stop();
        await _journal.SetPhaseAsync(session, runId, string.Empty, cancellationToken);

        notes.Add($"the cleanup returned {reverted} index(es) to the state it found them in, in {watch.Elapsed.TotalMinutes:F1} minute(s): a run changes an index only while it searches by it and leaves the database configured as its owner configured it");
        if (failures.Count > 0)
        {
            notes.Add($"{failures.Count} index(es) could not be returned to their original state and stay as the run left them, with their revert script kept in _ch_cleanup_schema_change: " + string.Join("; ", failures.Take(5)));
        }
    }


    private static Dictionary<(string Table, string Column), long> BuildWantedIndexKeys(
        CleanupPlan plan,
        HashSet<int> alreadyDone)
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






    private static string UnusedBlobFilter(SchemaIntrospectionResult introspection, string table, long minBytes)
    {
        var holders = introspection.ForeignKeys
            .Where(fk => string.Equals(fk.ReferencedTable, table, StringComparison.OrdinalIgnoreCase))
            .Where(fk => !fk.IsDisabled)
            .GroupBy(fk => fk.ParentTable + "." + fk.ParentColumn, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Select(fk => "SELECT " + Quote(fk.ParentColumn) + " AS Id FROM " + Quote(fk.ParentTable) + " WHERE " + Quote(fk.ParentColumn) + " IS NOT NULL")
            .ToList();
        string unreferenced = holders.Count == 0
            ? string.Empty
            : " AND NOT EXISTS (SELECT 1 FROM (" + string.Join(" UNION ALL ", holders) + ") refs WHERE refs.Id = t.Id)";
        return $"WHERE t.HasRef = 0 AND DATALENGTH(t.[Data]) > {minBytes}{unreferenced}";
    }






    private const int TransientRetries = 5;

    private const int ReferenceConflictReleases = 8;

    private async Task<string?> DropFiltersReachedByTriggersAsync(
        ICleanupDbSession session,
        Guid runId,
        string table,
        CancellationToken cancellationToken)
    {
        var reached = await _schema.ReadFilteredIndexesReachedByTriggersAsync(session, table, cancellationToken);
        if (reached.Count == 0)
        {
            return null;
        }

        var dropped = new List<string>();
        foreach (var index in reached)
        {
            string? script = await _schema.BuildIndexWithoutFilterScriptAsync(session, index.Table, index.Index, cancellationToken);
            if (script is null)
            {
                continue;
            }

            await _journal.RecordSchemaChangeAsync(
                session,
                runId,
                index.Table + "." + index.Index,
                IndexUnfilterChangeKind,
                BuildRefilterIndexScript(script, index.Filter),
                cancellationToken);
            await _schema.RunSchemaScriptAsync(session, script, cancellationToken);
            dropped.Add(index.Table + "." + index.Index);
        }

        if (dropped.Count == 0)
        {
            return null;
        }

        return string.Join(", ", dropped);
    }

    private async Task<string?> ReleaseConflictingReferenceAsync(
        ICleanupDbSession session,
        CleanupPlanStep step,
        string constraint,
        CancellationToken cancellationToken)
    {
        var end = await _schema.ReadForeignKeyEndAsync(session, constraint, cancellationToken);
        if (end is null || end.ColumnCount != 1)
        {
            return null;
        }

        if (!string.Equals(end.ParentTable, step.Table, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.Equals(end.ChildTable, step.Table, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!await _sets.SetExistsAsync(session, CleanupSetKind.Staging, step.Table, cancellationToken))
        {
            return null;
        }

        bool excludeKeep = await _sets.SetExistsAsync(session, CleanupSetKind.Keep, end.ChildTable, cancellationToken);
        long released = await _sets.DeleteRowsHoldingParentAsync(session, end.ChildTable, end.ChildColumn, step.Table, excludeKeep, cancellationToken);
        if (released == 0)
        {
            return null;
        }

        return $"{released:N0} row(s) of {end.ChildTable} that pointed at it through {end.ChildColumn}";
    }



    private static string StructuralKeepPredicate(string table, string alias)
    {
        if (string.Equals(table, "SysAdminUnit", StringComparison.OrdinalIgnoreCase))
        {
            return $" AND {alias}.SysAdminUnitTypeValue IN ({AccountUnitTypes})";
        }

        return string.Empty;
    }

    private async Task<Guid?> ReadOwnCompanyAsync(ICleanupDbSession session, CleanupProfile profile, CancellationToken cancellationToken)
    {
        if (!await _schema.ObjectExistsAsync(session, AccountTable, cancellationToken))
        {
            return null;
        }

        return await _data.ReadOwnCompanyAccountAsync(session, KeptRowIds(profile, AccountTable), cancellationToken);
    }

    private static CleanupKeepScope CascadeOnlyScope(CleanupProfile profile, string table)
    {
        var spared = new List<string>(AlwaysKeptIds(table));
        if (profile.KeepRecordDropDataIds.TryGetValue(table, out var ids))
        {
            spared.AddRange(ids);
        }

        var unique = spared.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var types = string.Equals(table, "SysAdminUnit", StringComparison.OrdinalIgnoreCase)
            ? AccountUnitTypes.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList()
            : null;
        return new CleanupKeepScope(unique, types);
    }

    private static CleanupKeepScope KeepScopeOf(CleanupProfile profile, string table)
    {
        var ids = ProtectedIds(profile, table);
        var types = string.Equals(table, "SysAdminUnit", StringComparison.OrdinalIgnoreCase)
            ? AccountUnitTypes.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList()
            : null;
        return new CleanupKeepScope(ids, types);
    }

    private static string Quote(string identifier)
    {
        return "[" + identifier.Replace("]", "]]") + "]";
    }


    
    private sealed class RunHeartbeat : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly ICleanupSessionFactory _sessions;
        private readonly ICleanupJournalRepository _journal;
        private readonly ICleanupSchemaRepository _schema;
        private readonly ICleanupDbErrors _errors;
        private readonly string _connectionString;
        private readonly Guid _runId;
        private readonly int _databaseSessionId;
        private readonly Task _loop;
        private string? _failure;
        private CleanupCurrentStep? _step;
        private volatile bool _cancelling;

        public RunHeartbeat(ICleanupSessionFactory sessions, ICleanupJournalRepository journal, ICleanupSchemaRepository schema, ICleanupDbErrors errors, string connectionString, Guid runId, int databaseSessionId)
        {
            _sessions = sessions;
            _journal = journal;
            _schema = schema;
            _errors = errors;
            _connectionString = connectionString;
            _runId = runId;
            _databaseSessionId = databaseSessionId;
            _loop = BeatAsync(connectionString, runId);
        }

        public string? Failure => _failure;

        public void OnStep(CleanupPlanStep step)
        {
            _step = new CleanupCurrentStep(step.Order, step.Table, step.Action.ToString());
        }

        public void OnCancelling()
        {
            _cancelling = true;
        }

        private async Task BeatAsync(string connectionString, Guid runId)
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(_cancelling ? CancellingHeartbeatSeconds : HeartbeatSeconds), _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    await using var session = await _sessions.OpenAsync(connectionString, _stop.Token);
                    if (_cancelling)
                    {
                        double? progress = await _schema.ReadRollbackProgressAsync(session, _databaseSessionId, _stop.Token);
                        await _journal.SetPhaseAsync(session, runId, CancellingPhase(progress), _stop.Token);
                        continue;
                    }

                    await _journal.TouchHeartbeatAsync(session, runId, _step, _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (_errors.Classify(ex) != CleanupDbFailure.NotFromDatabase)
                {
                    _failure = ex.Message;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try
            {
                await _loop;
            }
            catch (OperationCanceledException)
            {
                _failure ??= "the heartbeat stopped with the run";
            }

            try
            {
                await using var session = await _sessions.OpenAsync(_connectionString, CancellationToken.None);
                await _journal.ClearHeartbeatAsync(session, _runId, CancellationToken.None);
            }
            catch (Exception ex) when (_errors.Classify(ex) != CleanupDbFailure.NotFromDatabase)
            {
                _failure ??= "the run stays marked as alive in the journal, and another cleanup has to wait for that mark to go stale: " + ex.Message;
            }

            _stop.Dispose();
        }
    }
}





