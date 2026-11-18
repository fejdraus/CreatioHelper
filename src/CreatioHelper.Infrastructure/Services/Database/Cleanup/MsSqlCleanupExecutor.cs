using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class MsSqlCleanupExecutor : ICleanupExecutor
{
    private const int BatchSize = 20000;
    private const string SingleThread = " OPTION (MAXDOP 1)";
    private const int OrphanPassLimit = 6;
    private const int OrphanProbeBatch = 25;
    private const string IndexRestoreChangeKind = "index-restored";
    private const string IndexUnfilterChangeKind = "index-unfiltered";
    private const int HeartbeatSeconds = 30;
    private const int HeartbeatStaleSeconds = 180;
    private const int DefaultOrphanProbeLanes = 4;
    private const string AccountTable = "Account";
    private const string OwnCompanyAccountTypeId = "57412FAD-53E6-DF11-971B-001D60E938C6";
    private const string SupervisorUserId = "7F3B869F-34F3-4F20-AB4D-7480A5FDF647";
    private const string SupervisorContactId = "410006E1-CA4E-4502-A9EC-E54D922D2C00";
    private const string AccountUnitTypes = "4, 5, 7";
    private const string StagingPrefix = "_ch_del_";
    private const string ReverseStagingPrefix = "_ch_rgc_";
    private const string FrontierPrefix = "_ch_frn_";
    private const string KeepPrefix = "_ch_keep_";
    private const string KeepFrontierPrefix = "_ch_kfr_";
    private const string KeepPendingPrefix = "_ch_kpn_";
    private const string PendingPrefix = "_ch_pnd_";

    private static readonly JsonSerializerOptions ResumeJson = new();

    private readonly IAppSettingsManager? _appSettings;

    public MsSqlCleanupExecutor(IAppSettingsManager appSettings)
    {
        _appSettings = appSettings;
    }

    public MsSqlCleanupExecutor()
    {
        _appSettings = null;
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
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!connectionString.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
        {
            builder.TrustServerCertificate = true;
        }

        var notes = new List<string>();
        var stepResults = new List<CleanupStepResult>();
        var invariants = new List<CleanupInvariantResult>();
        var started = DateTimeOffset.Now;

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await ExecuteAsync(connection, "SET QUOTED_IDENTIFIER ON", cancellationToken);
        await EnsureJournalAsync(connection, cancellationToken);
        await EnsureResumeColumnsAsync(connection, cancellationToken);

        var unfinished = await ReadUnfinishedRunAsync(connection, cancellationToken);

        string liveFingerprint = await ReadFingerprintAsync(connection, cancellationToken);
        if (!string.Equals(liveFingerprint, plan.SchemaFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return new CleanupRunResult(Guid.Empty, connection.Database, plan.ProfileName, dryRun, started, DateTimeOffset.Now,
                "stale-plan", 0, 0, 0, 0, stepResults, invariants,
                new List<string> { "the schema changed after the plan was built: run the planner again" });
        }

        var withoutTarget = TablesWithoutRepointTarget(plan, profile);
        if (withoutTarget.Count > 0)
        {
            return new CleanupRunResult(Guid.Empty, connection.Database, plan.ProfileName, dryRun, started, DateTimeOffset.Now,
                "no-repoint-target", 0, 0, 0, 0, stepResults, invariants,
                new List<string> { "no kept record is marked as the target of the repoint for: " + string.Join(", ", withoutTarget) + ". References of surviving rows to deleted records of these tables would be emptied. Mark one kept record per table as the target, then build the plan again" });
        }

        if (unfinished is not null && await IsRunAliveAsync(connection, unfinished.Value, cancellationToken))
        {
            return new CleanupRunResult(Guid.Empty, connection.Database, plan.ProfileName, dryRun, started, DateTimeOffset.Now,
                "run-in-progress", 0, 0, 0, 0, stepResults, invariants,
                new List<string> { $"run {unfinished.Value} of this database is being executed right now by another cleanup: it reported itself alive less than {HeartbeatStaleSeconds / 60} minute(s) ago. Starting a second one would run the same steps twice. Wait for it, or cancel the run if you know the process behind it is gone" });
        }

        var probes = BuildOrphanProbes(introspection);
        int lanes = OrphanProbeLanes;
        Guid runId;
        Snapshot before;
        long materialized;
        var alreadyDone = new HashSet<int>();

        var carried = unfinished is null ? null : await ReadResumeStateAsync(connection, unfinished.Value, cancellationToken);
        if (unfinished is not null
            && (carried is null
                || !string.Equals(carried.Fingerprint, liveFingerprint, StringComparison.OrdinalIgnoreCase)))
        {
            notes.Add($"run {unfinished.Value} cannot be continued: its journal holds no finished preparation, no decisions of its own or a different schema, so it is closed and the cleanup starts a new one");
            await RevertIndexChangesAsync(connection, unfinished.Value, notes, cancellationToken);
            await ExecuteAsync(connection, "UPDATE _ch_cleanup_run SET Status = 'cancelled', FinishedOn = SYSDATETIME() WHERE Id = '" + unfinished.Value + "'", cancellationToken);
            carried = null;
            unfinished = null;
        }

        if (carried is not null)
        {
            runId = unfinished!.Value;
            before = carried.Before;
            alreadyDone = carried.FinishedSteps;
            materialized = carried.Materialized;
            plan = carried.Plan;
            profile = carried.Profile;
            notes.Add($"the cleanup carries on from what the database records: the plan and the decisions are restored from the journal of run {runId}, {alreadyDone.Count} of {plan.Steps.Count} step(s) are already marked done, the working sets are reused as they are");
            await ExecuteAsync(connection, "UPDATE _ch_cleanup_run SET Status = 'running' WHERE Id = '" + runId + "'", cancellationToken);
        }
        else
        {
            runId = Guid.NewGuid();
            await InsertRunAsync(connection, runId, plan, profile, dryRun, cancellationToken);
            await SetPhaseAsync(connection, runId, "measuring the database before the run", cancellationToken);
            before = await SnapshotAsync(connection, builder.ConnectionString, probes, lanes, cancellationToken);
            await SaveBeforeAsync(connection, runId, before, cancellationToken);
            await SetPhaseAsync(connection, runId, $"writing the step list: {plan.Steps.Count:N0} step(s)", cancellationToken);
            await InsertStepsAsync(connection, runId, plan, cancellationToken);
            materialized = await MaterializeAsync(connection, runId, introspection, plan, profile, notes, cancellationToken);
            await ExecuteAsync(connection, "UPDATE _ch_cleanup_run SET MaterializedRows = " + materialized + ", MaterializedOn = SYSDATETIME() WHERE Id = '" + runId + "'", cancellationToken);
            await SetPhaseAsync(connection, runId, string.Empty, cancellationToken);
        }

        await using var heartbeat = new RunHeartbeat(builder.ConnectionString, runId);

        long affectedTotal = 0;
        if (dryRun)
        {
            foreach (var step in plan.Steps)
            {
                long planned = await CountStagingAsync(connection, introspection, profile, step, cancellationToken);
                stepResults.Add(new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), step.Strategy.ToString(), planned, 0, "dry-run", null));
                await MarkStepAsync(connection, null, runId, step.Order, "skipped", planned, 0, "dry run", cancellationToken);
            }
            await CloseRunAsync(connection, runId, "dry-run", cancellationToken);
        }
        else
        {
            if (RestoreDisabledIndexes)
            {
                await RestoreDisabledIndexesAsync(connection, runId, plan, alreadyDone, notes, cancellationToken);
            }
            if (RebuildEmptyFilteredIndexes)
            {
                await RebuildEmptyFilteredIndexesAsync(connection, runId, plan, alreadyDone, notes, cancellationToken);
            }

            var supervisor = await ReadSupervisorContactAsync(connection, cancellationToken);
            var supervisorUnit = await ReadSupervisorUnitAsync(connection, cancellationToken);
            var ownCompany = await ReadOwnCompanyAccountAsync(connection, profile, cancellationToken);
            foreach (var step in plan.Steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (alreadyDone.Contains(step.Order))
                {
                    continue;
                }
                if (!await ObjectExistsAsync(connection, step.Table, cancellationToken))
                {
                    stepResults.Add(new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), step.Strategy.ToString(), 0, 0, "skipped", "the table no longer exists: the schema changed after the plan was built"));
                    await MarkStepAsync(connection, null, runId, step.Order, "skipped", 0, 0, "table is gone", cancellationToken);
                    continue;
                }

                if (step.ParentTable is not null && !await ObjectExistsAsync(connection, step.ParentTable, cancellationToken))
                {
                    stepResults.Add(new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), step.Strategy.ToString(), 0, 0, "skipped", "the referenced table no longer exists: the schema changed after the plan was built"));
                    await MarkStepAsync(connection, null, runId, step.Order, "skipped", 0, 0, "referenced table is gone", cancellationToken);
                    continue;
                }

                long planned = await CountStagingAsync(connection, introspection, profile, step, cancellationToken);
                if (planned == 0)
                {
                    stepResults.Add(new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), step.Strategy.ToString(), 0, 0, "skipped", "nothing to do"));
                    await MarkStepAsync(connection, null, runId, step.Order, "skipped", 0, 0, "nothing to do", cancellationToken);
                    continue;
                }

                try
                {
                    long affected = 0;
                    int attempt = 0;
                    var releasedConstraints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    while (true)
                    {
                        try
                        {
                            affected = await RunStepAsync(connection, introspection, runId, step, supervisor, supervisorUnit, ownCompany, planned, profile, SuspendUpdateTriggers, cancellationToken);
                            break;
                        }
                        catch (SqlException transientError) when (IsTransient(transientError) && attempt < TransientRetries)
                        {
                            attempt++;
                            notes.Add($"step {step.Order} {step.Table}: {DescribeTransient(transientError)} on attempt {attempt}, retrying after {attempt} second(s); another process holds locks on this database");
                            await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
                        }
                        catch (SqlException conflict) when (IsReferenceConflict(conflict) && releasedConstraints.Count < ReferenceConflictReleases)
                        {
                            string? constraint = ReadConflictingConstraint(conflict);
                            if (constraint is null || !releasedConstraints.Add(constraint))
                            {
                                throw;
                            }
                            string? released = await ReleaseConflictingReferenceAsync(connection, step, constraint, cancellationToken);
                            if (released is null)
                            {
                                throw;
                            }
                            notes.Add($"step {step.Order} {step.Table}: foreign key {constraint} held the delete back because a row still pointed at a record this run deletes, which the plan could not see when it was built {(int)(DateTimeOffset.Now - started).TotalMinutes} minute(s) earlier; the step was repeated after deleting {released}, because the record it described is deleted by this run and no reference can take its place");
                        }
                    }
                    affectedTotal += affected;
                    stepResults.Add(new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), step.Strategy.ToString(), planned, affected, "done", null));
                }
                catch (SqlException ex)
                {
                    stepResults.Add(new CleanupStepResult(step.Order, step.Table, step.Action.ToString(), step.Strategy.ToString(), planned, 0, "failed", ex.Message));
                    await MarkStepAsync(connection, null, runId, step.Order, "failed", planned, 0, ex.Message, cancellationToken);
                    await CloseRunAsync(connection, runId, "failed", cancellationToken);
                    var failedAfter = await SnapshotAsync(connection, builder.ConnectionString, probes, lanes, cancellationToken);
                    invariants.AddRange(await VerifyAsync(connection, plan, before, failedAfter, false, profile, cancellationToken));
                    notes.Add("the working sets are kept in the database because the run failed: they show what the plan had marked, and the next run reuses their names");
                    notes.Add("the indexes this run rebuilt stay rebuilt while the run is open, because the next run searches by them: they are returned to the state they were found in when the run finishes or is cancelled");
                    return new CleanupRunResult(runId, connection.Database, plan.ProfileName, false, started, DateTimeOffset.Now,
                        "failed", materialized, affectedTotal, before.TotalRows, failedAfter.TotalRows, stepResults, invariants, notes);
                }
            }
            await RevertIndexChangesAsync(connection, runId, notes, cancellationToken);
            await CloseRunAsync(connection, runId, "done", cancellationToken);
        }

        var after = await SnapshotAsync(connection, builder.ConnectionString, probes, lanes, cancellationToken);
        invariants.AddRange(await VerifyAsync(connection, plan, before, after, dryRun, profile, cancellationToken));
        await SaveOutcomeAsync(connection, runId, after.TotalRows, affectedTotal, invariants, cancellationToken);
        if (invariants.All(i => i.Passed) && !dryRun)
        {
            notes.Add(await ReleaseWorkingSetsAsync(connection, cancellationToken));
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
            notes.Add(await RemoveJournalAsync(connection, cancellationToken));
        }

        return new CleanupRunResult(
            runId,
            connection.Database,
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
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!connectionString.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
        {
            builder.TrustServerCertificate = true;
        }

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        if (!await ObjectExistsAsync(connection, "_ch_cleanup_run", cancellationToken))
        {
            return null;
        }

        var open = await ReadUnfinishedRunAsync(connection, cancellationToken);
        if (open is null)
        {
            return null;
        }

        var carried = await ReadResumeStateAsync(connection, open.Value, cancellationToken);
        if (carried is null)
        {
            return null;
        }

        return new CleanupOpenRun(open.Value, carried.Plan, carried.Profile, carried.FinishedSteps.Count, true, await ReadOutcomeAsync(connection, open.Value, cancellationToken));
    }

    public async Task<CleanupOpenRun?> ReadLastPlanAsync(string connectionString, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!connectionString.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
        {
            builder.TrustServerCertificate = true;
        }

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        if (!await ObjectExistsAsync(connection, "_ch_cleanup_run", cancellationToken))
        {
            return null;
        }

        const string sql = @"
SELECT TOP 1 r.Id
FROM _ch_cleanup_run r
WHERE r.ProfileJson IS NOT NULL
  AND EXISTS (SELECT 1 FROM _ch_cleanup_step s WHERE s.RunId = r.Id AND s.UsesStaging IS NOT NULL)
ORDER BY r.StartedOn DESC";
        var value = await ScalarAsync(connection, sql, cancellationToken);
        if (value is not Guid runId)
        {
            return null;
        }

        var carried = await ReadPlanOfRunAsync(connection, runId, cancellationToken);
        if (carried is null)
        {
            return null;
        }

        bool stillOpen = (await ReadUnfinishedRunAsync(connection, cancellationToken)) == runId;
        return new CleanupOpenRun(
            runId,
            carried.Plan,
            carried.Profile,
            stillOpen ? carried.FinishedSteps.Count : 0,
            stillOpen,
            await ReadOutcomeAsync(connection, runId, cancellationToken));
    }

    public async Task<CleanupRunProgress> ReadProgressAsync(string connectionString, int afterStep, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!connectionString.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
        {
            builder.TrustServerCertificate = true;
        }

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var empty = new CleanupRunProgress(false, false, 0, 0, 0, string.Empty, string.Empty, string.Empty, Array.Empty<CleanupStepTrace>());
        if (!await ObjectExistsAsync(connection, "_ch_cleanup_run", cancellationToken))
        {
            return empty;
        }

        await EnsureHeartbeatColumnAsync(connection, cancellationToken);

        string headSql = $@"
DECLARE @run uniqueidentifier = (SELECT TOP 1 Id FROM _ch_cleanup_run WHERE Status = 'running' ORDER BY StartedOn DESC);
IF @run IS NULL
    SELECT CONVERT(bit, 0) AS Running, CONVERT(bigint, 0) AS Finished, CONVERT(bigint, 0) AS Total,
           CONVERT(bigint, 0) AS Touched, CONVERT(sysname, '') AS TableName, CONVERT(nvarchar(40), '') AS ActionName,
           CONVERT(nvarchar(200), '') AS Phase, CONVERT(bit, 0) AS Alive;
ELSE
    SELECT CONVERT(bit, 1) AS Running,
        (SELECT COUNT_BIG(*) FROM _ch_cleanup_step WHERE RunId = @run AND Status IN ('done', 'skipped', 'failed')) AS Finished,
        (SELECT TOP 1 StepCount FROM _ch_cleanup_run WHERE Id = @run) AS Total,
        (SELECT ISNULL(SUM(AffectedRows), 0) FROM _ch_cleanup_step WHERE RunId = @run) AS Touched,
        ISNULL((SELECT TOP 1 TableName FROM _ch_cleanup_step WHERE RunId = @run AND StartedOn IS NOT NULL ORDER BY StartedOn DESC, StepNumber DESC), '') AS TableName,
        ISNULL((SELECT TOP 1 ActionName FROM _ch_cleanup_step WHERE RunId = @run AND StartedOn IS NOT NULL ORDER BY StartedOn DESC, StepNumber DESC), '') AS ActionName,
        ISNULL((SELECT TOP 1 Phase FROM _ch_cleanup_run WHERE Id = @run), '') AS Phase,
        ISNULL((SELECT TOP 1 CASE WHEN HeartbeatOn IS NOT NULL AND DATEDIFF(second, HeartbeatOn, SYSDATETIME()) <= {HeartbeatStaleSeconds} THEN CONVERT(bit, 1) ELSE CONVERT(bit, 0) END
                  FROM _ch_cleanup_run WHERE Id = @run), CONVERT(bit, 0)) AS Alive;";

        bool running;
        bool alive;
        long finished, total, touched;
        string table, action, phase;
        await using (var command = new SqlCommand(headSql, connection) { CommandTimeout = 0 })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return empty;
            }

            running = reader.GetBoolean(0);
            finished = reader.GetInt64(1);
            total = reader.IsDBNull(2) ? 0 : Convert.ToInt64(reader.GetValue(2));
            touched = reader.GetInt64(3);
            table = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
            action = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);
            phase = reader.IsDBNull(6) ? string.Empty : reader.GetString(6);
            alive = !reader.IsDBNull(7) && reader.GetBoolean(7);
        }

        if (!running)
        {
            return empty;
        }

        var recent = new List<CleanupStepTrace>();
        const string stepsSql = @"
DECLARE @run uniqueidentifier = (SELECT TOP 1 Id FROM _ch_cleanup_run WHERE Status = 'running' ORDER BY StartedOn DESC);
SELECT TOP 200 StepNumber, TableName, ActionName, Status, ISNULL(AffectedRows, 0),
       ISNULL(DATEDIFF(millisecond, StartedOn, ISNULL(FinishedOn, SYSDATETIME())) / 1000.0, 0)
FROM _ch_cleanup_step
WHERE RunId = @run AND StartedOn IS NOT NULL AND StepNumber > @after
ORDER BY StepNumber";
        await using (var command = new SqlCommand(stepsSql, connection) { CommandTimeout = 0 })
        {
            command.Parameters.AddWithValue("@after", afterStep);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                recent.Add(new CleanupStepTrace(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt64(4),
                    Convert.ToDouble(reader.GetValue(5))));
            }
        }

        return new CleanupRunProgress(true, alive, finished, total, touched, table, action, phase, recent);
    }

    public async Task<IReadOnlyList<string>> ReadOtherSessionsAsync(string connectionString, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!connectionString.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
        {
            builder.TrustServerCertificate = true;
        }

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = @"
SELECT ISNULL(s.program_name, '(unnamed)') AS Program, ISNULL(s.host_name, '(unknown host)') AS HostName, COUNT(*) AS Sessions
FROM sys.dm_exec_sessions s
WHERE s.database_id = DB_ID() AND s.session_id <> @@SPID AND s.is_user_process = 1
GROUP BY s.program_name, s.host_name
ORDER BY COUNT(*) DESC";
        var found = new List<string>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add($"{reader.GetString(0)} from {reader.GetString(1)}: {reader.GetInt32(2)} session(s)");
        }

        return found;
    }

    public async Task<string> DisconnectOtherSessionsAsync(string connectionString, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!connectionString.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
        {
            builder.TrustServerCertificate = true;
        }

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = @"
SET NOCOUNT ON;
DECLARE @closed int = 0;
DECLARE @failed int = 0;
DECLARE @session int;
DECLARE sessions CURSOR LOCAL FAST_FORWARD FOR
    SELECT s.session_id
    FROM sys.dm_exec_sessions s
    WHERE s.database_id = DB_ID() AND s.session_id <> @@SPID AND s.is_user_process = 1;
OPEN sessions;
FETCH NEXT FROM sessions INTO @session;
WHILE @@FETCH_STATUS = 0
BEGIN
    BEGIN TRY
        EXEC('KILL ' + @session);
        SET @closed = @closed + 1;
    END TRY
    BEGIN CATCH
        SET @failed = @failed + 1;
    END CATCH
    FETCH NEXT FROM sessions INTO @session;
END
CLOSE sessions;
DEALLOCATE sessions;
SELECT @closed AS Closed, @failed AS Failed;";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        int closed = 0;
        int failed = 0;
        if (await reader.ReadAsync(cancellationToken))
        {
            closed = reader.GetInt32(0);
            failed = reader.GetInt32(1);
        }

        return failed == 0
            ? $"{closed} connection(s) closed"
            : $"{closed} connection(s) closed, {failed} refused to close";
    }

    public async Task<string> CancelOpenRunAsync(string connectionString, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!connectionString.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
        {
            builder.TrustServerCertificate = true;
        }

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await EnsureJournalAsync(connection, cancellationToken);

        var open = await ReadUnfinishedRunAsync(connection, cancellationToken);
        if (open is null)
        {
            return "no open run in this database";
        }

        var indexNotes = new List<string>();
        await RevertIndexChangesAsync(connection, open.Value, indexNotes, cancellationToken);

        long pendingSchemaChanges = Convert.ToInt64(await ScalarAsync(
            connection,
            "SELECT COUNT_BIG(*) FROM _ch_cleanup_schema_change WHERE RunId = '" + open.Value + "' AND RevertedOn IS NULL",
            cancellationToken));
        if (pendingSchemaChanges > 0)
        {
            return $"run {open.Value} still holds {pendingSchemaChanges} schema change(s) that were never reverted: apply the revert script before closing it";
        }

        await ExecuteAsync(connection, "UPDATE _ch_cleanup_step SET Status = 'cancelled', FinishedOn = SYSDATETIME() WHERE RunId = '" + open.Value + "' AND Status IN ('pending', 'running')", cancellationToken);
        await CloseRunAsync(connection, open.Value, "cancelled", cancellationToken);
        if (indexNotes.Count > 0)
        {
            return $"run {open.Value} closed as cancelled; " + string.Join("; ", indexNotes);
        }
        return $"run {open.Value} closed as cancelled";
    }

    private static async Task<long> MaterializeAsync(
        SqlConnection connection,
        Guid runId,
        SchemaIntrospectionResult introspection,
        CleanupPlan plan,
        CleanupProfile profile,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        long total = 0;
        var deleteSteps = plan.Steps
            .Where(s => s.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows or CleanupAction.DeleteOrphans)
            .ToList();
        var tables = deleteSteps
            .GroupBy(s => s.Table, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Min(s => s.Order))
            .ToList();

        await SetPhaseAsync(connection, runId, $"preparing the working sets: {tables.Count:N0} table(s)", cancellationToken);
        foreach (var group in tables.Where(g => g.Any(s => s.UsesStaging)))
        {
            if (await ObjectExistsAsync(connection, group.Key, cancellationToken))
            {
                await CreateStagingAsync(connection, StagingPrefix + group.Key, cancellationToken);
                await CreateStagingAsync(connection, FrontierPrefix + group.Key, cancellationToken);
                await CreateStagingAsync(connection, PendingPrefix + group.Key, cancellationToken);
            }
        }

        var staged = await StagedTablesAsync(connection, tables, notes, cancellationToken);
        var outgoing = BuildOutgoing(staged, notes);
        await ProtectAsync(connection, runId, staged, outgoing, profile, notes, cancellationToken);
        total += await CollectAsync(connection, runId, staged, outgoing, profile, notes, cancellationToken);
        await ReleaseKeptLinksAsync(connection, runId, introspection, outgoing, profile, notes, cancellationToken);

        foreach (var step in plan.Steps.Where(s => s.Action is CleanupAction.ReverseGarbageCollect or CleanupAction.CollectOwnedRows))
        {
            if (step.Column is null || step.ParentTable is null)
            {
                continue;
            }

            string staging = ReverseStagingPrefix + step.Table;
            await CreateStagingAsync(connection, staging, cancellationToken);
            string parentStaging = StagingPrefix + step.ParentTable;
            if (!await ObjectExistsAsync(connection, parentStaging, cancellationToken))
            {
                notes.Add($"step {step.Order}: reverse set for {step.Table} skipped, {parentStaging} does not exist");
                continue;
            }

            string insert = $@"
INSERT INTO {Quote(staging)} (Id)
SELECT DISTINCT p.{Quote(step.Column)}
FROM {Quote(step.ParentTable)} p
JOIN {Quote(parentStaging)} d ON d.Id = p.Id
WHERE p.{Quote(step.Column)} IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM {Quote(staging)} s WHERE s.Id = p.{Quote(step.Column)})";
            total += await ExecuteAsync(connection, insert, cancellationToken);
        }

        return total;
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

    private static async Task ProtectAsync(
        SqlConnection connection,
        Guid runId,
        Dictionary<string, List<CleanupPlanStep>> staged,
        Dictionary<string, List<CleanupPlanStep>> outgoing,
        CleanupProfile profile,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        foreach (string table in staged.Keys)
        {
            await CreateStagingAsync(connection, KeepPrefix + table, cancellationToken);
            await CreateStagingAsync(connection, KeepFrontierPrefix + table, cancellationToken);
            await CreateStagingAsync(connection, KeepPendingPrefix + table, cancellationToken);
        }

        var queue = new Queue<string>();
        var queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (string table in staged.Keys)
        {
            var ids = KeptWithDataIds(profile, table);
            if (ids.Count == 0)
            {
                continue;
            }

            var values = ids.Select(id => "'" + id.Replace("'", "''") + "'");
            string seed = $@"
INSERT INTO {Quote(KeepPendingPrefix + table)} (Id)
SELECT DISTINCT t.Id
FROM {Quote(table)} t
WHERE t.Id IN ({string.Join(", ", values)})
  AND NOT EXISTS (SELECT 1 FROM {Quote(KeepPrefix + table)} d WHERE d.Id = t.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(KeepPendingPrefix + table)} q WHERE q.Id = t.Id)";
            if (await ExecuteAsync(connection, seed, cancellationToken) > 0 && queued.Add(table))
            {
                queue.Enqueue(table);
            }
        }

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string table = queue.Dequeue();
            queued.Remove(table);
            await SetPhaseAsync(connection, runId, $"protecting kept records: {table}, {total:N0} row(s) held, {queue.Count:N0} table(s) queued", cancellationToken);
            long promoted = await PromoteAsync(connection, table, KeepPrefix, KeepFrontierPrefix, KeepPendingPrefix, cancellationToken);
            if (promoted == 0)
            {
                continue;
            }

            total += promoted;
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

                string filter = step.FilterColumn is null || step.FilterValue is null
                    ? string.Empty
                    : $" AND c.{Quote(step.FilterColumn)} = '{step.FilterValue.Replace("'", "''")}'";
                string push = $@"
INSERT INTO {Quote(KeepPendingPrefix + step.Table)} (Id)
SELECT DISTINCT c.Id
FROM {Quote(step.Table)} c
JOIN {Quote(KeepFrontierPrefix + step.ParentTable)} f ON f.Id = c.{Quote(step.Column)}
WHERE NOT EXISTS (SELECT 1 FROM {Quote(KeepPrefix + step.Table)} d WHERE d.Id = c.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(KeepPendingPrefix + step.Table)} q WHERE q.Id = c.Id){filter}";
                if (await ExecuteAsync(connection, push, cancellationToken) > 0 && queued.Add(step.Table))
                {
                    queue.Enqueue(step.Table);
                }
            }
        }

        await ReleaseFrontierAsync(connection, KeepFrontierPrefix, cancellationToken);
        await ReleaseFrontierAsync(connection, KeepPendingPrefix, cancellationToken);
        if (total > 0)
        {
            notes.Add($"{total:N0} row(s) are held back because they belong to a record kept with its data: they stay out of the delete set and their links to deleted records are released");
        }
    }

    private static async Task ReleaseKeptLinksAsync(
        SqlConnection connection,
        Guid runId,
        SchemaIntrospectionResult introspection,
        Dictionary<string, List<CleanupPlanStep>> outgoing,
        CleanupProfile profile,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var ownCompany = await ReadOwnCompanyAccountAsync(connection, profile, cancellationToken);
        var carrying = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var edges in outgoing.Values)
        {
            foreach (var step in edges)
            {
                if (carrying.Contains(step.Table))
                {
                    continue;
                }

                string keep = KeepPrefix + step.Table;
                if (!await ObjectExistsAsync(connection, keep, cancellationToken))
                {
                    continue;
                }

                long rows = Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT_BIG(*) FROM {Quote(keep)}", cancellationToken));
                if (rows > 0)
                {
                    carrying.Add(step.Table);
                }
            }
        }

        if (carrying.Count == 0)
        {
            return;
        }

        var dropped = new List<string>();
        long released = 0;
        long forced = 0;
        for (int pass = 0; pass < OrphanPassLimit; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await SetPhaseAsync(connection, runId, $"releasing links of kept rows: pass {pass + 1} of {OrphanPassLimit}, {released:N0} released so far", cancellationToken);
            long moved = 0;
            foreach (var edges in outgoing.Values)
            {
                foreach (var step in edges)
                {
                    if (step.Column is null || step.ParentTable is null || !carrying.Contains(step.Table))
                    {
                        continue;
                    }

                    string join = $@"
FROM {Quote(step.Table)} c
JOIN {Quote(KeepPrefix + step.Table)} k ON k.Id = c.Id
JOIN {Quote(StagingPrefix + step.ParentTable)} d ON d.Id = c.{Quote(step.Column)}";
                    string? replacement = ReplacementFor(step.ParentTable, ownCompany);
                    bool nullable = IsNullableColumn(introspection, step.Table, step.Column);
                    if (nullable || replacement is not null)
                    {
                        string value = replacement is not null ? "'" + replacement + "'" : "NULL";
                        long cleared = await ExecuteAsync(connection, $"UPDATE c SET c.{Quote(step.Column)} = {value}{join}", cancellationToken);
                        moved += cleared;
                        released += cleared;
                        continue;
                    }

                    long given = await ExecuteAsync(connection, $@"
INSERT INTO {Quote(StagingPrefix + step.Table)} (Id)
SELECT DISTINCT c.Id{join}
WHERE NOT EXISTS (SELECT 1 FROM {Quote(StagingPrefix + step.Table)} s WHERE s.Id = c.Id)", cancellationToken);
                    if (given == 0)
                    {
                        continue;
                    }

                    await ExecuteAsync(connection, $@"
DELETE k
FROM {Quote(KeepPrefix + step.Table)} k
JOIN {Quote(StagingPrefix + step.Table)} s ON s.Id = k.Id", cancellationToken);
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

        if (released > 0)
        {
            notes.Add($"{released:N0} link(s) of held back rows were released: the column was emptied or moved to the supervisor so the parent row can go");
        }

        if (forced > 0)
        {
            notes.Add($"{forced:N0} held back row(s) are deleted after all because the column that points at a deleted record cannot be emptied and has no replacement: " + string.Join("; ", dropped.Distinct().Take(5)));
        }
    }

    private static string? ReplacementFor(string parentTable, Guid? ownCompany)
    {
        if (string.Equals(parentTable, "Contact", StringComparison.OrdinalIgnoreCase))
        {
            return SupervisorContactId;
        }

        if (string.Equals(parentTable, "SysAdminUnit", StringComparison.OrdinalIgnoreCase))
        {
            return SupervisorUserId;
        }

        if (string.Equals(parentTable, AccountTable, StringComparison.OrdinalIgnoreCase) && ownCompany is not null)
        {
            return ownCompany.Value.ToString();
        }

        return null;
    }

    private static bool IsNullableColumn(SchemaIntrospectionResult introspection, string table, string column)
    {
        return introspection.ForeignKeys.Any(fk =>
            string.Equals(fk.ParentTable, table, StringComparison.OrdinalIgnoreCase)
            && string.Equals(fk.ParentColumn, column, StringComparison.OrdinalIgnoreCase)
            && fk.IsParentColumnNullable);
    }

    private static async Task<Dictionary<string, List<CleanupPlanStep>>> StagedTablesAsync(
        SqlConnection connection,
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

            if (!await ObjectExistsAsync(connection, group.Key, cancellationToken))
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

    private static async Task<long> CollectAsync(
        SqlConnection connection,
        Guid runId,
        Dictionary<string, List<CleanupPlanStep>> staged,
        Dictionary<string, List<CleanupPlanStep>> outgoing,
        CleanupProfile profile,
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
            await SetPhaseAsync(connection, runId, $"marking rows to delete: {pair.Key}, table {++seedDone:N0} of {staged.Count:N0}", cancellationToken);
            long seeded = 0;
            foreach (var step in pair.Value)
            {
                if (step.Action == CleanupAction.DeleteAllRows)
                {
                    seeded += await SeedAllRowsAsync(connection, step, profile, cancellationToken);
                    continue;
                }

                if (step.Action == CleanupAction.DeleteOrphans)
                {
                    seeded += await SeedOrphansAsync(connection, step, cancellationToken);
                }
            }

            if (seeded > 0 && queued.Add(pair.Key))
            {
                queue.Enqueue(pair.Key);
            }
        }

        while (queue.Count > 0)
        {
            string table = queue.Dequeue();
            queued.Remove(table);
            visits[table] = visits.TryGetValue(table, out int seen) ? seen + 1 : 1;
            await SetPhaseAsync(connection, runId, $"following links to delete: {table}, {total:N0} row(s) marked, {queue.Count:N0} table(s) queued", cancellationToken);

            long promoted = await PromoteFrontierAsync(connection, table, cancellationToken);
            if (promoted == 0)
            {
                continue;
            }

            total += promoted;
            if (!outgoing.TryGetValue(table, out var edges))
            {
                continue;
            }

            foreach (var step in edges)
            {
                edgesRun++;
                long added = await PushEdgeAsync(connection, step, profile, cancellationToken);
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
        await ReleaseFrontierAsync(connection, FrontierPrefix, cancellationToken);
        await ReleaseFrontierAsync(connection, PendingPrefix, cancellationToken);
        return total;
    }

    private static async Task<long> SeedAllRowsAsync(
        SqlConnection connection,
        CleanupPlanStep step,
        CleanupProfile profile,
        CancellationToken cancellationToken)
    {
        string keep = BuildKeepPredicate(profile, step.Table);
        string rootFilter = step.FilterColumn is null || step.FilterValue is null
            ? string.Empty
            : $" AND t.{Quote(step.FilterColumn)} = '{step.FilterValue.Replace("'", "''")}'";
        string sql = $@"
INSERT INTO {Quote(PendingPrefix + step.Table)} (Id)
SELECT DISTINCT t.Id
FROM {Quote(step.Table)} t
WHERE NOT EXISTS (SELECT 1 FROM {Quote(StagingPrefix + step.Table)} d WHERE d.Id = t.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(PendingPrefix + step.Table)} q WHERE q.Id = t.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(KeepPrefix + step.Table)} h WHERE h.Id = t.Id){keep}{rootFilter}";
        return await ExecuteAsync(connection, sql, cancellationToken);
    }

    private static async Task<long> SeedOrphansAsync(
        SqlConnection connection,
        CleanupPlanStep step,
        CancellationToken cancellationToken)
    {
        if (step.Column is null || step.ParentTable is null)
        {
            return 0;
        }

        string filter = step.FilterColumn is null || step.FilterValue is null
            ? string.Empty
            : $" AND c.{Quote(step.FilterColumn)} = '{step.FilterValue.Replace("'", "''")}'";
        string sql = $@"
INSERT INTO {Quote(PendingPrefix + step.Table)} (Id)
SELECT DISTINCT c.Id
FROM {Quote(step.Table)} c
LEFT JOIN {Quote(step.ParentTable)} p ON p.Id = c.{Quote(step.Column)}
WHERE c.{Quote(step.Column)} IS NOT NULL AND p.Id IS NULL{filter}
  AND NOT EXISTS (SELECT 1 FROM {Quote(StagingPrefix + step.Table)} d WHERE d.Id = c.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(PendingPrefix + step.Table)} q WHERE q.Id = c.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(KeepPrefix + step.Table)} h WHERE h.Id = c.Id)";
        return await ExecuteAsync(connection, sql, cancellationToken);
    }

    private static Task<long> PromoteFrontierAsync(
        SqlConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        return PromoteAsync(connection, table, StagingPrefix, FrontierPrefix, PendingPrefix, cancellationToken);
    }

    private static async Task<long> PromoteAsync(
        SqlConnection connection,
        string table,
        string mainPrefix,
        string frontierPrefix,
        string pendingPrefix,
        CancellationToken cancellationToken)
    {
        string frontier = Quote(frontierPrefix + table);
        string pending = Quote(pendingPrefix + table);
        string main = Quote(mainPrefix + table);
        string move = $@"
DELETE FROM {frontier};
INSERT INTO {frontier} (Id)
SELECT DISTINCT q.Id
FROM {pending} q
WHERE NOT EXISTS (SELECT 1 FROM {main} d WHERE d.Id = q.Id);
DELETE FROM {pending};";
        await ExecuteAsync(connection, move, cancellationToken);
        return await ExecuteAsync(connection, $"INSERT INTO {main} (Id) SELECT Id FROM {frontier}", cancellationToken);
    }

    private static async Task<long> PushEdgeAsync(
        SqlConnection connection,
        CleanupPlanStep step,
        CleanupProfile profile,
        CancellationToken cancellationToken)
    {
        if (step.Column is null || step.ParentTable is null)
        {
            return 0;
        }

        string filter = step.FilterColumn is null || step.FilterValue is null
            ? string.Empty
            : $" AND c.{Quote(step.FilterColumn)} = '{step.FilterValue.Replace("'", "''")}'";
        string childKeep = BuildKeepPredicate(profile, step.Table, "c");
        if (step.Table.StartsWith("Sys", StringComparison.OrdinalIgnoreCase))
        {
            var staying = KeptRowIds(profile, step.ParentTable);
            if (staying.Count > 0)
            {
                string stayingIds = string.Join(", ", staying.Select(id => "'" + id.Replace("'", "''") + "'"));
                childKeep += $" AND (c.{Quote(step.Column)} IS NULL OR c.{Quote(step.Column)} NOT IN ({stayingIds}))";
            }
        }
        string sql = $@"
INSERT INTO {Quote(PendingPrefix + step.Table)} (Id)
SELECT DISTINCT c.Id
FROM {Quote(step.Table)} c
JOIN {Quote(FrontierPrefix + step.ParentTable)} f ON f.Id = c.{Quote(step.Column)}
WHERE NOT EXISTS (SELECT 1 FROM {Quote(StagingPrefix + step.Table)} d WHERE d.Id = c.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(PendingPrefix + step.Table)} q WHERE q.Id = c.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(KeepPrefix + step.Table)} h WHERE h.Id = c.Id){filter}{childKeep}";
        return await ExecuteAsync(connection, sql, cancellationToken);
    }

    private static async Task ReleaseFrontierAsync(
        SqlConnection connection,
        string prefix,
        CancellationToken cancellationToken)
    {
        string sql = $@"
DECLARE @sql nvarchar(max) = N'';
SELECT @sql = @sql + N'DROP TABLE ' + QUOTENAME(t.name) + N';'
FROM sys.tables t
WHERE SCHEMA_NAME(t.schema_id) = 'dbo' AND t.name LIKE '{prefix}%';
IF @sql <> N'' EXEC sp_executesql @sql;";
        await ExecuteAsync(connection, sql, cancellationToken);
    }

    private static string BuildKeepPredicate(CleanupProfile profile, string table, string alias = "t")
    {
        string structural = StructuralKeepPredicate(table, alias);
        var ids = ProtectedIds(profile, table);
        if (ids.Count == 0)
        {
            return structural;
        }

        var values = ids.Select(id => "'" + id.Replace("'", "''") + "'");
        return structural + " AND " + alias + ".Id NOT IN (" + string.Join(", ", values) + ")";
    }

    private static string StructuralKeepPredicate(string table, string alias)
    {
        if (string.Equals(table, "SysAdminUnit", StringComparison.OrdinalIgnoreCase))
        {
            return $" AND {alias}.SysAdminUnitTypeValue IN ({AccountUnitTypes})";
        }

        return string.Empty;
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

    private static async Task<long> RunStepAsync(
        SqlConnection connection,
        SchemaIntrospectionResult introspection,
        Guid runId,
        CleanupPlanStep step,
        Guid? supervisor,
        Guid? supervisorUnit,
        Guid? ownCompany,
        long planned,
        CleanupProfile profile,
        bool suspendTriggers,
        CancellationToken cancellationToken)
    {
        long affected = 0;

        string heldBack = await HasRowsAsync(connection, KeepPrefix + step.Table, cancellationToken)
            ? $"NOT EXISTS (SELECT 1 FROM {Quote(KeepPrefix + step.Table)} h WHERE h.Id = t.Id)"
            : string.Empty;
        if (step.Action == CleanupAction.DeleteAllRows && !step.UsesStaging)
        {
            var plainConditions = new List<string>();
            if (heldBack.Length > 0)
            {
                plainConditions.Add(heldBack);
            }

            string plainSpared = CascadeOnlyExclusion(profile, step.Table, "t");
            if (plainSpared.Length > 0)
            {
                plainConditions.Add(plainSpared.Substring(" AND ".Length));
            }

            string plainHeld = plainConditions.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", plainConditions);
            while (true)
            {
                await using var plainTransaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
                string plainSql = $"DELETE TOP ({BatchSize}) t FROM {Quote(step.Table)} t{plainHeld}{SingleThread}";
                long plainBatch = await ExecuteAsync(connection, plainSql, cancellationToken, plainTransaction);
                affected += plainBatch;
                await MarkStepAsync(connection, plainTransaction, runId, step.Order, plainBatch == 0 ? "done" : "running", planned, affected, null, cancellationToken);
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
                ? Quote(StagingPrefix + step.Table)
                : Quote(StagingPrefix + step.ParentTable);
            string joinColumn = step.UsesStaging ? "Id" : step.Column ?? "Id";
            if (!step.UsesStaging && (step.Column is null || step.ParentTable is null))
            {
                return 0;
            }
            while (true)
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
                string top = step.Strategy == CleanupStrategy.SingleStatement ? string.Empty : $"TOP ({BatchSize}) ";
                var conditions = new List<string>();
                if (step.SelfReferenceColumn is not null)
                {
                    conditions.Add($"NOT EXISTS (SELECT 1 FROM {Quote(step.Table)} child WHERE child.{Quote(step.SelfReferenceColumn)} = t.Id)");
                }

                string spared = CascadeOnlyExclusion(profile, step.Table, "t");
                if (spared.Length > 0)
                {
                    conditions.Add(spared.Substring(" AND ".Length));
                }

                if (step.Table.StartsWith("Sys", StringComparison.OrdinalIgnoreCase) && step.Column is not null && step.ParentTable is not null)
                {
                    var staying = KeptRowIds(profile, step.ParentTable);
                    if (staying.Count > 0)
                    {
                        string stayingIds = string.Join(", ", staying.Select(id => "'" + id.Replace("'", "''") + "'"));
                        conditions.Add($"(t.{Quote(step.Column)} IS NULL OR t.{Quote(step.Column)} NOT IN ({stayingIds}))");
                    }
                }

                if (heldBack.Length > 0)
                {
                    conditions.Add(heldBack);
                }

                string where = conditions.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", conditions);
                string sql = $@"
DELETE {top}t
FROM {Quote(step.Table)} t
JOIN {staging} d ON d.Id = t.{Quote(joinColumn)}{where}{(top.Length == 0 ? string.Empty : SingleThread)}";
                long batch = await ExecuteAsync(connection, sql, cancellationToken, transaction);
                affected += batch;
                await MarkStepAsync(connection, transaction, runId, step.Order, batch == 0 ? "done" : "running", planned, affected, null, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                if (batch == 0)
                {
                    break;
                }
            }
            return affected;
        }

        if (step.Action is CleanupAction.ClearOrphanReference or CleanupAction.RepointOrphanAuthor)
        {
            if (step.Column is null || step.ParentTable is null)
            {
                return 0;
            }

            string clearFilter = step.FilterColumn is null || step.FilterValue is null
                ? string.Empty
                : $" AND c.{Quote(step.FilterColumn)} = '{step.FilterValue.Replace("'", "''")}'";
            Guid? author = step.Action == CleanupAction.RepointOrphanAuthor
                ? RepointTarget(profile, step.ParentTable) ?? supervisor
                : null;
            string newValue = author is not null
                ? "'" + author.Value + "'"
                : "NULL";
            await using var clearTransaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
            var clearSuspended = suspendTriggers && step.Action == CleanupAction.RepointOrphanAuthor
                ? await SuspendUpdateTriggersAsync(connection, clearTransaction, step.Table, cancellationToken)
                : new List<string>();
            string clearSql = $@"
UPDATE c SET c.{Quote(step.Column)} = {newValue}
FROM {Quote(step.Table)} c
LEFT JOIN {Quote(step.ParentTable)} p ON p.Id = c.{Quote(step.Column)}
WHERE c.{Quote(step.Column)} IS NOT NULL AND p.Id IS NULL{clearFilter}";
            affected = await ExecuteAsync(connection, clearSql, cancellationToken, clearTransaction);
            await ResumeTriggersAsync(connection, clearTransaction, step.Table, clearSuspended, cancellationToken);
            await MarkStepAsync(connection, clearTransaction, runId, step.Order, "done", planned, affected, null, cancellationToken);
            await clearTransaction.CommitAsync(cancellationToken);
            return affected;
        }

        if (step.Action is CleanupAction.CollectOwnedRows or CleanupAction.CollectOwnedHolderRows)
        {
            string ownedSetTable = step.Action == CleanupAction.CollectOwnedRows
                ? ReverseStagingPrefix + step.Table
                : ReverseStagingPrefix + (step.ParentTable ?? string.Empty);
            if (!await ObjectExistsAsync(connection, ownedSetTable, cancellationToken))
            {
                await MarkStepAsync(connection, null, runId, step.Order, "skipped", planned, 0, "the set of owned rows is gone", cancellationToken);
                return 0;
            }

            string ownedStaging = Quote(ownedSetTable);
            string stillHeld = string.Empty;
            if (step.Action == CleanupAction.CollectOwnedRows)
            {
                var holders = introspection.ForeignKeys
                    .Where(fk => string.Equals(fk.ReferencedTable, step.Table, StringComparison.OrdinalIgnoreCase))
                    .Where(fk => !string.Equals(fk.ParentTable, step.Table, StringComparison.OrdinalIgnoreCase))
                    .Where(fk => !fk.IsDisabled)
                    .GroupBy(fk => fk.ParentTable + "." + fk.ParentColumn, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .Select(fk => $"NOT EXISTS (SELECT 1 FROM {Quote(fk.ParentTable)} h WHERE h.{Quote(fk.ParentColumn)} = t.Id)")
                    .ToList();
                if (holders.Count > 0)
                {
                    stillHeld = " WHERE " + string.Join(" AND ", holders);
                }
            }

            await using var ownedTransaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
            string ownedSql = step.Action == CleanupAction.CollectOwnedRows
                ? $@"
DELETE t
FROM {Quote(step.Table)} t
JOIN {ownedStaging} d ON d.Id = t.Id{stillHeld}"
                : $@"
DELETE t
FROM {Quote(step.Table)} t
JOIN {ownedStaging} d ON d.Id = t.{Quote(step.Column!)}";
            affected += await ExecuteAsync(connection, ownedSql, cancellationToken, ownedTransaction);
            await MarkStepAsync(connection, ownedTransaction, runId, step.Order, "done", planned, affected, null, cancellationToken);
            await ownedTransaction.CommitAsync(cancellationToken);
            return affected;
        }

        if (step.Action == CleanupAction.ReverseGarbageCollect)
        {
            string staging = Quote(ReverseStagingPrefix + step.Table);
            var holders = introspection.ForeignKeys
                .Where(fk => string.Equals(fk.ReferencedTable, step.Table, StringComparison.OrdinalIgnoreCase))
                .Where(fk => !fk.IsDisabled)
                .GroupBy(fk => fk.ParentTable + "." + fk.ParentColumn, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .Select(fk => "SELECT " + Quote(fk.ParentColumn) + " AS Id FROM " + Quote(fk.ParentTable) + " WHERE " + Quote(fk.ParentColumn) + " IS NOT NULL")
                .ToList();
            string stillUsed = holders.Count == 0
                ? string.Empty
                : " WHERE NOT EXISTS (SELECT 1 FROM (" + string.Join(" UNION ALL ", holders) + ") refs WHERE refs.Id = t.Id)";
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
            string sql = $@"
DELETE t
FROM {Quote(step.Table)} t
JOIN {staging} d ON d.Id = t.Id{stillUsed}";
            affected = await ExecuteAsync(connection, sql, cancellationToken, transaction);
            await MarkStepAsync(connection, transaction, runId, step.Order, "done", planned, affected, null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return affected;
        }

        if (step.Action == CleanupAction.CollectUnusedBlobs)
        {
            string filter = UnusedBlobFilter(introspection, step.Table, profile.UnusedBlobMinBytes);
            while (true)
            {
                string sql = $"DELETE TOP ({BatchSize}) t FROM {Quote(step.Table)} t {filter}";
                long batch = await ExecuteAsync(connection, sql, cancellationToken);
                affected += batch;
                await MarkStepAsync(connection, null, runId, step.Order, "running", planned, affected, null, cancellationToken);
                if (batch < BatchSize)
                {
                    break;
                }
            }

            await MarkStepAsync(connection, null, runId, step.Order, "done", planned, affected, null, cancellationToken);
            return affected;
        }

        if (step.Action is CleanupAction.SetNull or CleanupAction.RepointToSupervisor)
        {
            if (step.Column is null || step.ParentTable is null)
            {
                return 0;
            }

            string parentStaging = StagingPrefix + step.ParentTable;
            if (!await ObjectExistsAsync(connection, parentStaging, cancellationToken))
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

            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
            var suspended = suspendTriggers && step.Action == CleanupAction.RepointToSupervisor
                ? await SuspendUpdateTriggersAsync(connection, transaction, step.Table, cancellationToken)
                : new List<string>();
            string survivors = string.Empty;
            if (step.Action == CleanupAction.SetNull && keepReplacement is not null)
            {
                var kept = KeptRowIds(profile, step.Table);
                if (kept.Count > 0)
                {
                    string ids = string.Join(", ", kept.Select(id => "'" + id.Replace("'", "''") + "'"));
                    string moveSql = $@"
UPDATE t SET t.{Quote(step.Column)} = '{keepReplacement.Value}'
FROM {Quote(step.Table)} t
JOIN {Quote(parentStaging)} p ON p.Id = t.{Quote(step.Column)}
WHERE t.Id IN ({ids}) AND t.Id <> '{keepReplacement.Value}'";
                    affected += await ExecuteAsync(connection, moveSql, cancellationToken, transaction);
                    survivors = $" WHERE t.Id NOT IN ({ids}) OR t.Id = '{keepReplacement.Value}'";
                }
            }

            string value = step.Action == CleanupAction.SetNull || replacement is null
                ? "NULL"
                : "'" + replacement.Value.ToString() + "'";
            string sql = $@"
UPDATE t SET t.{Quote(step.Column)} = {value}
FROM {Quote(step.Table)} t
JOIN {Quote(parentStaging)} p ON p.Id = t.{Quote(step.Column)}{survivors}";
            affected += await ExecuteAsync(connection, sql, cancellationToken, transaction);
            await ResumeTriggersAsync(connection, transaction, step.Table, suspended, cancellationToken);
            await MarkStepAsync(connection, transaction, runId, step.Order, "done", planned, affected, null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return affected;
        }

        return 0;
    }

    private static async Task<long> CountStagingAsync(
        SqlConnection connection,
        SchemaIntrospectionResult introspection,
        CleanupProfile profile,
        CleanupPlanStep step,
        CancellationToken cancellationToken)
    {
        if (step.Action == CleanupAction.CollectUnusedBlobs)
        {
            string countSql = $"SELECT COUNT_BIG(*) FROM {Quote(step.Table)} t {UnusedBlobFilter(introspection, step.Table, profile.UnusedBlobMinBytes)}";
            return Convert.ToInt64(await ScalarAsync(connection, countSql, cancellationToken));
        }

        if (step.Action == CleanupAction.DeleteAllRows && !step.UsesStaging)
        {
            return Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT_BIG(*) FROM {Quote(step.Table)}", cancellationToken));
        }

        if (!step.UsesStaging && step.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows)
        {
            if (step.Column is null || step.ParentTable is null)
            {
                return 0;
            }
            string parentSet = StagingPrefix + step.ParentTable;
            if (!await ObjectExistsAsync(connection, parentSet, cancellationToken))
            {
                return 0;
            }
            string directFilter = step.FilterColumn is null || step.FilterValue is null
                ? string.Empty
                : $" WHERE c.{Quote(step.FilterColumn)} = '{step.FilterValue.Replace("'", "''")}'";
            string direct = $"SELECT COUNT_BIG(*) FROM {Quote(step.Table)} c JOIN {Quote(parentSet)} p ON p.Id = c.{Quote(step.Column)}{directFilter}";
            return Convert.ToInt64(await ScalarAsync(connection, direct, cancellationToken));
        }

        string staging = step.Action switch
        {
            CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows or CleanupAction.DeleteOrphans => StagingPrefix + step.Table,
            CleanupAction.ReverseGarbageCollect or CleanupAction.CollectOwnedRows => ReverseStagingPrefix + step.Table,
            CleanupAction.CollectOwnedHolderRows => ReverseStagingPrefix + (step.ParentTable ?? string.Empty),
            _ => StagingPrefix + (step.ParentTable ?? string.Empty)
        };

        if (string.IsNullOrEmpty(staging) || !await ObjectExistsAsync(connection, staging, cancellationToken))
        {
            return 0;
        }

        if (step.Action is CleanupAction.SetNull or CleanupAction.RepointToSupervisor or CleanupAction.CollectOwnedHolderRows)
        {
            if (step.Column is null)
            {
                return 0;
            }
            string probe = $"SELECT COUNT_BIG(*) FROM {Quote(step.Table)} t JOIN {Quote(staging)} p ON p.Id = t.{Quote(step.Column)}";
            return Convert.ToInt64(await ScalarAsync(connection, probe, cancellationToken));
        }

        return Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT_BIG(*) FROM {Quote(staging)}", cancellationToken));
    }

    private static async Task<List<CleanupInvariantResult>> VerifyAsync(
        SqlConnection connection,
        CleanupPlan plan,
        Snapshot before,
        Snapshot after,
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
                $"orphan rows do not grow, counted across every foreign key including the disabled ones and across references resolved from platform metadata (before {before.Orphans})",
                $"{after.Orphans} after the run")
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
            if (!await ObjectExistsAsync(connection, staging, cancellationToken))
            {
                continue;
            }
            string spared = CascadeOnlyExclusion(profile, table, "t");
            string sql = $"SELECT COUNT_BIG(*) FROM {Quote(table)} t JOIN {Quote(staging)} d ON d.Id = t.Id"
                + (spared.Length > 0 ? " WHERE" + spared.Substring(" AND".Length) : string.Empty);
            leftovers += Convert.ToInt64(await ScalarAsync(connection, sql, cancellationToken));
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

    private static List<OrphanProbe> BuildOrphanProbes(SchemaIntrospectionResult introspection)
    {
        var tables = new HashSet<string>(introspection.Tables.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        var withId = new HashSet<string>(introspection.Tables.Where(t => t.HasIdColumn).Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        var probes = new Dictionary<string, OrphanProbe>(StringComparer.OrdinalIgnoreCase);

        foreach (var fk in introspection.ForeignKeys)
        {
            if (string.Equals(fk.ParentTable, fk.ReferencedTable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string key = fk.ParentTable + "." + fk.ParentColumn;
            probes[key] = new OrphanProbe(fk.ParentTable, fk.ParentColumn, fk.ReferencedTable, fk.ReferencedColumn, fk.IsDisabled ? "disabled foreign key" : "foreign key");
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
            probes[key] = new OrphanProbe(column.Table, column.Column, column.ReferencedTable, "Id", "reference without a foreign key");
        }

        return probes.Values.ToList();
    }

    private static async Task<Snapshot> SnapshotAsync(SqlConnection connection, string connectionString, List<OrphanProbe> probes, int lanes, CancellationToken cancellationToken)
    {
        string fingerprint = await ReadFingerprintAsync(connection, cancellationToken);
        long processRows = 0;
        if (await ObjectExistsAsync(connection, "SysProcessData", cancellationToken))
        {
            processRows = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT_BIG(*) FROM SysProcessData", cancellationToken));
        }

        long orphans = await CountOrphansAsync(connectionString, probes, lanes, cancellationToken);
        long totalRows = Convert.ToInt64(await ScalarAsync(connection, @"
SELECT ISNULL(SUM(p.row_count), 0)
FROM sys.dm_db_partition_stats p
JOIN sys.tables t ON t.object_id = p.object_id
WHERE p.index_id IN (0, 1) AND t.name NOT LIKE '[_]ch[_]%'", cancellationToken));
        return new Snapshot(fingerprint, processRows, orphans, totalRows);
    }

    private static async Task<long> CountOrphansAsync(string connectionString, List<OrphanProbe> probes, int lanes, CancellationToken cancellationToken)
    {
        if (probes.Count == 0)
        {
            return 0;
        }

        var batches = new List<List<OrphanProbe>>();
        for (int start = 0; start < probes.Count; start += OrphanProbeBatch)
        {
            batches.Add(probes.GetRange(start, Math.Min(OrphanProbeBatch, probes.Count - start)));
        }

        long total = 0;
        int next = -1;
        int laneCount = Math.Min(lanes < 1 ? 1 : lanes, batches.Count);
        var workers = new List<Task>(laneCount);
        for (int lane = 0; lane < laneCount; lane++)
        {
            workers.Add(Task.Run(async () =>
            {
                await using var laneConnection = new SqlConnection(connectionString);
                await laneConnection.OpenAsync(cancellationToken);
                while (true)
                {
                    int index = Interlocked.Increment(ref next);
                    if (index >= batches.Count)
                    {
                        break;
                    }
                    long counted = await CountOrphanBatchAsync(laneConnection, batches[index], cancellationToken);
                    Interlocked.Add(ref total, counted);
                }
            }, cancellationToken));
        }

        await Task.WhenAll(workers);
        return total;
    }

    private static async Task<long> CountOrphanBatchAsync(SqlConnection connection, List<OrphanProbe> batch, CancellationToken cancellationToken)
    {
        string sql = "SELECT " + string.Join(" + ", batch.Select(OrphanProbeSql));
        try
        {
            return Convert.ToInt64(await ScalarAsync(connection, sql, cancellationToken));
        }
        catch (SqlException)
        {
            long total = 0;
            foreach (var probe in batch)
            {
                if (connection.State != System.Data.ConnectionState.Open)
                {
                    await connection.OpenAsync(cancellationToken);
                }
                try
                {
                    total += Convert.ToInt64(await ScalarAsync(connection, "SELECT " + OrphanProbeSql(probe), cancellationToken));
                }
                catch (SqlException)
                {
                    continue;
                }
            }
            return total;
        }
    }

    private static string OrphanProbeSql(OrphanProbe probe)
    {
        return $"(SELECT COUNT_BIG(*) FROM {Quote(probe.Child)} c WHERE c.{Quote(probe.ChildColumn)} IS NOT NULL"
            + $" AND NOT EXISTS (SELECT 1 FROM {Quote(probe.Parent)} p WHERE p.{Quote(probe.ParentColumn)} = c.{Quote(probe.ChildColumn)}))";
    }

    private static async Task<string> ReadFingerprintAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var value = await ScalarAsync(connection, CleanupFingerprint.Sql, cancellationToken);
        return value?.ToString() ?? string.Empty;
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

    private static async Task<Guid?> ReadOwnCompanyAccountAsync(SqlConnection connection, CleanupProfile profile, CancellationToken cancellationToken)
    {
        if (!await ObjectExistsAsync(connection, AccountTable, cancellationToken))
        {
            return null;
        }

        var kept = KeptRowIds(profile, AccountTable);
        if (kept.Count == 0)
        {
            return null;
        }

        string values = string.Join(", ", kept.Select(id => "'" + id.Replace("'", "''") + "'"));
        string sql = $@"
SELECT TOP 1 a.Id
FROM {Quote(AccountTable)} a
WHERE a.Id IN ({values})
ORDER BY CASE WHEN a.TypeId = '{OwnCompanyAccountTypeId}' THEN 0 ELSE 1 END, a.Id";
        return await ScalarAsync(connection, sql, cancellationToken) is Guid found ? found : null;
    }

    private static async Task<Guid?> ReadSupervisorUnitAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = "SELECT TOP 1 Id FROM SysAdminUnit WHERE Name = 'Supervisor'";
        var value = await ScalarAsync(connection, sql, cancellationToken);
        return value is Guid id ? id : null;
    }

    private static async Task<Guid?> ReadSupervisorContactAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = "SELECT TOP 1 ContactId FROM SysAdminUnit WHERE Name = 'Supervisor' AND ContactId IS NOT NULL";
        var value = await ScalarAsync(connection, sql, cancellationToken);
        return value is Guid id ? id : null;
    }

    private static async Task EnsureJournalAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
IF OBJECT_ID('_ch_cleanup_run') IS NULL
CREATE TABLE _ch_cleanup_run (
    Id uniqueidentifier NOT NULL PRIMARY KEY,
    ProfileName nvarchar(100) NOT NULL,
    StartedOn datetime2 NOT NULL,
    FinishedOn datetime2 NULL,
    Status nvarchar(20) NOT NULL,
    SchemaFingerprint nvarchar(64) NOT NULL,
    DryRun bit NOT NULL,
    StepCount int NOT NULL,
    BeforeFingerprint nvarchar(64) NULL,
    BeforeProcessStateRows bigint NULL,
    BeforeOrphans bigint NULL,
    MaterializedRows bigint NULL,
    MaterializedOn datetime2 NULL,
    BeforeTotalRows bigint NULL,
    AfterTotalRows bigint NULL,
    RowsAffected bigint NULL,
    InvariantsJson nvarchar(max) NULL,
    ProfileJson nvarchar(max) NULL,
    Phase nvarchar(200) NULL,
    HeartbeatOn datetime2 NULL
);
IF OBJECT_ID('_ch_cleanup_step') IS NULL
CREATE TABLE _ch_cleanup_step (
    RunId uniqueidentifier NOT NULL,
    StepNumber int NOT NULL,
    TableName sysname NOT NULL,
    ActionName nvarchar(40) NOT NULL,
    Strategy nvarchar(40) NOT NULL,
    ColumnName sysname NULL,
    ParentTable sysname NULL,
    Status nvarchar(20) NOT NULL,
    PlannedRows bigint NULL,
    AffectedRows bigint NULL,
    StartedOn datetime2 NULL,
    FinishedOn datetime2 NULL,
    Verified bit NOT NULL,
    Message nvarchar(max) NULL,
    UsesStaging bit NULL,
    FilterColumn sysname NULL,
    FilterValue nvarchar(200) NULL,
    SelfReferenceColumn sysname NULL,
    TableClass nvarchar(40) NULL,
    CONSTRAINT PK_ch_cleanup_step PRIMARY KEY (RunId, StepNumber)
);
IF OBJECT_ID('_ch_cleanup_schema_change') IS NULL
CREATE TABLE _ch_cleanup_schema_change (
    Id uniqueidentifier NOT NULL PRIMARY KEY,
    RunId uniqueidentifier NOT NULL,
    ObjectName sysname NOT NULL,
    ChangeKind nvarchar(40) NOT NULL,
    AppliedOn datetime2 NOT NULL,
    RevertedOn datetime2 NULL,
    RevertScript nvarchar(max) NOT NULL
);";
        await ExecuteAsync(connection, sql, cancellationToken);
    }

    private static async Task<Guid?> ReadUnfinishedRunAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = "SELECT TOP 1 Id FROM _ch_cleanup_run WHERE FinishedOn IS NULL";
        var value = await ScalarAsync(connection, sql, cancellationToken);
        return value is Guid id ? id : null;
    }

    private static async Task EnsureResumeColumnsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
IF COL_LENGTH('_ch_cleanup_run', 'BeforeFingerprint') IS NULL ALTER TABLE _ch_cleanup_run ADD BeforeFingerprint nvarchar(64) NULL;
IF COL_LENGTH('_ch_cleanup_run', 'BeforeProcessStateRows') IS NULL ALTER TABLE _ch_cleanup_run ADD BeforeProcessStateRows bigint NULL;
IF COL_LENGTH('_ch_cleanup_run', 'BeforeOrphans') IS NULL ALTER TABLE _ch_cleanup_run ADD BeforeOrphans bigint NULL;
IF COL_LENGTH('_ch_cleanup_run', 'MaterializedRows') IS NULL ALTER TABLE _ch_cleanup_run ADD MaterializedRows bigint NULL;
IF COL_LENGTH('_ch_cleanup_run', 'Phase') IS NULL ALTER TABLE _ch_cleanup_run ADD Phase nvarchar(200) NULL;
IF COL_LENGTH('_ch_cleanup_run', 'HeartbeatOn') IS NULL ALTER TABLE _ch_cleanup_run ADD HeartbeatOn datetime2 NULL;
IF COL_LENGTH('_ch_cleanup_run', 'MaterializedOn') IS NULL ALTER TABLE _ch_cleanup_run ADD MaterializedOn datetime2 NULL;
IF COL_LENGTH('_ch_cleanup_run', 'ProfileJson') IS NULL ALTER TABLE _ch_cleanup_run ADD ProfileJson nvarchar(max) NULL;
IF COL_LENGTH('_ch_cleanup_step', 'UsesStaging') IS NULL ALTER TABLE _ch_cleanup_step ADD UsesStaging bit NULL;
IF COL_LENGTH('_ch_cleanup_step', 'FilterColumn') IS NULL ALTER TABLE _ch_cleanup_step ADD FilterColumn sysname NULL;
IF COL_LENGTH('_ch_cleanup_step', 'FilterValue') IS NULL ALTER TABLE _ch_cleanup_step ADD FilterValue nvarchar(200) NULL;
IF COL_LENGTH('_ch_cleanup_step', 'SelfReferenceColumn') IS NULL ALTER TABLE _ch_cleanup_step ADD SelfReferenceColumn sysname NULL;
IF COL_LENGTH('_ch_cleanup_step', 'TableClass') IS NULL ALTER TABLE _ch_cleanup_step ADD TableClass nvarchar(40) NULL;
IF COL_LENGTH('_ch_cleanup_run', 'BeforeTotalRows') IS NULL ALTER TABLE _ch_cleanup_run ADD BeforeTotalRows bigint NULL;
IF COL_LENGTH('_ch_cleanup_run', 'AfterTotalRows') IS NULL ALTER TABLE _ch_cleanup_run ADD AfterTotalRows bigint NULL;
IF COL_LENGTH('_ch_cleanup_run', 'RowsAffected') IS NULL ALTER TABLE _ch_cleanup_run ADD RowsAffected bigint NULL;
IF COL_LENGTH('_ch_cleanup_run', 'InvariantsJson') IS NULL ALTER TABLE _ch_cleanup_run ADD InvariantsJson nvarchar(max) NULL;";
        await ExecuteAsync(connection, sql, cancellationToken);
    }

    private static async Task<CleanupRunOutcome?> ReadOutcomeAsync(SqlConnection connection, Guid runId, CancellationToken cancellationToken)
    {
        string sql = $@"
SELECT Status, StartedOn, FinishedOn, BeforeTotalRows, AfterTotalRows, RowsAffected, MaterializedRows, InvariantsJson
FROM _ch_cleanup_run WHERE Id = '{runId}'";
        string status;
        DateTime startedOn;
        DateTime? finishedOn;
        long before, after, affected, materialized;
        string? invariantsJson;
        await using (var command = new SqlCommand(sql, connection) { CommandTimeout = 0 })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            status = reader.GetString(0);
            startedOn = reader.GetDateTime(1);
            finishedOn = reader.IsDBNull(2) ? null : reader.GetDateTime(2);
            before = reader.IsDBNull(3) ? 0 : reader.GetInt64(3);
            after = reader.IsDBNull(4) ? 0 : reader.GetInt64(4);
            affected = reader.IsDBNull(5) ? 0 : reader.GetInt64(5);
            materialized = reader.IsDBNull(6) ? 0 : reader.GetInt64(6);
            invariantsJson = reader.IsDBNull(7) ? null : reader.GetString(7);
        }

        var invariants = new List<CleanupInvariantResult>();
        if (invariantsJson is not null)
        {
            try
            {
                invariants = JsonSerializer.Deserialize<List<CleanupInvariantResult>>(invariantsJson, ResumeJson) ?? new List<CleanupInvariantResult>();
            }
            catch (JsonException ex)
            {
                invariants.Add(new CleanupInvariantResult("checks", false, "the checks of this run are readable", "the journal holds them in a shape this version cannot read: " + ex.Message));
            }
        }

        int done = 0;
        int skipped = 0;
        var failed = new List<string>();
        string stepSql = $"SELECT Status, StepNumber, TableName, ActionName, Message FROM _ch_cleanup_step WHERE RunId = '{runId}'";
        await using (var command = new SqlCommand(stepSql, connection) { CommandTimeout = 0 })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                string stepStatus = reader.GetString(0);
                if (stepStatus == "done")
                {
                    done++;
                }
                else if (stepStatus == "skipped")
                {
                    skipped++;
                }
                else if (stepStatus == "failed")
                {
                    failed.Add($"step {reader.GetInt32(1)} {reader.GetString(2)} {reader.GetString(3)}: {(reader.IsDBNull(4) ? string.Empty : reader.GetString(4))}");
                }
            }
        }

        return new CleanupRunOutcome(
            status,
            new DateTimeOffset(startedOn, TimeSpan.Zero),
            finishedOn is null ? null : new DateTimeOffset(finishedOn.Value, TimeSpan.Zero),
            before,
            after,
            affected,
            materialized,
            done,
            skipped,
            failed,
            invariants);
    }

    private static async Task<ResumeState?> ReadResumeStateAsync(SqlConnection connection, Guid runId, CancellationToken cancellationToken)
    {
        var state = await ReadPlanOfRunAsync(connection, runId, cancellationToken);
        return state is null || state.Before.Fingerprint.Length == 0 || !state.MaterializationFinished ? null : state;
    }

    private static async Task<ResumeState?> ReadPlanOfRunAsync(SqlConnection connection, Guid runId, CancellationToken cancellationToken)
    {
        string head = $@"
SELECT SchemaFingerprint, StepCount, BeforeFingerprint, BeforeProcessStateRows, BeforeOrphans, MaterializedRows,
       MaterializedOn, ProfileJson, ProfileName, DryRun, BeforeTotalRows
FROM _ch_cleanup_run WHERE Id = '{runId}'";
        string? fingerprint = null;
        int stepCount = 0;
        string? beforeFingerprint = null;
        long beforeProcess = 0;
        long beforeOrphans = 0;
        long beforeTotal = 0;
        long materialized = 0;
        bool materializedDone = false;
        string? profileJson = null;
        string profileName = string.Empty;
        await using (var command = new SqlCommand(head, connection) { CommandTimeout = 0 })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }
            fingerprint = reader.GetString(0);
            stepCount = reader.GetInt32(1);
            beforeFingerprint = reader.IsDBNull(2) ? null : reader.GetString(2);
            beforeProcess = reader.IsDBNull(3) ? 0 : reader.GetInt64(3);
            beforeOrphans = reader.IsDBNull(4) ? 0 : reader.GetInt64(4);
            materialized = reader.IsDBNull(5) ? 0 : reader.GetInt64(5);
            materializedDone = !reader.IsDBNull(6);
            profileJson = reader.IsDBNull(7) ? null : reader.GetString(7);
            profileName = reader.IsDBNull(8) ? string.Empty : reader.GetString(8);
            beforeTotal = reader.IsDBNull(10) ? 0 : reader.GetInt64(10);
        }

        if (profileJson is null)
        {
            return null;
        }

        CleanupProfile? profile;
        try
        {
            profile = JsonSerializer.Deserialize<CleanupProfile>(profileJson, ResumeJson);
        }
        catch (JsonException)
        {
            return null;
        }

        if (profile is null)
        {
            return null;
        }

        var finished = new HashSet<int>();
        var steps = new List<CleanupPlanStep>();
        string stepSql = $@"
SELECT StepNumber, TableName, ActionName, Strategy, ColumnName, ParentTable, Status,
       UsesStaging, FilterColumn, FilterValue, SelfReferenceColumn, TableClass
FROM _ch_cleanup_step WHERE RunId = '{runId}' ORDER BY StepNumber";
        await using (var command = new SqlCommand(stepSql, connection) { CommandTimeout = 0 })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                int number = reader.GetInt32(0);
                string status = reader.GetString(6);
                if (status is "done" or "skipped")
                {
                    finished.Add(number);
                }

                if (reader.IsDBNull(7)
                    || !Enum.TryParse<CleanupAction>(reader.GetString(2), out var action)
                    || !Enum.TryParse<CleanupStrategy>(reader.GetString(3), out var strategy)
                    || !Enum.TryParse<CleanupTableClass>(reader.IsDBNull(11) ? string.Empty : reader.GetString(11), out var tableClass))
                {
                    return null;
                }

                steps.Add(new CleanupPlanStep(
                    number,
                    reader.GetString(1),
                    tableClass,
                    action,
                    strategy,
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    0,
                    0,
                    0,
                    reader.GetBoolean(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    "restored from the journal of the run this one continues"));
            }
        }

        if (steps.Count != stepCount)
        {
            return null;
        }

        var plan = new CleanupPlan(
            connection.Database,
            profileName,
            DateTimeOffset.Now,
            fingerprint,
            profile.Roots,
            Array.Empty<string>(),
            steps,
            Array.Empty<CleanupTriggerDecision>(),
            Array.Empty<string>(),
            Array.Empty<string>());

        return new ResumeState(fingerprint, stepCount, new Snapshot(beforeFingerprint ?? string.Empty, beforeProcess, beforeOrphans, beforeTotal), finished, materialized, plan, profile, materializedDone);
    }

    private sealed record ResumeState(
        string Fingerprint,
        int StepCount,
        Snapshot Before,
        HashSet<int> FinishedSteps,
        long Materialized,
        CleanupPlan Plan,
        CleanupProfile Profile,
        bool MaterializationFinished);

    private static async Task InsertRunAsync(SqlConnection connection, Guid runId, CleanupPlan plan, CleanupProfile profile, bool dryRun, CancellationToken cancellationToken)
    {
        const string sql = @"
INSERT INTO _ch_cleanup_run (Id, ProfileName, StartedOn, Status, SchemaFingerprint, DryRun, StepCount, Phase, ProfileJson)
VALUES (@id, @profile, SYSDATETIME(), 'running', @fingerprint, @dry, @steps, @phase, @profileJson)";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@id", runId);
        command.Parameters.AddWithValue("@profile", plan.ProfileName);
        command.Parameters.AddWithValue("@fingerprint", plan.SchemaFingerprint);
        command.Parameters.AddWithValue("@dry", dryRun);
        command.Parameters.AddWithValue("@steps", plan.Steps.Count);
        command.Parameters.AddWithValue("@phase", "starting");
        command.Parameters.AddWithValue("@profileJson", JsonSerializer.Serialize(profile, ResumeJson));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SaveBeforeAsync(SqlConnection connection, Guid runId, Snapshot before, CancellationToken cancellationToken)
    {
        const string sql = @"
UPDATE _ch_cleanup_run
SET BeforeFingerprint = @fingerprint, BeforeProcessStateRows = @process, BeforeOrphans = @orphans, BeforeTotalRows = @total
WHERE Id = @id";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@id", runId);
        command.Parameters.AddWithValue("@fingerprint", before.Fingerprint);
        command.Parameters.AddWithValue("@process", before.ProcessStateRows);
        command.Parameters.AddWithValue("@orphans", before.Orphans);
        command.Parameters.AddWithValue("@total", before.TotalRows);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureHeartbeatColumnAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
IF OBJECT_ID('_ch_cleanup_run') IS NOT NULL AND COL_LENGTH('_ch_cleanup_run', 'HeartbeatOn') IS NULL
    ALTER TABLE _ch_cleanup_run ADD HeartbeatOn datetime2 NULL;";
        await ExecuteAsync(connection, sql, cancellationToken);
    }

    private static async Task<bool> IsRunAliveAsync(SqlConnection connection, Guid runId, CancellationToken cancellationToken)
    {
        await EnsureHeartbeatColumnAsync(connection, cancellationToken);
        string sql = $@"
SELECT CASE WHEN HeartbeatOn IS NOT NULL AND DATEDIFF(second, HeartbeatOn, SYSDATETIME()) <= {HeartbeatStaleSeconds}
            THEN 1 ELSE 0 END
FROM _ch_cleanup_run WHERE Id = '{runId}'";
        var value = await ScalarAsync(connection, sql, cancellationToken);
        return value is not null && Convert.ToInt32(value) == 1;
    }

    private async Task RestoreDisabledIndexesAsync(
        SqlConnection connection,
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
        const string sql = @"
SELECT t.name, c.name, i.name
FROM sys.indexes i
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 AND ic.key_ordinal = 1
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
JOIN sys.tables t ON t.object_id = i.object_id
WHERE i.is_disabled = 1 AND i.type_desc = 'NONCLUSTERED' AND t.name NOT LIKE '[_]ch[_]%'";
        await using (var command = new SqlCommand(sql, connection) { CommandTimeout = 0 })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                string table = reader.GetString(0);
                string column = reader.GetString(1);
                string index = reader.GetString(2);
                if (wanted.TryGetValue((table, column), out long rows))
                {
                    candidates.Add((table, index, rows));
                }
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
            await SetPhaseAsync(
                connection,
                runId,
                $"restoring disabled index {rebuilt + failures.Count + 1} of {candidates.Count}: {candidate.Table}.{candidate.Index}",
                cancellationToken);
            try
            {
                await ExecuteAsync(connection, $"ALTER INDEX {Quote(candidate.Index)} ON {Quote(candidate.Table)} REBUILD", cancellationToken);
                rebuilt++;
                await RecordSchemaChangeAsync(
                    connection,
                    runId,
                    candidate.Table + "." + candidate.Index,
                    IndexRestoreChangeKind,
                    $"ALTER INDEX {Quote(candidate.Index)} ON {Quote(candidate.Table)} DISABLE;",
                    cancellationToken);
            }
            catch (SqlException ex)
            {
                failures.Add($"{candidate.Table}.{candidate.Index}: {ex.Message}");
            }
        }
        watch.Stop();
        await SetPhaseAsync(connection, runId, string.Empty, cancellationToken);

        notes.Add($"the cleanup rebuilt {rebuilt} disabled index(es) that the remaining steps search by, in {watch.Elapsed.TotalMinutes:F1} minute(s). A step that filters by a column whose index is disabled scans the whole table instead of seeking");
        if (failures.Count > 0)
        {
            notes.Add($"{failures.Count} disabled index(es) could not be rebuilt and stay disabled, so their steps still scan: " + string.Join("; ", failures.Take(5)));
        }
    }

    private async Task RebuildEmptyFilteredIndexesAsync(
        SqlConnection connection,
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

        var notNullColumns = await ReadNotNullColumnsAsync(connection, cancellationToken);
        var candidates = new List<(string Table, string Index, string Filter, long Rows)>();
        const string sql = @"
SELECT t.name, c.name, i.name, i.filter_definition
FROM sys.indexes i
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 AND ic.key_ordinal = 1
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
JOIN sys.tables t ON t.object_id = i.object_id
WHERE i.has_filter = 1 AND i.is_disabled = 0 AND i.type_desc = 'NONCLUSTERED'
  AND i.is_primary_key = 0 AND i.is_unique_constraint = 0 AND t.name NOT LIKE '[_]ch[_]%'";
        await using (var command = new SqlCommand(sql, connection) { CommandTimeout = 0 })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                string table = reader.GetString(0);
                string column = reader.GetString(1);
                string index = reader.GetString(2);
                string filter = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
                if (filter.Length == 0 || !IsUnsatisfiableFilter(filter, notNullColumns, table))
                {
                    continue;
                }
                if (wanted.TryGetValue((table, column), out long rows))
                {
                    candidates.Add((table, index, filter, rows));
                }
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
            await SetPhaseAsync(
                connection,
                runId,
                $"rebuilding index {rebuilt + failures.Count + 1} of {candidates.Count} without its unsatisfiable filter: {candidate.Table}.{candidate.Index}",
                cancellationToken);
            try
            {
                string? script = await BuildUnfilteredIndexScriptAsync(connection, candidate.Table, candidate.Index, cancellationToken);
                if (script is null)
                {
                    failures.Add($"{candidate.Table}.{candidate.Index}: its definition could not be read");
                    continue;
                }
                await ExecuteAsync(connection, script, cancellationToken);
                rebuilt++;
                await RecordSchemaChangeAsync(
                    connection,
                    runId,
                    candidate.Table + "." + candidate.Index,
                    IndexUnfilterChangeKind,
                    BuildRefilterIndexScript(script, candidate.Filter),
                    cancellationToken);
            }
            catch (SqlException ex)
            {
                failures.Add($"{candidate.Table}.{candidate.Index}: {ex.Message}");
            }
        }
        watch.Stop();
        await SetPhaseAsync(connection, runId, string.Empty, cancellationToken);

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

    private static async Task<HashSet<(string Table, string Column)>> ReadNotNullColumnsAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        var columns = new HashSet<(string Table, string Column)>(IndexKeyComparer.Instance);
        const string sql = @"
SELECT t.name, c.name
FROM sys.columns c
JOIN sys.tables t ON t.object_id = c.object_id
WHERE c.is_nullable = 0
  AND EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = t.object_id AND i.has_filter = 1)";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add((reader.GetString(0), reader.GetString(1)));
        }
        return columns;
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

    private static async Task RevertIndexChangesAsync(
        SqlConnection connection,
        Guid runId,
        List<string> notes,
        CancellationToken cancellationToken)
    {
        var pending = new List<(Guid Id, string Object, string Script)>();
        const string sql = @"
SELECT Id, ObjectName, RevertScript
FROM _ch_cleanup_schema_change
WHERE RunId = @run AND RevertedOn IS NULL AND ChangeKind IN ('" + IndexRestoreChangeKind + "', '" + IndexUnfilterChangeKind + @"')
ORDER BY AppliedOn DESC";
        await using (var command = new SqlCommand(sql, connection) { CommandTimeout = 0 })
        {
            command.Parameters.AddWithValue("@run", runId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                pending.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        if (pending.Count == 0)
        {
            return;
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        int reverted = 0;
        var failures = new List<string>();
        foreach (var change in pending)
        {
            await SetPhaseAsync(
                connection,
                runId,
                $"returning index {reverted + failures.Count + 1} of {pending.Count} to the state it was found in: {change.Object}",
                cancellationToken);
            try
            {
                await ExecuteAsync(connection, change.Script, cancellationToken);
                await ExecuteAsync(connection, "UPDATE _ch_cleanup_schema_change SET RevertedOn = SYSDATETIME() WHERE Id = '" + change.Id + "'", cancellationToken);
                reverted++;
            }
            catch (SqlException ex)
            {
                failures.Add($"{change.Object}: {ex.Message}");
            }
        }
        watch.Stop();
        await SetPhaseAsync(connection, runId, string.Empty, cancellationToken);

        notes.Add($"the cleanup returned {reverted} index(es) to the state it found them in, in {watch.Elapsed.TotalMinutes:F1} minute(s): a run changes an index only while it searches by it and leaves the database configured as its owner configured it");
        if (failures.Count > 0)
        {
            notes.Add($"{failures.Count} index(es) could not be returned to their original state and stay as the run left them, with their revert script kept in _ch_cleanup_schema_change: " + string.Join("; ", failures.Take(5)));
        }
    }

    private static async Task<string?> BuildUnfilteredIndexScriptAsync(
        SqlConnection connection,
        string table,
        string index,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT 'CREATE ' + CASE WHEN i.is_unique = 1 THEN 'UNIQUE ' ELSE '' END + 'NONCLUSTERED INDEX '
     + QUOTENAME(i.name) + ' ON ' + QUOTENAME(t.name) + ' ('
     + STUFF((SELECT ', ' + QUOTENAME(c2.name) + CASE WHEN ic2.is_descending_key = 1 THEN ' DESC' ELSE ' ASC' END
              FROM sys.index_columns ic2
              JOIN sys.columns c2 ON c2.object_id = ic2.object_id AND c2.column_id = ic2.column_id
              WHERE ic2.object_id = i.object_id AND ic2.index_id = i.index_id AND ic2.is_included_column = 0
              ORDER BY ic2.key_ordinal FOR XML PATH('')), 1, 2, '')
     + ')'
     + ISNULL(' INCLUDE (' + STUFF((SELECT ', ' + QUOTENAME(c3.name)
              FROM sys.index_columns ic3
              JOIN sys.columns c3 ON c3.object_id = ic3.object_id AND c3.column_id = ic3.column_id
              WHERE ic3.object_id = i.object_id AND ic3.index_id = i.index_id AND ic3.is_included_column = 1
              ORDER BY ic3.index_column_id FOR XML PATH('')), 1, 2, '') + ')', '')
     + ' WITH (DROP_EXISTING = ON' + CASE WHEN i.fill_factor = 0 THEN '' ELSE ', FILLFACTOR = ' + CAST(i.fill_factor AS varchar(3)) END + ')'
FROM sys.indexes i
JOIN sys.tables t ON t.object_id = i.object_id
WHERE t.name = @table AND i.name = @index";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@table", table);
        command.Parameters.AddWithValue("@index", index);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value as string;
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

    private static async Task RecordSchemaChangeAsync(
        SqlConnection connection,
        Guid runId,
        string objectName,
        string changeKind,
        string revertScript,
        CancellationToken cancellationToken)
    {
        const string sql = @"
INSERT INTO _ch_cleanup_schema_change (Id, RunId, ObjectName, ChangeKind, AppliedOn, RevertedOn, RevertScript)
VALUES (NEWID(), @run, @object, @kind, SYSDATETIME(), NULL, @revert)";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@run", runId);
        command.Parameters.AddWithValue("@object", objectName);
        command.Parameters.AddWithValue("@kind", changeKind);
        command.Parameters.AddWithValue("@revert", revertScript);
        await command.ExecuteNonQueryAsync(cancellationToken);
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

    private static async Task SetPhaseAsync(SqlConnection connection, Guid runId, string phase, CancellationToken cancellationToken)
    {
        const string sql = "UPDATE _ch_cleanup_run SET Phase = @phase, HeartbeatOn = SYSDATETIME() WHERE Id = @id";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@id", runId);
        command.Parameters.AddWithValue("@phase", phase.Length == 0 ? (object)DBNull.Value : phase);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertStepsAsync(SqlConnection connection, Guid runId, CleanupPlan plan, CancellationToken cancellationToken)
    {
        var table = new DataTable();
        table.Columns.Add("RunId", typeof(Guid));
        table.Columns.Add("StepNumber", typeof(int));
        table.Columns.Add("TableName", typeof(string));
        table.Columns.Add("ActionName", typeof(string));
        table.Columns.Add("Strategy", typeof(string));
        table.Columns.Add("ColumnName", typeof(string));
        table.Columns.Add("ParentTable", typeof(string));
        table.Columns.Add("Status", typeof(string));
        table.Columns.Add("PlannedRows", typeof(long));
        table.Columns.Add("AffectedRows", typeof(long));
        table.Columns.Add("StartedOn", typeof(DateTime));
        table.Columns.Add("FinishedOn", typeof(DateTime));
        table.Columns.Add("Verified", typeof(bool));
        table.Columns.Add("Message", typeof(string));
        table.Columns.Add("UsesStaging", typeof(bool));
        table.Columns.Add("FilterColumn", typeof(string));
        table.Columns.Add("FilterValue", typeof(string));
        table.Columns.Add("SelfReferenceColumn", typeof(string));
        table.Columns.Add("TableClass", typeof(string));

        foreach (var step in plan.Steps)
        {
            var row = table.NewRow();
            row["RunId"] = runId;
            row["StepNumber"] = step.Order;
            row["TableName"] = step.Table;
            row["ActionName"] = step.Action.ToString();
            row["Strategy"] = step.Strategy.ToString();
            row["ColumnName"] = step.Column ?? (object)DBNull.Value;
            row["ParentTable"] = step.ParentTable ?? (object)DBNull.Value;
            row["Status"] = "pending";
            row["PlannedRows"] = DBNull.Value;
            row["AffectedRows"] = DBNull.Value;
            row["StartedOn"] = DBNull.Value;
            row["FinishedOn"] = DBNull.Value;
            row["Verified"] = false;
            row["Message"] = DBNull.Value;
            row["UsesStaging"] = step.UsesStaging;
            row["FilterColumn"] = step.FilterColumn ?? (object)DBNull.Value;
            row["FilterValue"] = step.FilterValue ?? (object)DBNull.Value;
            row["SelfReferenceColumn"] = step.SelfReferenceColumn ?? (object)DBNull.Value;
            row["TableClass"] = step.TableClass.ToString();
            table.Rows.Add(row);
        }

        using var copy = new SqlBulkCopy(connection) { DestinationTableName = "_ch_cleanup_step", BulkCopyTimeout = 0 };
        foreach (DataColumn column in table.Columns)
        {
            copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        }
        await copy.WriteToServerAsync(table, cancellationToken);
    }

    private static async Task MarkStepAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid runId,
        int stepNumber,
        string status,
        long planned,
        long affected,
        string? message,
        CancellationToken cancellationToken)
    {
        const string sql = @"
UPDATE _ch_cleanup_step
SET Status = @status,
    PlannedRows = @planned,
    AffectedRows = @affected,
    StartedOn = ISNULL(StartedOn, SYSDATETIME()),
    FinishedOn = CASE WHEN @status IN ('done', 'failed', 'skipped', 'cancelled') THEN SYSDATETIME() ELSE NULL END,
    Message = @message
WHERE RunId = @run AND StepNumber = @step";
        await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@planned", planned);
        command.Parameters.AddWithValue("@affected", affected);
        command.Parameters.AddWithValue("@message", message ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@run", runId);
        command.Parameters.AddWithValue("@step", stepNumber);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SaveOutcomeAsync(
        SqlConnection connection,
        Guid runId,
        long afterTotalRows,
        long affected,
        IReadOnlyList<CleanupInvariantResult> invariants,
        CancellationToken cancellationToken)
    {
        const string sql = @"
UPDATE _ch_cleanup_run
SET AfterTotalRows = @after, RowsAffected = @affected, InvariantsJson = @invariants
WHERE Id = @id";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@id", runId);
        command.Parameters.AddWithValue("@after", afterTotalRows);
        command.Parameters.AddWithValue("@affected", affected);
        command.Parameters.AddWithValue("@invariants", JsonSerializer.Serialize(invariants, ResumeJson));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task CloseRunAsync(SqlConnection connection, Guid runId, string status, CancellationToken cancellationToken)
    {
        const string sql = "UPDATE _ch_cleanup_run SET Status = @status, FinishedOn = SYSDATETIME() WHERE Id = @id";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@id", runId);
        await command.ExecuteNonQueryAsync(cancellationToken);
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

    private static async Task<string> RemoveJournalAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var tables = new[] { "_ch_cleanup_step", "_ch_cleanup_schema_change", "_ch_cleanup_run" };
        int removed = 0;
        var failures = new List<string>();
        foreach (var table in tables)
        {
            if (!await ObjectExistsAsync(connection, table, cancellationToken))
            {
                continue;
            }
            try
            {
                await ExecuteAsync(connection, "DROP TABLE " + Quote(table), cancellationToken);
                removed++;
            }
            catch (SqlException ex)
            {
                failures.Add(table + ": " + ex.Message);
            }
        }

        string note = removed == 0
            ? "no journal tables were present to remove"
            : $"journal removed by request: {removed} table(s) are gone, so this database keeps no record that it was cleaned and a later run cannot tell that one already happened";
        if (failures.Count > 0)
        {
            note += ". Still present: " + string.Join("; ", failures);
        }
        return note;
    }

    private static async Task<string> ReleaseWorkingSetsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        long rows = 0;
        string query = $@"
SELECT t.name, SUM(p.rows)
FROM sys.tables t
JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
WHERE SCHEMA_NAME(t.schema_id) = 'dbo'
  AND (t.name LIKE '{StagingPrefix}%' OR t.name LIKE '{ReverseStagingPrefix}%' OR t.name LIKE '{FrontierPrefix}%' OR t.name LIKE '{PendingPrefix}%' OR t.name LIKE '{KeepPrefix}%' OR t.name LIKE '{KeepFrontierPrefix}%' OR t.name LIKE '{KeepPendingPrefix}%')
GROUP BY t.name";
        await using (var command = new SqlCommand(query, connection) { CommandTimeout = 0 })
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                names.Add(reader.GetString(0));
                rows += reader.IsDBNull(1) ? 0 : Convert.ToInt64(reader.GetValue(1));
            }
        }

        if (names.Count == 0)
        {
            return "no working sets were left in the database";
        }

        int released = 0;
        var failures = new List<string>();
        foreach (var name in names)
        {
            try
            {
                await ExecuteAsync(connection, "DROP TABLE " + Quote(name), cancellationToken);
                released++;
            }
            catch (SqlException ex)
            {
                failures.Add(name + ": " + ex.Message);
            }
        }

        string note = $"working sets released: {released} table(s) holding {rows:N0} row(s) of materialized identifiers are gone, the journal is kept";
        if (failures.Count > 0)
        {
            note += $". {failures.Count} could not be released and are still in the database: " + string.Join("; ", failures.Take(3));
        }
        return note;
    }

    private static async Task CreateStagingAsync(SqlConnection connection, string name, CancellationToken cancellationToken)
    {
        string sql = $@"
IF OBJECT_ID(N'{name.Replace("'", "''")}') IS NULL
CREATE TABLE {Quote(name)} (Id uniqueidentifier NOT NULL PRIMARY KEY CLUSTERED);
DELETE FROM {Quote(name)};";
        await ExecuteAsync(connection, sql, cancellationToken);
    }

    private static async Task<bool> HasRowsAsync(SqlConnection connection, string name, CancellationToken cancellationToken)
    {
        if (!await ObjectExistsAsync(connection, name, cancellationToken))
        {
            return false;
        }

        await using var command = new SqlCommand($"SELECT TOP (1) 1 FROM {Quote(name)}", connection) { CommandTimeout = 0 };
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is not null && value is not DBNull;
    }

    private static async Task<bool> ObjectExistsAsync(SqlConnection connection, string name, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT OBJECT_ID(@name)", connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@name", name);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is not null && value is not DBNull;
    }

    private const int TransientRetries = 5;

    private static bool IsTransient(SqlException error)
    {
        return error.Number is 1205 or 1222 or -2;
    }

    private const int ReferenceConflictReleases = 8;

    private static bool IsReferenceConflict(SqlException error)
    {
        return error.Number == 547 && error.Message.Contains("REFERENCE constraint", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadConflictingConstraint(SqlException error)
    {
        const string marker = "REFERENCE constraint \"";
        int start = error.Message.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }
        start += marker.Length;
        int end = error.Message.IndexOf('"', start);
        if (end < 0)
        {
            return null;
        }
        return error.Message[start..end];
    }

    private static async Task<string?> ReleaseConflictingReferenceAsync(
        SqlConnection connection,
        CleanupPlanStep step,
        string constraint,
        CancellationToken cancellationToken)
    {
        const string lookup = @"
SELECT ct.name, cc.name, cc.is_nullable, pt.name
FROM sys.foreign_keys fk
JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
JOIN sys.tables ct ON ct.object_id = fkc.parent_object_id
JOIN sys.columns cc ON cc.object_id = fkc.parent_object_id AND cc.column_id = fkc.parent_column_id
JOIN sys.tables pt ON pt.object_id = fkc.referenced_object_id
WHERE fk.name = @name";
        string? childTable = null;
        string? childColumn = null;
        string? parentTable = null;
        bool nullable = false;
        int columns = 0;
        await using (var command = new SqlCommand(lookup, connection) { CommandTimeout = 0 })
        {
            command.Parameters.AddWithValue("@name", constraint);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                columns++;
                childTable = reader.GetString(0);
                childColumn = reader.GetString(1);
                nullable = reader.GetBoolean(2);
                parentTable = reader.GetString(3);
            }
        }

        if (columns != 1 || childTable is null || childColumn is null || parentTable is null)
        {
            return null;
        }

        if (!string.Equals(parentTable, step.Table, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.Equals(childTable, step.Table, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string staging = StagingPrefix + step.Table;
        if (!await ObjectExistsAsync(connection, staging, cancellationToken))
        {
            return null;
        }

        string keep = KeepPrefix + childTable;
        string keepFilter = await ObjectExistsAsync(connection, keep, cancellationToken)
            ? " AND NOT EXISTS (SELECT 1 FROM " + Quote(keep) + " h WHERE h.Id = c.Id)"
            : string.Empty;

        long released = await ExecuteAsync(
            connection,
            "DELETE c FROM " + Quote(childTable) + " c JOIN " + Quote(staging) + " d ON d.Id = c." + Quote(childColumn)
                + " WHERE 1 = 1" + keepFilter,
            cancellationToken);
        if (released == 0)
        {
            return null;
        }
        return $"{released:N0} row(s) of {childTable} that pointed at it through {childColumn}";
    }

    private static string DescribeTransient(SqlException error)
    {
        return error.Number switch
        {
            1205 => "the server chose this statement as a deadlock victim",
            1222 => "the statement timed out waiting for a lock",
            _ => "the statement timed out"
        };
    }

    private static async Task<List<string>> SuspendUpdateTriggersAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string table,
        CancellationToken cancellationToken)
    {
        var names = new List<string>();
        const string sql = @"
SELECT tr.name
FROM sys.triggers tr
JOIN sys.sql_modules m ON m.object_id = tr.object_id
WHERE tr.parent_class = 1
  AND tr.parent_id = OBJECT_ID(@table)
  AND tr.is_disabled = 0
  AND tr.is_instead_of_trigger = 0
  AND m.definition NOT LIKE '%RAISERROR%'
  AND EXISTS (SELECT 1 FROM sys.trigger_events e WHERE e.object_id = tr.object_id AND e.type_desc = 'UPDATE')";
        await using (var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 0 })
        {
            command.Parameters.AddWithValue("@table", table);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                names.Add(reader.GetString(0));
            }
        }

        foreach (string name in names)
        {
            await ExecuteAsync(connection, $"ALTER TABLE {Quote(table)} DISABLE TRIGGER {Quote(name)}", cancellationToken, transaction);
        }

        return names;
    }

    private static async Task ResumeTriggersAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string table,
        List<string> names,
        CancellationToken cancellationToken)
    {
        foreach (string name in names)
        {
            await ExecuteAsync(connection, $"ALTER TABLE {Quote(table)} ENABLE TRIGGER {Quote(name)}", cancellationToken, transaction);
        }
    }

    private static async Task<long> ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken, SqlTransaction? transaction = null)
    {
        await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 0 };
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object?> ScalarAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static string Quote(string identifier)
    {
        return "[" + identifier.Replace("]", "]]") + "]";
    }

    private sealed record Snapshot(string Fingerprint, long ProcessStateRows, long Orphans, long TotalRows);

    private sealed record OrphanProbe(string Child, string ChildColumn, string Parent, string ParentColumn, string Kind);

    private sealed class RunHeartbeat : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private string? _failure;

        public RunHeartbeat(string connectionString, Guid runId)
        {
            _loop = BeatAsync(connectionString, runId);
        }

        public string? Failure => _failure;

        private async Task BeatAsync(string connectionString, Guid runId)
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(HeartbeatSeconds), _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    await using var connection = new SqlConnection(connectionString);
                    await connection.OpenAsync(_stop.Token);
                    await using var command = new SqlCommand("UPDATE _ch_cleanup_run SET HeartbeatOn = SYSDATETIME() WHERE Id = @id", connection) { CommandTimeout = 30 };
                    command.Parameters.AddWithValue("@id", runId);
                    await command.ExecuteNonQueryAsync(_stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (SqlException ex)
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
            _stop.Dispose();
        }
    }
}
