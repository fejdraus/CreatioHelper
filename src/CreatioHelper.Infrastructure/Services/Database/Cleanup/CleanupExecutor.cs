using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class CleanupExecutor : ICleanupExecutor
{
    private const int DefaultBatchSize = 100000;
    internal const long KeepShareRefusalFactor = 1000;
    internal const long KeepShareRefusalFloor = 50000;
    private const int OrphanProbeBatch = 25;
    private const int HeartbeatSeconds = 30;
    private const int CancellingHeartbeatSeconds = 5;
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(10);
    private const int RunCommandTimeout = 0;
    private const int ScreenCommandTimeout = 30;
    private const int DefaultOrphanProbeLanes = 4;
    internal const string AccountTable = "Account";
    private const string SupervisorUserId = CleanupKeepProtection.SupervisorUserId;
    private const string SupervisorContactId = CleanupKeepProtection.SupervisorContactId;
    private const string AccountUnitTypes = "4, 5";
    internal const string KeepPrefix = "_ch_keep_";
    internal const string KeepWithoutDataPrefix = "_ch_kwd_";
    internal const string KeepStage = "keep";
    private const string StayingRowsCheck = "I4 emptied tables hold the rows that stay";
    private const int TransientRetries = 5;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    private readonly IAppSettingsManager? _appSettings;
    private readonly ICleanupJournalRepository _journal;
    private readonly ICleanupSchemaRepository _schema;
    private readonly ICleanupSessionFactory _sessions;
    private readonly ICleanupWorkingSetRepository _sets;
    private readonly ICleanupDataRepository _data;
    private readonly ICleanupDbErrors _errors;
    private readonly ICleanupMaintenanceRepository _maintenance;
    private readonly CleanupBorrowedSchema _borrowed;
    private readonly CleanupLinks _links;

    public CleanupExecutor(IAppSettingsManager? appSettings, ICleanupJournalRepository journal, ICleanupSchemaRepository schema, ICleanupSessionFactory sessions, ICleanupWorkingSetRepository sets, ICleanupDataRepository data, ICleanupDbErrors errors, ICleanupMaintenanceRepository maintenance)
    {
        _appSettings = appSettings;
        _journal = journal;
        _schema = schema;
        _sessions = sessions;
        _sets = sets;
        _data = data;
        _errors = errors;
        _maintenance = maintenance;
        _borrowed = new CleanupBorrowedSchema(journal, schema, errors);
        _links = new CleanupLinks(journal, schema, data);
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
        CancellationToken cancellationToken,
        Action<string>? report = null)
    {
        var notes = new List<string>();
        var stepResults = new List<CleanupStepResult>();
        var invariants = new List<CleanupInvariantResult>();
        var started = DateTimeOffset.Now;

        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);

        CleanupRunResult Refuse(string status, string reason)
        {
            return new CleanupRunResult(Guid.Empty, session.Database, plan.ProfileName, dryRun, started, DateTimeOffset.Now,
                status, 0, 0, 0, 0, stepResults, invariants, [.. notes, reason]);
        }

        var executionEngine = session.Engine ?? CleanupEngineCapabilities.Unknown;
        if (CleanupToolCatalog.WhyUnsupported(executionEngine) is { } unsupportedEngine)
        {
            return Refuse(CleanupRunStatus.UnsupportedEngine, unsupportedEngine);
        }

        string? logRefusal = dryRun ? null : await DescribeTransactionLogRiskAsync(session, cancellationToken);
        if (logRefusal is not null && !await _journal.JournalExistsAsync(session, cancellationToken))
        {
            return Refuse(CleanupRunStatus.LogNotSimple, logRefusal);
        }

        await using var ownership = await _schema.TakeRunLockAsync(session, LockWait, notes.Add, cancellationToken);
        if (!ownership.Held)
        {
            return Refuse(CleanupRunStatus.DatabaseBusy, "another cleanup owns this database right now: it holds the cleanup lock, so starting a second one could run the same steps twice or remove the tables this one needs. Wait for it to finish");
        }

        await _journal.EnsureJournalAsync(session, cancellationToken);
        await _journal.EnsureResumeColumnsAsync(session, cancellationToken);
        await _journal.EnsureProgressColumnsAsync(session, cancellationToken);

        await _borrowed.ReturnOfClosedRunsAsync(session, notes, cancellationToken);

        var unfinished = await _journal.ReadUnfinishedRunAsync(session, cancellationToken);
        if (logRefusal is not null)
        {
            if (unfinished is null)
            {
                return Refuse(CleanupRunStatus.LogNotSimple, logRefusal);
            }

            notes.Add($"run {unfinished.Value} stopped halfway and cannot be carried on in this recovery model: it is closed as {CleanupRunStatus.LogNotSimple}, and the schema changes it made are put back. Rows it already deleted stay deleted; once the database is in SIMPLE recovery, build the plan again and start a new run");
            await _borrowed.ReturnAsync(session, unfinished.Value, notes, cancellationToken);
            notes.Add(await _sets.ReleaseAllSetsAsync(session, cancellationToken));
            await _journal.CancelUnfinishedStepsAsync(session, unfinished.Value, cancellationToken);
            await _journal.CloseRunAsync(session, unfinished.Value, CleanupRunStatus.LogNotSimple, cancellationToken);
            return new CleanupRunResult(unfinished.Value, session.Database, plan.ProfileName, dryRun, started, DateTimeOffset.Now,
                CleanupRunStatus.LogNotSimple, 0, 0, 0, 0, stepResults, invariants, [.. notes, logRefusal]);
        }


        string liveFingerprint = await _schema.ReadFingerprintAsync(session, cancellationToken);
        if (!string.Equals(liveFingerprint, plan.SchemaFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return Refuse(CleanupRunStatus.StalePlan, "the schema changed after the plan was built: run the planner again");
        }

        if (!string.IsNullOrWhiteSpace(plan.Database)
            && !string.Equals(plan.Database, session.Database, StringComparison.OrdinalIgnoreCase))
        {
            return Refuse(CleanupRunStatus.OtherDatabase, $"this plan was built for {plan.Database} and this connection opens {session.Database}: the decisions and the step list belong to the database they were built from, and two databases restored from one backup carry the same schema, so the fingerprint cannot tell them apart. Build the plan again for {session.Database}");
        }

        var withoutTarget = TablesWithoutRepointTarget(plan, profile);
        if (withoutTarget.Count > 0)
        {
            return Refuse(CleanupRunStatus.NoRepointTarget, "no kept record is marked as the target of the repoint for: " + string.Join(", ", withoutTarget) + ". References of surviving rows to deleted records of these tables would be emptied. Mark one kept record per table as the target, then build the plan again");
        }

        CleanupResumeState? carried = null;
        if (unfinished is not null)
        {
            carried = await _journal.ReadPlanOfRunAsync(session, unfinished.Value, cancellationToken);
            string? whyNot = WhyItCannotCarryOn(carried, liveFingerprint);
            if (whyNot is null && carried!.DryRun != dryRun)
            {
                if (dryRun)
                {
                    return Refuse(CleanupRunStatus.RunInProgress, $"run {unfinished.Value} of this database stopped halfway and waits to be carried on, and a dry run started now would close it. Carry it on or cancel it, then start the dry run");
                }

                whyNot = "it was a dry run, and a real run decides for itself";
            }

            if (whyNot is not null)
            {
                notes.Add($"run {unfinished.Value} cannot be continued: {whyNot}. It is closed and the cleanup starts a new one");
                await _borrowed.ReturnAsync(session, unfinished.Value, notes, cancellationToken);
                notes.Add(await _sets.ReleaseAllSetsAsync(session, cancellationToken));
                await _journal.CancelUnfinishedStepsAsync(session, unfinished.Value, cancellationToken);
                await _journal.CloseRunAsync(session, unfinished.Value, CleanupRunStatus.Cancelled, cancellationToken);
                carried = null;
            }
        }

        if (carried is null)
        {
            await _sets.ReleaseAllSetsAsync(session, cancellationToken);
        }
        else
        {
            plan = carried.Plan;
            profile = carried.Profile;
        }

        var probes = BuildOrphanProbes(introspection);

        int lanes = OrphanProbeLanes;
        var runId = carried is null ? Guid.NewGuid() : unfinished!.Value;
        if (carried is null)
        {
            await _journal.InsertRunAsync(session, runId, plan, profile, dryRun, cancellationToken);
        }

        string? logRisk = dryRun ? await DescribeTransactionLogRiskAsync(session, cancellationToken) : null;
        if (logRisk is not null)
        {
            logRisk = "WARNING: a real run of this plan is refused: " + logRisk;
            notes.Add(logRisk);
            await _journal.AppendRunLogAsync(session, runId, new List<string> { logRisk }, cancellationToken);
        }

        int databaseSessionId = await _schema.ReadSessionIdAsync(session, cancellationToken);
        await using var heartbeat = new RunHeartbeat(_sessions, _journal, _schema, _errors, session.ConnectionString, runId, databaseSessionId);
        using var stopNotice = cancellationToken.Register(heartbeat.OnCancelling);

        CleanupSnapshot before;
        var alreadyDone = new HashSet<int>();
        var asFound = introspection;
        if (carried is not null)
        {
            before = carried.Before;
            alreadyDone = carried.FinishedSteps;
            asFound = await AsItWasFoundAsync(session, runId, introspection, cancellationToken);
            notes.Add(carried.MaterializationFinished
                ? $"the cleanup carries on from what the database records: the plan and the decisions are restored from the journal of run {runId}, {alreadyDone.Count} of {plan.Steps.Count} step(s) are already marked done"
                : $"the cleanup carries on inside the preparation of run {runId}: the measurement and the step list are restored from the journal, and the preparation continues from there");
            await _journal.ResumeRunAsync(session, runId, cancellationToken);
        }
        else
        {
            await _journal.SetPhaseAsync(session, runId, "measuring the database before the run", cancellationToken);
            before = await SnapshotAsync(session, session.ConnectionString, probes, lanes, runId, "measuring the database before the run", cancellationToken);
            await _journal.SetPhaseAsync(session, runId, $"writing the step list: {plan.Steps.Count:N0} step(s)", cancellationToken);
            await _journal.InsertStepsAsync(session, runId, plan, cancellationToken);
            await _journal.SaveBeforeAsync(session, runId, before, cancellationToken);
        }

        var survivors = await new CleanupSurvivors(_journal, _schema, _sets, _data).ResolveAsync(session, runId, plan, profile, asFound, carried is null || !carried.MaterializationFinished, cancellationToken);
        notes.AddRange(survivors.Notes);
        if (survivors.Refusal is not null)
        {
            await _journal.AppendRunLogAsync(session, runId, new List<string> { survivors.Refusal.Reason }, cancellationToken);
            await _borrowed.ReturnAsync(session, runId, notes, cancellationToken);
            await _journal.SaveOutcomeAsync(session, runId, before.TotalRows, 0, invariants, cancellationToken);
            await _journal.CloseRunAsync(session, runId, survivors.Refusal.Status, cancellationToken);
            await _sets.ReleaseAllSetsAsync(session, cancellationToken);
            return new CleanupRunResult(runId, session.Database, plan.ProfileName, dryRun, started, DateTimeOffset.Now,
                survivors.Refusal.Status, 0, 0, before.TotalRows, before.TotalRows, stepResults, invariants, notes);
        }

        if (carried is null || !carried.MaterializationFinished)
        {
            await _journal.SaveMaterializedAsync(session, runId, survivors.StayingRowsInSets, cancellationToken);
        }

        await _journal.SetPhaseAsync(session, runId, string.Empty, cancellationToken);

        var present = new HashSet<string>(await _schema.ReadObjectNamesAsync(session, cancellationToken), Names);
        var run = new CleanupRunContext(
            session,
            runId,
            plan,
            profile,
            asFound,
            survivors.Tables,
            await _data.ReadSupervisorContactAsync(session, cancellationToken),
            await _data.ReadSupervisorUnitAsync(session, cancellationToken),
            present.Contains(AccountTable) ? await _data.ReadOwnCompanyAccountAsync(session, KeptRowIds(profile, AccountTable), cancellationToken) : null,
            BatchSize,
            await _journal.ReadLostRowsAsync(session, runId, cancellationToken),
            notes);
        bool finished = true;
        await PlanToolsAsync(run, present, alreadyDone, cancellationToken);
        if (dryRun)
        {
            await CountStepsAsync(run, present, alreadyDone, stepResults, cancellationToken);
        }
        else
        {
            if (RestoreDisabledIndexes)
            {
                await _borrowed.RestoreDisabledIndexesAsync(session, runId, plan, alreadyDone, notes, cancellationToken);
            }

            if (RebuildEmptyFilteredIndexes)
            {
                await _borrowed.RebuildEmptyFilteredIndexesAsync(session, runId, plan, alreadyDone, notes, cancellationToken);
            }

            await _borrowed.SuspendHeavyCascadesAsync(session, introspection, runId, plan, alreadyDone, notes, cancellationToken);
            finished = await RunStepsAsync(run, present, alreadyDone, stepResults, heartbeat.OnStep, cancellationToken);
            await _borrowed.ReturnAsync(session, runId, notes, cancellationToken);
            await _borrowed.ReturnOfClosedRunsAsync(session, notes, cancellationToken);
        }

        var after = await SnapshotAsync(session, session.ConnectionString, probes, lanes, runId, "measuring the database after the run", cancellationToken);
        invariants.AddRange(await VerifyAsync(run, before, after, dryRun, cancellationToken));
        long affectedTotal = stepResults.Sum(step => step.AffectedRows);
        string status = dryRun
            ? CleanupRunStatus.DryRun
            : finished && !run.KeptRowsAreMissing && !run.RowsThatShouldGoAreLeft ? CleanupRunStatus.Done : CleanupRunStatus.Failed;
        await _journal.SaveOutcomeAsync(session, runId, after.TotalRows, affectedTotal, invariants, cancellationToken);
        await _journal.SetPhaseAsync(session, runId, string.Empty, cancellationToken);
        await _journal.CloseRunAsync(session, runId, status, cancellationToken);
        if (dryRun)
        {
            notes.Add("the lists of rows that stay are kept after a dry run, so they can be inspected before committing to a real run: the next run replaces them");
        }
        else if (status == CleanupRunStatus.Done && invariants.All(invariant => invariant.Passed))
        {
            notes.Add(await _sets.ReleaseAllSetsAsync(session, cancellationToken));
        }
        else
        {
            notes.Add("the lists of rows that stay are kept in the database because the run or one of its checks failed, so the failure can be investigated: the next run replaces them");
        }

        bool succeeded = !dryRun && status == CleanupRunStatus.Done && invariants.All(invariant => invariant.Passed);
        bool shrinks = succeeded && CleanupMaintenanceChoices.Shrinks(profile.AfterRun);
        bool journalRemoved = false;
        if (removeJournal || shrinks)
        {
            long pending = await _journal.CountAllPendingSchemaChangesAsync(session, cancellationToken);
            if (pending > 0)
            {
                string why = removeJournal ? "although its removal was asked for" : "although the shrink needs it gone";
                notes.Add($"WARNING: the journal stays {why}: {pending:N0} schema change(s) are still waiting to be put back, and the scripts that do it are in _ch_cleanup_schema_change");
            }
            else
            {
                notes.Add(await _journal.RemoveJournalAsync(session, cancellationToken));
                journalRemoved = true;
            }
        }

        if (shrinks && !journalRemoved)
        {
            notes.Add($"WARNING: the steps after the cleanup ({CleanupMaintenanceChoices.NameOf(profile.AfterRun)}) did not run: a shrink runs only once the journal of the cleanup is removed, so that its tables are given back too. Put the schema changes back, remove the cleanup tables, then run the steps on their own");
        }
        else if (succeeded)
        {
            await RunAfterCleanupStepsAsync(session, profile.AfterRun, profile.Broker, notes, report, cancellationToken);
        }
        else if (!dryRun && profile.AfterRun != CleanupAfterRun.Nothing)
        {
            notes.Add($"the steps after the cleanup ({CleanupMaintenanceChoices.NameOf(profile.AfterRun)}) did not run because the cleanup did not finish with every check passed. Run them separately once the cleanup is done");
        }

        return new CleanupRunResult(
            runId,
            session.Database,
            plan.ProfileName,
            dryRun,
            started,
            DateTimeOffset.Now,
            status,
            survivors.StayingRowsInSets,
            affectedTotal,
            before.TotalRows,
            after.TotalRows,
            stepResults,
            invariants,
            notes);
    }

    public async Task<CleanupMaintenanceResult> MaintainAsync(string connectionString, CleanupAfterRun afterRun, CleanupBrokerChoice broker, Action<string> report, CancellationToken cancellationToken, Action<double>? percent = null)
    {
        var notes = new List<string>();
        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        var engine = session.Engine ?? CleanupEngineCapabilities.Unknown;
        if (CleanupToolCatalog.WhyUnsupported(engine) is { } unsupported)
        {
            return new CleanupMaintenanceResult(CleanupRunStatus.UnsupportedEngine, [unsupported]);
        }

        if (await DescribeTransactionLogRiskAsync(session, cancellationToken) is { } logRefusal)
        {
            return new CleanupMaintenanceResult(CleanupRunStatus.LogNotSimple, [logRefusal]);
        }

        if (afterRun == CleanupAfterRun.Nothing)
        {
            return new CleanupMaintenanceResult(CleanupRunStatus.Done, ["nothing was chosen to run after the cleanup, so nothing ran"]);
        }

        await using var ownership = await _schema.TakeRunLockAsync(session, LockWait, notes.Add, cancellationToken);
        if (!ownership.Held)
        {
            return new CleanupMaintenanceResult(CleanupRunStatus.DatabaseBusy, [.. notes, "a cleanup owns this database right now, and shrinking files or rebuilding indexes under it would fight it for the same tables. Wait for it to finish, then run the steps again"]);
        }

        bool complete = await RunAfterCleanupStepsAsync(session, afterRun, broker, notes, report, cancellationToken, connectionString, percent);
        string status = cancellationToken.IsCancellationRequested
            ? CleanupRunStatus.Cancelled
            : complete ? CleanupRunStatus.Done : CleanupRunStatus.Failed;
        return new CleanupMaintenanceResult(status, notes);
    }

    public async Task<CleanupBrokerState> ReadBrokerStateAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        var footprint = await _maintenance.ReadBrokerFootprintAsync(session, ScreenCommandTimeout, cancellationToken);
        try
        {
            var counts = await _maintenance.CountConversationsByStateAsync(session, cancellationToken);
            return new CleanupBrokerState(footprint, counts, null);
        }
        catch (Exception ex) when (_errors.Classify(ex) != CleanupDbFailure.NotFromDatabase)
        {
            return new CleanupBrokerState(footprint, null, ex.Message);
        }
    }

    private async Task<bool> RunAfterCleanupStepsAsync(ICleanupDbSession session, CleanupAfterRun afterRun, CleanupBrokerChoice broker, List<string> notes, Action<string>? report, CancellationToken cancellationToken, string? connectionString = null, Action<double>? percent = null)
    {
        if (afterRun == CleanupAfterRun.Nothing)
        {
            return true;
        }

        void Say(string line)
        {
            notes.Add(line);
            report?.Invoke(line);
        }

        void Progress(string line)
        {
            report?.Invoke(line);
        }

        int current = 0;
        var steps = new List<(string Name, Func<Task<bool>> Run)>();

        void StepDone(double share)
        {
            percent?.Invoke((current + Math.Clamp(share, 0, 1)) * 100 / steps.Count);
        }

        broker = CleanupMaintenanceChoices.EffectiveBroker(afterRun, broker);
        if (CleanupMaintenanceChoices.Shrinks(afterRun))
        {
            steps.Add(("handling Service Broker", () => HandleBrokerAsync(session, broker, Say, Progress, cancellationToken)));
            steps.Add(("shrinking the files", () => ShrinkAsync(session, "the files were shrunk", Say, Progress, StepDone, connectionString, cancellationToken)));
        }

        steps.Add(("rebuilding indexes", () => RebuildAsync(session, Say, Progress, StepDone, cancellationToken)));
        if (afterRun == CleanupAfterRun.ShrinkRebuildShrink)
        {
            steps.Add(("shrinking the files again", () => ShrinkAsync(session, "the files were shrunk again after the rebuild", Say, Progress, StepDone, connectionString, cancellationToken)));
        }

        Say($"steps after the cleanup: {string.Join(", then ", steps.Select(step => step.Name))}");
        var before = await _maintenance.ReadFilesAsync(session, cancellationToken);
        bool complete = true;
        for (int index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            current = index;
            StepDone(0);
            Progress(step.Name);
            try
            {
                complete &= await step.Run();
                StepDone(1);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                string left = string.Join(", ", steps.Skip(index).Select(item => item.Name));
                Say($"WARNING: the steps after the cleanup were stopped, and these were left undone: {left}. The cleanup itself is done; run the steps again when there is time");
                return false;
            }
            catch (Exception ex) when (_errors.Classify(ex) != CleanupDbFailure.NotFromDatabase)
            {
                Say($"WARNING: {step.Name} failed: {ex.Message}. The cleanup itself is done; run the steps after the cleanup again");
                complete = false;
            }
        }

        var after = await _maintenance.ReadFilesAsync(session, cancellationToken);
        foreach (var file in after)
        {
            var was = before.FirstOrDefault(item => Names.Equals(item.Name, file.Name));
            string from = was is null ? string.Empty : $"{was.SizeMb:N0} MB -> ";
            Say($"{(file.IsLog ? "log" : "data")} file {file.Name}: {from}{file.SizeMb:N0} MB on disk, {file.UsedMb:N0} MB used");
            if (file.GrowthDisabled && CleanupMaintenanceChoices.Shrinks(afterRun))
            {
                Say($"WARNING: {file.Name} cannot grow because its autogrowth is off, and only {file.SizeMb - file.UsedMb:N0} MB of it is free after the shrink: the database stops taking new data once that is used. Turn autogrowth on for this file");
            }
        }

        return complete;
    }

    private async Task<bool> HandleBrokerAsync(ICleanupDbSession session, CleanupBrokerChoice broker, Action<string> say, Action<string> progress, CancellationToken cancellationToken)
    {
        var footprint = await _maintenance.ReadBrokerFootprintAsync(session, RunCommandTimeout, cancellationToken);
        var started = DateTimeOffset.Now;
        switch (broker)
        {
            case CleanupBrokerChoice.Reset:
            {
                progress("resetting Service Broker");
                await _maintenance.ResetBrokerAsync(session, cancellationToken);
                var reset = await _maintenance.ReadBrokerFootprintAsync(session, RunCommandTimeout, cancellationToken);
                say($"Service Broker was reset in {DescribeDuration(DateTimeOffset.Now - started)}: its conversation tables went from {footprint.ConversationTablesMb:N0} MB to {reset.ConversationTablesMb:N0} MB, and it is {(reset.Enabled ? "enabled" : "disabled")} as before. Systems that exchanged messages with this database lost the messages they had not read and have to start new conversations");
                return true;
            }
            case CleanupBrokerChoice.CloseDeadConversations:
            {
                progress("closing dead Service Broker conversations, this may take a very long time");
                long next = 100000;
                long closed = await _maintenance.CloseDeadConversationsAsync(session, total =>
                {
                    if (total >= next)
                    {
                        progress($"{total:N0} dead conversation(s) closed so far");
                        next = total + 100000;
                    }
                }, cancellationToken);
                var left = await _maintenance.ReadBrokerFootprintAsync(session, RunCommandTimeout, cancellationToken);
                say($"{closed:N0} dead Service Broker conversation(s) closed in {DescribeDuration(DateTimeOffset.Now - started)}: the conversation tables went from {footprint.ConversationTablesMb:N0} MB to {left.ConversationTablesMb:N0} MB. Live conversations were left as they were");
                return true;
            }
            default:
            {
                if (footprint.ConversationTablesMb > 0)
                {
                    say($"WARNING: Service Broker conversations take {footprint.ConversationTablesMb:N0} MB that a shrink cannot free. Choose to close the dead conversations or to reset Service Broker to free them");
                }

                return true;
            }
        }
    }

    private async Task<bool> ShrinkAsync(ICleanupDbSession session, string done, Action<string> say, Action<string> progress, Action<double> share, string? connectionString, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.Now;
        int file = 0;
        int files = 1;
        int databaseSessionId = connectionString is null ? 0 : await _schema.ReadSessionIdAsync(session, cancellationToken);
        using var stopWatching = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watching = WatchShrinkAsync(stopWatching.Token);
        IReadOnlyList<string> failures;
        try
        {
            failures = await _maintenance.ShrinkFilesAsync(session, progress, (index, count) =>
            {
                file = index;
                files = count;
                share((double)index / count);
            }, cancellationToken);
        }
        finally
        {
            await stopWatching.CancelAsync();
            await watching;
        }

        async Task WatchShrinkAsync(CancellationToken token)
        {
            if (connectionString is null || databaseSessionId <= 0)
            {
                return;
            }

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), token);
                    await using var probe = await _sessions.OpenAsync(connectionString, token);
                    if (await _schema.ReadRollbackProgressAsync(probe, databaseSessionId, token) is { } complete)
                    {
                        share((file + complete / 100) / files);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (_errors.Classify(ex) != CleanupDbFailure.NotFromDatabase)
                {
                    progress($"the share of the shrink done so far cannot be read, so it is not shown any more; the shrink goes on: {ex.Message}");
                    return;
                }
            }
        }

        if (failures.Count > 0)
        {
            say($"WARNING: {failures.Count:N0} file(s) were not shrunk: {string.Join("; ", failures)}");
            return false;
        }

        say($"{done} in {DescribeDuration(DateTimeOffset.Now - started)}");
        return true;
    }

    private async Task<bool> RebuildAsync(ICleanupDbSession session, Action<string> say, Action<string> progress, Action<double> share, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.Now;
        var rebuild = await _maintenance.RebuildFragmentedIndexesAsync(session, progress, share, cancellationToken);
        say($"{rebuild.Rebuilt:N0} index(es) of {rebuild.Megabytes:N0} MB rebuilt and the statistics updated in {DescribeDuration(DateTimeOffset.Now - started)}");
        if (rebuild.Failures.Count > 0)
        {
            say($"WARNING: {rebuild.Failures.Count:N0} index(es) were not rebuilt: {string.Join("; ", rebuild.Failures)}");
            return false;
        }

        return true;
    }

    private static string DescribeDuration(TimeSpan elapsed)
    {
        if (elapsed.TotalSeconds < 90)
        {
            return $"{elapsed.TotalSeconds:N0} second(s)";
        }

        if (elapsed.TotalMinutes < 90)
        {
            return $"{elapsed.TotalMinutes:N0} minute(s)";
        }

        return $"{elapsed.TotalHours:N1} hour(s)";
    }

    private static string? WhyItCannotCarryOn(CleanupResumeState? carried, string liveFingerprint)
    {
        if (carried is null)
        {
            return "its journal holds no decisions of its own";
        }

        if (carried.Mechanism != CleanupJournalConstants.Mechanism)
        {
            return "an older version of the cleanup started it, and this version decides in another way what is deleted";
        }

        if (carried.Before.Fingerprint.Length == 0)
        {
            return "it stopped before the database was measured, so it holds nothing to carry on from";
        }

        return string.Equals(carried.Fingerprint, liveFingerprint, StringComparison.OrdinalIgnoreCase)
            ? null
            : "the schema changed after it was prepared, so its step list no longer matches this database";
    }

    private async Task<SchemaIntrospectionResult> AsItWasFoundAsync(ICleanupDbSession session, Guid runId, SchemaIntrospectionResult introspection, CancellationToken cancellationToken)
    {
        var changes = await _journal.ReadPendingSchemaChangesAsync(session, runId, cancellationToken);
        var suspended = changes
            .Where(change => change.ChangeKind == CleanupSchemaChangeKind.CascadeSuspended)
            .Select(change => change.ObjectName)
            .ToHashSet(Names);
        return introspection with
        {
            ForeignKeys = introspection.ForeignKeys
                .Select(key => suspended.Contains(key.ParentTable + "." + key.Name) ? key with { IsDisabled = false } : key)
                .ToList(),
            Triggers = introspection.Triggers.Select(trigger => changes.Any(change => change.ChangeKind == CleanupSchemaChangeKind.TriggerHeld
                && Names.Equals(change.ObjectName, trigger.Table + "." + trigger.Name)) ? trigger with { IsDisabled = false } : trigger).ToList()
        };
    }

    private static string? WhyStepIsSkipped(CleanupPlanStep step, HashSet<string> present)
    {
        if (!present.Contains(step.Table))
        {
            return "the table no longer exists: the schema changed after the plan was built";
        }

        return step.ParentTable is not null && !present.Contains(step.ParentTable)
            ? "the referenced table no longer exists: the schema changed after the plan was built"
            : null;
    }

    private static CleanupStepResult ResultOf(CleanupPlanStep step, long planned, long affected, string status, string? message, CleanupStrategy? way = null)
    {
        return new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), (way ?? step.Strategy).ToString(), planned, affected, status, message);
    }

    private async Task CountStepsAsync(CleanupRunContext run, HashSet<string> present, HashSet<int> alreadyDone, List<CleanupStepResult> results, CancellationToken cancellationToken)
    {
        var lists = (await _sets.ReadStaySetSizesAsync(run.Session, cancellationToken)).ToDictionary(list => list.Table, Names);
        var counted = new HashSet<string>(Names);
        foreach (var step in run.Plan.Steps.Where(step => !alreadyDone.Contains(step.Order)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            long planned = 0;
            string? message = WhyStepIsSkipped(step, present);
            if (message is null && step.Action == CleanupAction.CollectUnusedBlobs)
            {
                planned = await _data.CountUnusedBlobsAsync(run.Session, step.Table, HoldersOf(run.Introspection, step.Table), run.Profile.UnusedBlobMinBytes, cancellationToken);
            }
            else if (message is null && !CleanupSurvivors.DecidesWhatGoes(step.Action))
            {
                planned = await _links.CountAsync(run, step, cancellationToken);
            }
            else if (message is null && counted.Add(step.Table))
            {
                var rows = await _data.CountTableRowsAsync(run.Session, null, run.StayOf(step.Table), cancellationToken);
                planned = rows.Going;
                message = $"{rows.Standing - rows.Going:N0} row(s) stay" + (lists.TryGetValue(step.Table, out var list) ? $", listed in {list.SizeMb:N1} MB" : " and none is listed");
            }

            results.Add(ResultOf(step, planned, 0, "dry-run", message));
            await _journal.MarkStepAsync(run.Session, null, run.RunId, step.Order, "skipped", planned, 0, message is null ? "dry run" : "dry run: " + message, cancellationToken);
        }

        if (lists.Count > 0)
        {
            run.Notes.Add("the largest lists of rows that stay: " + string.Join("; ", lists.Values.OrderByDescending(list => list.SizeMb).Take(10).Select(list => $"{list.Table} {list.Rows:N0} row(s), {list.SizeMb:N1} MB")));
        }
    }

    private async Task<bool> RunStepsAsync(CleanupRunContext run, HashSet<string> present, HashSet<int> done, List<CleanupStepResult> results, Action<CleanupPlanStep> onStep, CancellationToken cancellationToken)
    {
        var emptier = new CleanupTableEmptier(_journal, _schema, _data, _errors, _borrowed, _links, SuspendUpdateTriggers);
        run.Waiting.RemoveWhere(table => run.StepsOf(table)
            .Where(step => CleanupSurvivors.DecidesWhatGoes(step.Action) && step.Order < run.SecondPassFrom)
            .All(step => done.Contains(step.Order)));
        foreach (var step in run.Plan.Steps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (done.Contains(step.Order))
            {
                continue;
            }

            onStep(step);
            string? skipped = WhyStepIsSkipped(step, present);
            if (skipped is not null)
            {
                results.Add(ResultOf(step, 0, 0, "skipped", skipped));
                await _journal.MarkStepAsync(run.Session, null, run.RunId, step.Order, "skipped", 0, 0, skipped, cancellationToken);
                continue;
            }

            try
            {
                if (CleanupSurvivors.DecidesWhatGoes(step.Action))
                {
                    await EmptyTableAsync(run, emptier, step, present, done, results, cancellationToken);
                }
                else
                {
                    await ChangeRowsAsync(run, step, results, cancellationToken);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && _errors.Classify(ex) != CleanupDbFailure.NotFromDatabase)
            {
                if (CleanupSurvivors.DecidesWhatGoes(step.Action))
                {
                    run.Waiting.Add(step.Table);
                }

                results.Add(ResultOf(step, 0, 0, "failed", ex.Message));
                await _journal.MarkStepAsync(run.Session, null, run.RunId, step.Order, "failed", 0, 0, ex.Message, cancellationToken);
                return false;
            }
        }

        run.Notes.Add(emptier.Describe());
        return true;
    }

    private async Task ChangeRowsAsync(CleanupRunContext run, CleanupPlanStep step, List<CleanupStepResult> results, CancellationToken cancellationToken)
    {
        long changed = await WithRetriesAsync(
            run,
            step,
            () => step.Action == CleanupAction.CollectUnusedBlobs
                ? CollectUnusedBlobsAsync(run, step, cancellationToken)
                : _links.RunAsync(run, step, SuspendUpdateTriggers, cancellationToken),
            cancellationToken);
        if (changed > 0)
        {
            results.Add(ResultOf(step, changed, changed, "done", null));
            return;
        }

        results.Add(ResultOf(step, 0, 0, "skipped", "nothing to do"));
        await _journal.MarkStepAsync(run.Session, null, run.RunId, step.Order, "skipped", 0, 0, "nothing to do", cancellationToken);
    }

    private async Task PlanToolsAsync(CleanupRunContext run, HashSet<string> present, HashSet<int> done, CancellationToken cancellationToken)
    {
        await _journal.SetPhaseAsync(run.Session, run.RunId, "selecting cleanup tools before execution", cancellationToken);
        var lines = new List<string>();
        foreach (var group in run.Plan.Steps.Where(step => !done.Contains(step.Order) && present.Contains(step.Table)
                     && CleanupSurvivors.DecidesWhatGoes(step.Action)).GroupBy(step => step.Table, Names))
        {
            var stay = run.StayOf(group.Key);
            if (stay.Kind == CleanupStayKind.EverythingStays)
            {
                continue;
            }
            var traits = await _schema.ReadTableTraitsAsync(run.Session, group.Key, run.DeleteTriggersOf(group.Key), cancellationToken);
            var keys = await _schema.ReadKeysPointingAtAsync(run.Session, group.Key, cancellationToken);
            traits = traits with { KeepIncomingKeys = keys.Any(key => !key.IsSelfReference && !key.MayDrop) };
            long surviving = stay.Kind == CleanupStayKind.NothingStays ? 0 : stay.StayingRows ?? 0;
            long standing = Math.Max(group.First().TableRows, surviving);
            var choice = CleanupToolCatalog.Choose(run.Engine, new(standing, standing - surviving), stay, traits);
            await _journal.SaveToolAsync(run.Session, run.RunId, group.Select(step => step.Order).ToList(), choice, true, cancellationToken);
            lines.Add($"preflight {group.Key}: {surviving:N0} row(s) stay; total estimate {standing:N0}; {choice.Describe()}");
        }
        await _journal.AppendRunLogAsync(run.Session, run.RunId, lines, cancellationToken);
        await _journal.SetPhaseAsync(run.Session, run.RunId, string.Empty, cancellationToken);
    }

    private async Task EmptyTableAsync(CleanupRunContext run, CleanupTableEmptier emptier, CleanupPlanStep step, HashSet<string> present, HashSet<int> done, List<CleanupStepResult> results, CancellationToken cancellationToken)
    {
        bool secondPass = step.Order >= run.SecondPassFrom;
        var steps = run.StepsOf(step.Table)
            .Where(other => CleanupSurvivors.DecidesWhatGoes(other.Action)
                && !done.Contains(other.Order)
                && other.Order >= run.SecondPassFrom == secondPass
                && WhyStepIsSkipped(other, present) is null)
            .OrderBy(other => other.Order)
            .ToList();
        var orders = steps.Select(other => other.Order).ToList();
        var stay = run.StayOf(step.Table);
        run.Waiting.Remove(step.Table);
        var rows = stay.Kind == CleanupStayKind.EverythingStays
            ? new CleanupTableRows(0, 0)
            : await _data.CountTableRowsAsync(run.Session, null, stay, cancellationToken);
        if (rows.Going == 0)
        {
            results.AddRange(steps.Select(other => ResultOf(other, 0, 0, "skipped", "nothing to do")));
            await _journal.MarkStepsAsync(run.Session, null, run.RunId, orders, "skipped", 0, 0, "nothing to do", cancellationToken);
            done.UnionWith(orders);
            return;
        }

        bool countAgain = false;
        var way = step.Strategy;
        long affected = await WithRetriesAsync(
            run,
            step,
            async () =>
            {
                bool changed = countAgain;
                countAgain = true;
                changed |= await _links.ReleaseAsync(run, step.Table, cancellationToken) > 0;
                var left = changed ? await _data.CountTableRowsAsync(run.Session, null, stay, cancellationToken) : rows;
                (long removed, way) = await emptier.EmptyAsync(run, stay, orders, left, rows.Going - left.Going, cancellationToken);
                return removed;
            },
            cancellationToken);
        results.Add(ResultOf(step, rows.Going, affected, "done", null, way));
        results.AddRange(steps.Skip(1).Select(other => ResultOf(other, 0, 0, "done", CleanupTableEmptier.DoneBy(step.Order), way)));
        done.UnionWith(orders);
    }

    private async Task<long> WithRetriesAsync(CleanupRunContext run, CleanupPlanStep step, Func<Task<long>> work, CancellationToken cancellationToken)
    {
        int attempt = 0;
        var released = new HashSet<string>(Names);
        bool filtersDropped = false;
        while (true)
        {
            try
            {
                return await work();
            }
            catch (Exception transientError) when (!cancellationToken.IsCancellationRequested && _errors.Classify(transientError) == CleanupDbFailure.Transient && attempt < TransientRetries)
            {
                attempt++;
                run.Notes.Add($"step {step.Order} {step.Table}: {_errors.DescribeTransient(transientError)} on attempt {attempt}, retrying after {attempt} second(s); another process holds locks on this database");
                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
            }
            catch (Exception conflict) when (_errors.Classify(conflict) == CleanupDbFailure.ReferenceConflict)
            {
                string? constraint = _errors.ReadConflictingConstraint(conflict);
                if (constraint is null || !released.Add(constraint))
                {
                    throw;
                }

                string? removed = await _links.ReleaseConflictingReferenceAsync(run, step.Table, constraint, cancellationToken);
                if (removed is null)
                {
                    throw;
                }

                run.Notes.Add($"step {step.Order} {step.Table}: foreign key {constraint} held the delete back because a row still pointed at a record this run deletes, which the plan could not see when it was built; the step was repeated after deleting {removed}, because the record it described is deleted by this run and no reference can take its place");
            }
            catch (Exception options) when (_errors.Classify(options) == CleanupDbFailure.SetOptionsConflict && !filtersDropped)
            {
                filtersDropped = true;
                string? dropped = await _borrowed.DropFiltersReachedByTriggersAsync(run.Session, run.RunId, step.Table, cancellationToken);
                if (dropped is null)
                {
                    throw;
                }

                run.Notes.Add($"step {step.Order} {step.Table}: a trigger of this table was created with ANSI_NULLS OFF and the server refuses to let it write to a table that carries a filtered index, whatever this run sets on its own connection; the filter was taken off {dropped} and the step was repeated, and the filter is put back the way it was found when the run ends");
            }
        }
    }

    private async Task<long> CollectUnusedBlobsAsync(CleanupRunContext run, CleanupPlanStep step, CancellationToken cancellationToken)
    {
        var holders = HoldersOf(run.Introspection, step.Table);
        long affected = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var transaction = await run.Session.BeginTransactionAsync(cancellationToken);
            long batch = await _data.DeleteUnusedBlobsAsync(run.Session, transaction, step.Table, holders, run.Profile.UnusedBlobMinBytes, run.BatchSize, cancellationToken);
            affected += batch;
            bool finished = batch < run.BatchSize;
            await _journal.MarkStepAsync(run.Session, transaction, run.RunId, step.Order, finished ? "done" : "running", affected, affected, null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (finished)
            {
                return affected;
            }
        }
    }

    private static List<CleanupColumnRef> HoldersOf(SchemaIntrospectionResult introspection, string table)
    {
        return introspection.ForeignKeys
            .Where(key => Names.Equals(key.ReferencedTable, table) && !key.IsDisabled)
            .DistinctBy(key => key.ParentTable + "." + key.ParentColumn, Names)
            .Select(key => new CleanupColumnRef(key.ParentTable, key.ParentColumn))
            .ToList();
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

        return new CleanupOpenRun(open.Value, carried.Plan, carried.Profile, carried.FinishedSteps.Count, true, await _journal.ReadOutcomeAsync(session, open.Value, cancellationToken), carried.DryRun);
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
            await _journal.EnsureJournalAsync(session, cancellationToken);
            await _journal.EnsureResumeColumnsAsync(session, cancellationToken);
            await _borrowed.ReturnOfClosedRunsAsync(session, notes, cancellationToken);
            if (open is not null)
            {
                await _borrowed.ReturnAsync(session, open.Value, notes, cancellationToken);
            }
        }

        if (await _schema.ObjectExistsAsync(session, "_ch_cleanup_schema_change", cancellationToken))
        {
            long pending = await _journal.CountAllPendingSchemaChangesAsync(session, cancellationToken);
            if (pending > 0)
            {
                return new CleanupTableRemoval(false, $"{pending:N0} change(s) of keys, indexes or triggers made by earlier runs are still waiting to be put back, and their revert scripts live in the tables you are removing, so the cleanup tables stay: cancel the run that borrowed them, or put them back by hand from _ch_cleanup_schema_change");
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
        if (!await _journal.JournalExistsAsync(session, cancellationToken))
        {
            return;
        }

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
        await _journal.EnsureResumeColumnsAsync(session, cancellationToken);

        var closedNotes = new List<string>();
        await _borrowed.ReturnOfClosedRunsAsync(session, closedNotes, cancellationToken);

        var open = await _journal.ReadUnfinishedRunAsync(session, cancellationToken);
        if (open is null)
        {
            return closedNotes.Count > 0
                ? "no open run in this database; " + string.Join("; ", closedNotes)
                : "no open run in this database";
        }

        await _borrowed.ReturnAsync(session, open.Value, closedNotes, cancellationToken);

        long pendingSchemaChanges = await _journal.CountPendingSchemaChangesAsync(session, open.Value, cancellationToken);
        if (pendingSchemaChanges > 0)
        {
            var pending = await _journal.ReadPendingSchemaChangesAsync(session, open.Value, cancellationToken);
            return $"run {open.Value} stays open because {pendingSchemaChanges} schema change(s) could not be put back: {string.Join(", ", pending.Select(change => change.ObjectName))}. Continue it with Run cleanup, or repair the conflicting references and apply the RevertScript entries for this RunId in _ch_cleanup_schema_change, then retry Cancel cleanup. Keys are not forced or silently dropped; " + string.Join("; ", closedNotes);
        }

        await _journal.CancelUnfinishedStepsAsync(session, open.Value, cancellationToken);
        await _journal.CloseRunAsync(session, open.Value, CleanupRunStatus.Cancelled, cancellationToken);
        closedNotes.Add(await _sets.ReleaseAllSetsAsync(session, cancellationToken));
        return $"run {open.Value} closed as cancelled; " + string.Join("; ", closedNotes);
    }

    public async Task<string?> WhyRunCannotContinueAsync(string connectionString, Guid runId, CancellationToken cancellationToken)
    {
        if (runId == Guid.Empty)
        {
            return "the database holds no run to continue";
        }

        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        var carried = await _journal.ReadPlanOfRunAsync(session, runId, cancellationToken);
        return WhyItCannotCarryOn(carried, await _schema.ReadFingerprintAsync(session, cancellationToken));
    }

    public async Task<string?> DescribeBorrowedSchemaAsync(string connectionString, Guid runId, CancellationToken cancellationToken)
    {
        if (runId == Guid.Empty)
        {
            return null;
        }

        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        return await _schema.ObjectExistsAsync(session, "_ch_cleanup_schema_change", cancellationToken)
            ? await _borrowed.DescribeAsync(session, runId, cancellationToken)
            : null;
    }

    public async Task<string?> DescribeTransactionLogRiskAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        return await DescribeTransactionLogRiskAsync(session, cancellationToken);
    }

    private async Task<string?> DescribeTransactionLogRiskAsync(ICleanupDbSession session, CancellationToken cancellationToken)
    {
        string? model = await _schema.ReadRecoveryModelAsync(session, cancellationToken);
        if (string.Equals(model, "SIMPLE", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (model is null)
        {
            return $"the recovery model of {session.Database} could not be read, so nothing shows the transaction log can take a cleanup: in FULL or BULK_LOGGED recovery every deleted row stays in the log and fills it. Check that the database is in SIMPLE recovery and that this login may read it, then start the cleanup again";
        }

        return $"{session.Database} keeps its transaction log in {model.ToUpperInvariant()} recovery: every row a cleanup deletes stays in the log until a log backup takes it out, so the log fills and the cleanup stops halfway. Switch the database to SIMPLE recovery and start the cleanup again";
    }

    internal static List<string> KeptWithDataIds(CleanupProfile profile, string table)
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

    private static string CancellingPhase(double? progress)
    {
        return progress is null
            ? "stopping: the database is undoing the statement that was running, the run cannot end before it finishes"
            : $"stopping: the database is undoing the statement that was running, {progress.Value:F1}% done";
    }

    internal static List<IGrouping<string, CleanupPlanStep>> DeleteTablesOf(CleanupPlan plan)
    {
        return plan.Steps
            .Where(s => s.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows or CleanupAction.DeleteOrphans)
            .GroupBy(s => s.Table, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Min(s => s.Order))
            .ToList();
    }

    internal static IReadOnlyList<CleanupDataLink> DataLinksOf(CleanupPlan plan)
    {
        return plan.DataLinks ?? plan.Steps
            .Where(step => step.Action == CleanupAction.DeleteLinkedRows && step.ParentTable is not null && step.Column is not null)
            .Select(step => new CleanupDataLink(step.Table, step.Column!, step.ParentTable!, step.FilterColumn, step.FilterValue))
            .Distinct()
            .ToList();
    }

    internal static string? ReplacementFor(CleanupProfile profile, string parentTable, Guid? ownCompany)
    {
        return RepointTarget(profile, parentTable)?.ToString() ?? CleanupKeepProtection.ReplacementFor(parentTable, ownCompany);
    }

    internal static string ReplacementGoesRefusal(string table, string replacement)
    {
        return $"The run was stopped before anything was deleted: the record of {table} that every released link is moved to, {replacement}, is itself marked for deletion by this plan. Every link the run moves to it would point at a row that is deleted later in the same run, and the delete of that row would then fail or take the links with it. Take that record out of the plan, or name another kept record of {table} as the target of the repoint, then build the plan again.";
    }

    internal static string KeepShareRefusal(string table, long held, long marked)
    {
        return $"The run was stopped before anything was deleted: the date condition on {table} holds back {held:N0} row(s) and marks only {marked:N0} for deletion. The links of every held back row to records this run deletes have to be moved or emptied first, so the run would rewrite {held:N0} row(s) to delete {marked:N0}. A date condition that keeps all but a thousandth of a table is almost always the opposite of what was meant: check which date condition the plan carries for {table} and which day it names, then build the plan again.";
    }

    internal static List<string> KeptRowIds(CleanupProfile profile, string table)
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

    private async Task<List<CleanupInvariantResult>> VerifyAsync(CleanupRunContext run, CleanupSnapshot before, CleanupSnapshot after, bool dryRun, CancellationToken cancellationToken)
    {
        bool sameSchema = string.Equals(before.Fingerprint, after.Fingerprint, StringComparison.OrdinalIgnoreCase);
        long notPutBack = await _journal.CountPendingSchemaChangesAsync(run.Session, run.RunId, cancellationToken);
        return
        [
            new("I1 unfinished process state",
                dryRun || run.Profile.EmptyStateTables || before.ProcessStateRows == after.ProcessStateRows,
                run.Profile.EmptyStateTables
                    ? $"the profile empties process state, so the count is reported rather than required: before {before.ProcessStateRows}"
                    : $"SysProcessData row count unchanged ({before.ProcessStateRows})",
                $"{after.ProcessStateRows} after the run"),
            new("I2 schema identical to the snapshot",
                sameSchema && notPutBack == 0,
                "foreign keys, their actions and trusted state plus the enabled trigger set match",
                notPutBack > 0 ? $"{notPutBack:N0} schema change(s) of this run were not put back" : sameSchema ? "identical" : "fingerprint differs"),
            new("I3 no new orphans by foreign key",
                after.Orphans <= before.Orphans,
                $"orphan rows do not grow, counted across every foreign key including the disabled ones and across references resolved from platform metadata (before {before.Orphans})",
                $"{after.Orphans} after the run"),
            dryRun
                ? new CleanupInvariantResult(StayingRowsCheck, true, "not checked in a dry run: nothing was deleted", "nothing was deleted")
                : await CheckStayingRowsAsync(run, cancellationToken)
        ];
    }

    private async Task<CleanupInvariantResult> CheckStayingRowsAsync(CleanupRunContext run, CancellationToken cancellationToken)
    {
        var targets = (await _schema.ReadTriggerTargetsAsync(run.Session, cancellationToken)).ToLookup(target => target.Target, Names);
        var wrong = new List<string>();
        var left = new List<string>();
        foreach (var stay in run.Stays.Values.Where(stay => stay.Kind != CleanupStayKind.EverythingStays && !run.Waiting.Contains(stay.Table)))
        {
            var rows = await _data.CountTableRowsAsync(run.Session, null, stay, cancellationToken);
            if (stay.RowsAbove > 0)
            {
                run.Notes.Add($"{stay.Table}: {stay.RowsAbove:N0} row(s) that should go are parents of rows that stay in a hierarchy the platform protects, so they stay too");
            }

            if (rows.Going > 0 && !targets[stay.Table].Any(target => target.Inserts))
            {
                left.Add($"{stay.Table}: {rows.Going:N0} row(s)");
            }

            long expected = stay.StayingRows!.Value - run.LostToConflicts.GetValueOrDefault(stay.Table);
            long difference = rows.Standing - expected;
            if (difference == 0)
            {
                continue;
            }

            string found = $"{stay.Table} holds {rows.Standing:N0} row(s) and {expected:N0} were to stay";
            var triggers = targets[stay.Table]
                .Where(target => difference > 0 ? target.Inserts : target.Deletes)
                .Select(target => target.Trigger)
                .Distinct(Names)
                .ToList();
            if (triggers.Count > 0)
            {
                run.Notes.Add($"{found}: the difference comes from the trigger(s) {string.Join(", ", triggers.Take(5))}, which write to this table when other tables are cleaned");
            }
            else if (difference < 0 && run.StepsOf(stay.Table).Any(step => step.Action == CleanupAction.CollectUnusedBlobs))
            {
                run.Notes.Add($"{found}: the unused files among them were deleted by a step of their own");
            }
            else
            {
                wrong.Add(found);
                run.KeptRowsAreMissing |= difference < 0;
            }
        }

        if (left.Count > 0)
        {
            run.RowsThatShouldGoAreLeft = true;
            run.Notes.Add($"WARNING: rows that should have gone are left in {left.Count:N0} table(s): {string.Join("; ", left)}. A trigger kept them or the server refused to delete them");
        }

        if (run.KeptRowsAreMissing)
        {
            run.Notes.Add($"WARNING: rows that were to stay are missing: {string.Join("; ", wrong.Take(5))}. Compare these tables with a backup before the site is started");
        }

        return new CleanupInvariantResult(
            StayingRowsCheck,
            wrong.Count + run.Waiting.Count == 0,
            "every emptied table holds as many rows as were to stay",
            (wrong.Count == 0 ? "every emptied table does" : $"{wrong.Count:N0} table(s) do not: {string.Join("; ", wrong.Take(5))}")
                + (run.Waiting.Count == 0 ? string.Empty : $"; {run.Waiting.Count:N0} table(s) were not emptied because the run stopped"));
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

    internal static Guid? RepointTarget(CleanupProfile profile, string? parentTable)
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

            if (RepointTarget(profile, step.ParentTable) is not null || CleanupKeepProtection.HasBuiltInTarget(step.ParentTable))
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

    internal static CleanupKeepScope KeepScopeOf(CleanupProfile profile, string table)
    {
        var ids = ProtectedIds(profile, table);
        var types = string.Equals(table, "SysAdminUnit", StringComparison.OrdinalIgnoreCase)
            ? AccountUnitTypes.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList()
            : null;
        return new CleanupKeepScope(ids, types);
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
