using System.Data;
using System.Text.Json;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

public sealed class MsSqlCleanupJournalRepository : ICleanupJournalRepository
{
    private static readonly JsonSerializerOptions ResumeJson = new() { WriteIndented = false };

    private static string Quote(string identifier)
    {
        return "[" + identifier.Replace("]", "]]") + "]";
    }

    public async Task EnsureJournalAsync(ICleanupDbSession session, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

    public async Task EnsureResumeColumnsAsync(ICleanupDbSession session, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

    public async Task EnsureHeartbeatColumnAsync(ICleanupDbSession session, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
IF OBJECT_ID('_ch_cleanup_run') IS NOT NULL AND COL_LENGTH('_ch_cleanup_run', 'HeartbeatOn') IS NULL
    ALTER TABLE _ch_cleanup_run ADD HeartbeatOn datetime2 NULL;";
        await ExecuteAsync(connection, sql, cancellationToken);
    }

    public async Task InsertRunAsync(ICleanupDbSession session, Guid runId, CleanupPlan plan, CleanupProfile profile, bool dryRun, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

    public async Task InsertStepsAsync(ICleanupDbSession session, Guid runId, CleanupPlan plan, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

    public async Task MarkStepAsync(
        ICleanupDbSession session,
        ICleanupDbTransaction? transaction,
        Guid runId,
        int stepNumber,
        string status,
        long planned,
        long affected,
        string? message,
        CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var sqlTransaction = MsSqlCleanupTransaction.TransactionOf(transaction);
        const string sql = @"
UPDATE _ch_cleanup_step
SET Status = @status,
    PlannedRows = @planned,
    AffectedRows = @affected,
    StartedOn = ISNULL(StartedOn, SYSDATETIME()),
    FinishedOn = CASE WHEN @status IN ('done', 'failed', 'skipped', 'cancelled') THEN SYSDATETIME() ELSE NULL END,
    Message = @message
WHERE RunId = @run AND StepNumber = @step";
        await using var command = new SqlCommand(sql, connection, sqlTransaction) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@planned", planned);
        command.Parameters.AddWithValue("@affected", affected);
        command.Parameters.AddWithValue("@message", message ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@run", runId);
        command.Parameters.AddWithValue("@step", stepNumber);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetPhaseAsync(ICleanupDbSession session, Guid runId, string phase, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = "UPDATE _ch_cleanup_run SET Phase = @phase, HeartbeatOn = SYSDATETIME() WHERE Id = @id";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@id", runId);
        command.Parameters.AddWithValue("@phase", phase.Length == 0 ? (object)DBNull.Value : phase);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveBeforeAsync(ICleanupDbSession session, Guid runId, CleanupSnapshot before, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

    public async Task SaveOutcomeAsync(
        ICleanupDbSession session,
        Guid runId,
        long afterTotalRows,
        long affected,
        IReadOnlyList<CleanupInvariantResult> invariants,
        CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

    public async Task CloseRunAsync(ICleanupDbSession session, Guid runId, string status, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = "UPDATE _ch_cleanup_run SET Status = @status, FinishedOn = SYSDATETIME() WHERE Id = @id";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@id", runId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid?> ReadUnfinishedRunAsync(ICleanupDbSession session, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = "SELECT TOP 1 Id FROM _ch_cleanup_run WHERE FinishedOn IS NULL";
        var value = await ScalarAsync(connection, sql, cancellationToken);
        return value is Guid id ? id : null;
    }

    public async Task<CleanupRunOutcome?> ReadOutcomeAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

    public async Task<CleanupResumeState?> ReadResumeStateAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var state = await ReadPlanOfRunAsync(session, runId, cancellationToken);
        return state is null || state.Before.Fingerprint.Length == 0 || !state.MaterializationFinished ? null : state;
    }

    public async Task<CleanupResumeState?> ReadPlanOfRunAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

        return new CleanupResumeState(fingerprint, stepCount, new CleanupSnapshot(beforeFingerprint ?? string.Empty, beforeProcess, beforeOrphans, beforeTotal), finished, materialized, plan, profile, materializedDone);
    }

    public async Task<bool> IsRunAliveAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await EnsureHeartbeatColumnAsync(session, cancellationToken);
        string sql = $@"
SELECT CASE WHEN HeartbeatOn IS NOT NULL AND DATEDIFF(second, HeartbeatOn, SYSDATETIME()) <= {CleanupJournalConstants.HeartbeatStaleSeconds}
            THEN 1 ELSE 0 END
FROM _ch_cleanup_run WHERE Id = '{runId}'";
        var value = await ScalarAsync(connection, sql, cancellationToken);
        return value is not null && Convert.ToInt32(value) == 1;
    }

    public async Task<string> RemoveJournalAsync(ICleanupDbSession session, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

    public async Task RecordSchemaChangeAsync(
        ICleanupDbSession session,
        Guid runId,
        string objectName,
        string changeKind,
        string revertScript,
        CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

    public async Task EnsureProgressColumnsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
IF OBJECT_ID('_ch_cleanup_run') IS NOT NULL
BEGIN
    IF COL_LENGTH('_ch_cleanup_run', 'CurrentStep') IS NULL ALTER TABLE _ch_cleanup_run ADD CurrentStep int NULL;
    IF COL_LENGTH('_ch_cleanup_run', 'CurrentStepTable') IS NULL ALTER TABLE _ch_cleanup_run ADD CurrentStepTable sysname NULL;
    IF COL_LENGTH('_ch_cleanup_run', 'CurrentStepAction') IS NULL ALTER TABLE _ch_cleanup_run ADD CurrentStepAction nvarchar(40) NULL;
    IF COL_LENGTH('_ch_cleanup_run', 'CurrentStepOn') IS NULL ALTER TABLE _ch_cleanup_run ADD CurrentStepOn datetime2 NULL;
END";
        await ExecuteAsync(connection, sql, cancellationToken);
    }

    public async Task TouchHeartbeatAsync(ICleanupDbSession session, Guid runId, CleanupCurrentStep? step, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
UPDATE _ch_cleanup_run
SET HeartbeatOn = SYSDATETIME(),
    CurrentStep = @step,
    CurrentStepTable = @table,
    CurrentStepAction = @action,
    CurrentStepOn = CASE WHEN @step IS NULL OR CurrentStep IS NULL OR CurrentStep <> @step THEN SYSDATETIME() ELSE CurrentStepOn END
WHERE Id = @id";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        command.Parameters.AddWithValue("@id", runId);
        command.Parameters.AddWithValue("@step", step is null ? DBNull.Value : step.Number);
        command.Parameters.AddWithValue("@table", step is null ? DBNull.Value : step.Table);
        command.Parameters.AddWithValue("@action", step is null ? DBNull.Value : step.Action);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> JournalExistsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        return await ObjectExistsAsync(connection, "_ch_cleanup_run", cancellationToken);
    }

    public async Task SaveMaterializedAsync(ICleanupDbSession session, Guid runId, long rows, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await ExecuteAsync(connection, "UPDATE _ch_cleanup_run SET MaterializedRows = " + rows + ", MaterializedOn = SYSDATETIME() WHERE Id = '" + runId + "'", cancellationToken);
    }

    public async Task<IReadOnlyList<CleanupSchemaChange>> ReadPendingSchemaChangesAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var pending = new List<CleanupSchemaChange>();
        const string sql = @"
SELECT Id, ObjectName, ChangeKind, RevertScript
FROM _ch_cleanup_schema_change
WHERE RunId = @run AND RevertedOn IS NULL AND ChangeKind IN ('index-restored', 'index-unfiltered')
ORDER BY AppliedOn DESC";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@run", runId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            pending.Add(new CleanupSchemaChange(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        return pending;
    }

    public async Task<IReadOnlyList<Guid>> ReadRunsWithPendingSchemaChangesAsync(ICleanupDbSession session, bool closedOnly, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        if (!await ObjectExistsAsync(connection, "_ch_cleanup_schema_change", cancellationToken))
        {
            return Array.Empty<Guid>();
        }

        string sql = @"
SELECT c.RunId
FROM _ch_cleanup_schema_change c
JOIN _ch_cleanup_run r ON r.Id = c.RunId
WHERE c.RevertedOn IS NULL AND c.ChangeKind IN ('index-restored', 'index-unfiltered')"
            + (closedOnly ? " AND r.FinishedOn IS NOT NULL" : string.Empty)
            + @"
GROUP BY c.RunId";
        var runs = new List<Guid>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(reader.GetGuid(0));
        }

        return runs;
    }

    public async Task MarkSchemaChangeRevertedAsync(ICleanupDbSession session, Guid changeId, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await ExecuteAsync(connection, "UPDATE _ch_cleanup_schema_change SET RevertedOn = SYSDATETIME() WHERE Id = '" + changeId + "'", cancellationToken);
    }

    public async Task<long> CountPendingSchemaChangesAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var value = await ScalarAsync(connection, "SELECT COUNT_BIG(*) FROM _ch_cleanup_schema_change WHERE RunId = '" + runId + "' AND RevertedOn IS NULL", cancellationToken);
        return Convert.ToInt64(value);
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

    public async Task<CleanupRunProgress> ReadProgressAsync(ICleanupDbSession session, int afterStep, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var empty = new CleanupRunProgress(false, false, 0, 0, 0, string.Empty, string.Empty, string.Empty, Array.Empty<CleanupStepTrace>());
        if (!await ObjectExistsAsync(connection, "_ch_cleanup_run", cancellationToken))
        {
            return empty;
        }

        await EnsureHeartbeatColumnAsync(session, cancellationToken);
        await EnsureProgressColumnsAsync(session, cancellationToken);

        string headSql = $@"
DECLARE @run uniqueidentifier = (SELECT TOP 1 Id FROM _ch_cleanup_run WHERE Status = 'running' ORDER BY StartedOn DESC);
IF @run IS NULL
    SELECT CONVERT(bit, 0) AS Running, CONVERT(bigint, 0) AS Finished, CONVERT(bigint, 0) AS Total,
           CONVERT(bigint, 0) AS Touched, CONVERT(bigint, 0) AS Deleted,
           CONVERT(sysname, '') AS TableName, CONVERT(nvarchar(40), '') AS ActionName,
           CONVERT(nvarchar(200), '') AS Phase, CONVERT(bit, 0) AS Alive,
           CONVERT(int, 0) AS CurrentStep, CONVERT(float, 0) AS CurrentStepSeconds, CONVERT(bigint, 0) AS Borrowed;
ELSE
BEGIN
    DECLARE @closed int = (SELECT ISNULL(MAX(StepNumber), 0) FROM _ch_cleanup_step WHERE RunId = @run AND Status <> 'pending');
    DECLARE @beat int = (SELECT TOP 1 ISNULL(CurrentStep, 0) FROM _ch_cleanup_run WHERE Id = @run);
    DECLARE @onStep bit = CASE WHEN @beat > @closed THEN 1 ELSE 0 END;
    SELECT CONVERT(bit, 1) AS Running,
        (SELECT COUNT_BIG(*) FROM _ch_cleanup_step WHERE RunId = @run AND Status IN ('done', 'skipped', 'failed')) AS Finished,
        (SELECT TOP 1 StepCount FROM _ch_cleanup_run WHERE Id = @run) AS Total,
        (SELECT ISNULL(SUM(AffectedRows), 0) FROM _ch_cleanup_step WHERE RunId = @run) AS Touched,
        (SELECT ISNULL(SUM(AffectedRows), 0) FROM _ch_cleanup_step
         WHERE RunId = @run
           AND ActionName IN ('DeleteLinkedRows', 'DeleteAllRows', 'DeleteOrphans', 'ReverseGarbageCollect')) AS Deleted,
        CASE WHEN @onStep = 1
             THEN ISNULL((SELECT TOP 1 ISNULL(CurrentStepTable, '') FROM _ch_cleanup_run WHERE Id = @run), '')
             ELSE ISNULL((SELECT TOP 1 TableName FROM _ch_cleanup_step WHERE RunId = @run AND StepNumber = @closed), '') END AS TableName,
        CASE WHEN @onStep = 1
             THEN ISNULL((SELECT TOP 1 ISNULL(CurrentStepAction, '') FROM _ch_cleanup_run WHERE Id = @run), '')
             ELSE ISNULL((SELECT TOP 1 ActionName FROM _ch_cleanup_step WHERE RunId = @run AND StepNumber = @closed), '') END AS ActionName,
        ISNULL((SELECT TOP 1 Phase FROM _ch_cleanup_run WHERE Id = @run), '') AS Phase,
        ISNULL((SELECT TOP 1 CASE WHEN HeartbeatOn IS NOT NULL AND DATEDIFF(second, HeartbeatOn, SYSDATETIME()) <= {CleanupJournalConstants.HeartbeatStaleSeconds} THEN CONVERT(bit, 1) ELSE CONVERT(bit, 0) END
                  FROM _ch_cleanup_run WHERE Id = @run), CONVERT(bit, 0)) AS Alive,
        CASE WHEN @onStep = 1 THEN @beat ELSE @closed END AS CurrentStep,
        CASE WHEN @onStep = 1
             THEN ISNULL((SELECT TOP 1 DATEDIFF(second, CurrentStepOn, SYSDATETIME()) FROM _ch_cleanup_run WHERE Id = @run), 0)
             ELSE 0 END AS CurrentStepSeconds,
        (SELECT COUNT_BIG(*) FROM _ch_cleanup_schema_change WHERE RunId = @run AND RevertedOn IS NULL) AS Borrowed;
END;";

        bool running;
        bool alive;
        long finished, total, touched, deleted, borrowed;
        int currentStep;
        double currentStepSeconds;
        string table, action, phase;
        await using (var command = new SqlCommand(headSql, connection) { CommandTimeout = 0 })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return empty;
            }

            running = ReadBool(reader, "Running");
            finished = ReadLong(reader, "Finished");
            total = ReadLong(reader, "Total");
            touched = ReadLong(reader, "Touched");
            deleted = ReadLong(reader, "Deleted");
            table = ReadText(reader, "TableName");
            action = ReadText(reader, "ActionName");
            phase = ReadText(reader, "Phase");
            alive = ReadBool(reader, "Alive");
            currentStep = (int)ReadLong(reader, "CurrentStep");
            currentStepSeconds = ReadDouble(reader, "CurrentStepSeconds");
            borrowed = ReadLong(reader, "Borrowed");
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

        return new CleanupRunProgress(true, alive, finished, total, touched, table, action, phase, recent, currentStep, currentStepSeconds, borrowed, deleted);
    }

    private static long ReadLong(SqlDataReader reader, string column)
    {
        int ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? 0 : Convert.ToInt64(reader.GetValue(ordinal));
    }

    private static double ReadDouble(SqlDataReader reader, string column)
    {
        int ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? 0 : Convert.ToDouble(reader.GetValue(ordinal));
    }

    private static bool ReadBool(SqlDataReader reader, string column)
    {
        int ordinal = reader.GetOrdinal(column);
        return !reader.IsDBNull(ordinal) && Convert.ToBoolean(reader.GetValue(ordinal));
    }

    private static string ReadText(SqlDataReader reader, string column)
    {
        int ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? string.Empty : reader.GetValue(ordinal).ToString() ?? string.Empty;
    }

    private static async Task<bool> ObjectExistsAsync(SqlConnection connection, string name, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT OBJECT_ID(@name)", connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@name", name);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is not null && value is not DBNull;
    }
}
