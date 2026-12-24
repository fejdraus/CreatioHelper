using System.Data;
using System.Globalization;
using System.Text.Json;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Serialization;
using CreatioHelper.Domain.Enums;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

public sealed class MsSqlCleanupJournalRepository : ICleanupJournalRepository
{
    private const string StayStage = "stay";
    private const string LostStage = "lost";
    private const int PhaseLength = 200;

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
    TriggerName sysname NULL,
    CONSTRAINT PK_ch_cleanup_step PRIMARY KEY (RunId, StepNumber)
);
IF OBJECT_ID('_ch_cleanup_dropped_key') IS NULL
CREATE TABLE _ch_cleanup_dropped_key (
    RunId uniqueidentifier NOT NULL,
    Name sysname NOT NULL,
    ParentTable sysname NOT NULL,
    ReferencedTable sysname NOT NULL,
    Definition nvarchar(max) NOT NULL,
    WasTrusted bit NOT NULL,
    CONSTRAINT PK_ch_cleanup_dropped_key PRIMARY KEY (RunId, Name)
);

IF OBJECT_ID('_ch_cleanup_materialized') IS NULL
CREATE TABLE _ch_cleanup_materialized (
    RunId uniqueidentifier NOT NULL,
    Stage nvarchar(16) NOT NULL,
    TableName sysname NOT NULL,
    CONSTRAINT PK_ch_cleanup_materialized PRIMARY KEY (RunId, Stage, TableName)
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
IF COL_LENGTH('_ch_cleanup_run', 'Mechanism') IS NULL ALTER TABLE _ch_cleanup_run ADD Mechanism nvarchar(20) NULL;
IF COL_LENGTH('_ch_cleanup_schema_change', 'ObjectName') < 600 ALTER TABLE _ch_cleanup_schema_change ALTER COLUMN ObjectName nvarchar(300) NOT NULL;
IF OBJECT_ID('_ch_cleanup_materialized') IS NOT NULL AND COL_LENGTH('_ch_cleanup_materialized', 'State') IS NULL ALTER TABLE _ch_cleanup_materialized ADD State nvarchar(max) NULL;
IF COL_LENGTH('_ch_cleanup_run', 'BeforeFingerprint') IS NULL ALTER TABLE _ch_cleanup_run ADD BeforeFingerprint nvarchar(64) NULL;
IF COL_LENGTH('_ch_cleanup_run', 'BeforeProcessStateRows') IS NULL ALTER TABLE _ch_cleanup_run ADD BeforeProcessStateRows bigint NULL;
IF COL_LENGTH('_ch_cleanup_run', 'BeforeOrphans') IS NULL ALTER TABLE _ch_cleanup_run ADD BeforeOrphans bigint NULL;
IF COL_LENGTH('_ch_cleanup_run', 'MaterializedRows') IS NULL ALTER TABLE _ch_cleanup_run ADD MaterializedRows bigint NULL;
IF COL_LENGTH('_ch_cleanup_run', 'Phase') IS NULL ALTER TABLE _ch_cleanup_run ADD Phase nvarchar(200) NULL;
IF COL_LENGTH('_ch_cleanup_run', 'HeartbeatOn') IS NULL ALTER TABLE _ch_cleanup_run ADD HeartbeatOn datetime2 NULL;
IF COL_LENGTH('_ch_cleanup_run', 'MaterializedOn') IS NULL ALTER TABLE _ch_cleanup_run ADD MaterializedOn datetime2 NULL;
IF COL_LENGTH('_ch_cleanup_run', 'ProfileJson') IS NULL ALTER TABLE _ch_cleanup_run ADD ProfileJson nvarchar(max) NULL;
IF COL_LENGTH('_ch_cleanup_run', 'PlanNotesJson') IS NULL ALTER TABLE _ch_cleanup_run ADD PlanNotesJson nvarchar(max) NULL;
IF COL_LENGTH('_ch_cleanup_step', 'FilterOperator') IS NULL ALTER TABLE _ch_cleanup_step ADD FilterOperator nvarchar(20) NULL;
IF COL_LENGTH('_ch_cleanup_step', 'FilterDate') IS NULL ALTER TABLE _ch_cleanup_step ADD FilterDate datetime2 NULL;
IF COL_LENGTH('_ch_cleanup_step', 'FilterMaxRows') IS NULL ALTER TABLE _ch_cleanup_step ADD FilterMaxRows bigint NULL;
IF COL_LENGTH('_ch_cleanup_step', 'FilterKeepNewest') IS NULL ALTER TABLE _ch_cleanup_step ADD FilterKeepNewest bigint NULL;
IF COL_LENGTH('_ch_cleanup_step', 'FilterDropData') IS NULL ALTER TABLE _ch_cleanup_step ADD FilterDropData bit NULL;
IF COL_LENGTH('_ch_cleanup_step', 'HasCreatedOnColumn') IS NULL ALTER TABLE _ch_cleanup_step ADD HasCreatedOnColumn bit NULL;
IF COL_LENGTH('_ch_cleanup_step', 'TriggerName') IS NULL ALTER TABLE _ch_cleanup_step ADD TriggerName sysname NULL;
IF OBJECT_ID('_ch_cleanup_run_log') IS NULL
CREATE TABLE _ch_cleanup_run_log (
    Id bigint IDENTITY(1,1) NOT NULL,
    RunId uniqueidentifier NOT NULL,
    WrittenOn datetime2 NOT NULL,
    Line nvarchar(max) NOT NULL,
    CONSTRAINT PK_ch_cleanup_run_log PRIMARY KEY (Id)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ch_cleanup_run_log_run')
CREATE INDEX IX_ch_cleanup_run_log_run ON _ch_cleanup_run_log (RunId, Id);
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
        const string sql = $@"
INSERT INTO _ch_cleanup_run (Id, ProfileName, StartedOn, Status, SchemaFingerprint, DryRun, StepCount, Phase, ProfileJson, PlanNotesJson, Mechanism)
VALUES (@id, @profile, SYSDATETIME(), '{CleanupRunStatus.Running}', @fingerprint, @dry, @steps, @phase, @profileJson, @planNotes, '{CleanupJournalConstants.Mechanism}')";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@id", runId);
        command.Parameters.AddWithValue("@profile", plan.ProfileName);
        command.Parameters.AddWithValue("@fingerprint", plan.SchemaFingerprint);
        command.Parameters.AddWithValue("@dry", dryRun);
        command.Parameters.AddWithValue("@steps", plan.Steps.Count);
        command.Parameters.AddWithValue("@phase", "starting");
        command.Parameters.AddWithValue("@profileJson", JsonSerializer.Serialize(profile, CleanupJournalJsonContext.Default.CleanupProfile));
        var notes = new CleanupPlanNotes(
            plan.TriggerDecisions,
            plan.Warnings,
            plan.StopEdges,
            plan.MissingRepointTargets ?? new List<string>(),
            plan.DataLinks, plan.KeptTables, plan.NamingLinks);
        command.Parameters.AddWithValue("@planNotes", JsonSerializer.Serialize(notes, CleanupJournalJsonContext.Default.CleanupPlanNotes));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AppendRunLogAsync(ICleanupDbSession session, Guid runId, IReadOnlyList<string> lines, CancellationToken cancellationToken = default)
    {
        if (lines.Count == 0)
        {
            return;
        }

        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var table = new DataTable();
        table.Columns.Add("RunId", typeof(Guid));
        table.Columns.Add("WrittenOn", typeof(DateTime));
        table.Columns.Add("Line", typeof(string));
        foreach (var line in lines)
        {
            table.Rows.Add(runId, DateTime.Now, line);
        }

        using var copy = new SqlBulkCopy(connection) { DestinationTableName = "_ch_cleanup_run_log", BulkCopyTimeout = 0 };
        copy.ColumnMappings.Add("RunId", "RunId");
        copy.ColumnMappings.Add("WrittenOn", "WrittenOn");
        copy.ColumnMappings.Add("Line", "Line");
        await copy.WriteToServerAsync(table, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ReadRunLogAsync(ICleanupDbSession session, Guid runId, int limit, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        if (!await ObjectExistsAsync(connection, "_ch_cleanup_run_log", cancellationToken))
        {
            return Array.Empty<string>();
        }

        string sql = $@"
SELECT Line FROM (
    SELECT TOP ({limit}) Id, Line FROM _ch_cleanup_run_log WHERE RunId = @run ORDER BY Id DESC
) tail
ORDER BY Id";
        var result = new List<string>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@run", runId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
        }

        return result;
    }

    public async Task<int> StorePlanOnlyAsync(ICleanupDbSession session, Guid runId, CleanupPlan plan, CleanupProfile profile, CancellationToken cancellationToken = default)
    {
        await EnsureJournalAsync(session, cancellationToken);
        await EnsureResumeColumnsAsync(session, cancellationToken);
        await EnsureProgressColumnsAsync(session, cancellationToken);
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var owned = await session.BeginTransactionAsync(cancellationToken);
        var transaction = MsSqlCleanupTransaction.TransactionOf(owned);
        await ExecuteAsync(connection, $@"
DELETE s FROM _ch_cleanup_step s JOIN _ch_cleanup_run r ON r.Id = s.RunId WHERE r.Status = '{CleanupRunStatus.Planned}';
DELETE FROM _ch_cleanup_run WHERE Status = '{CleanupRunStatus.Planned}';", cancellationToken, transaction);
        const string sql = $@"
INSERT INTO _ch_cleanup_run (Id, ProfileName, StartedOn, FinishedOn, Status, SchemaFingerprint, DryRun, StepCount, Phase, ProfileJson, PlanNotesJson, MaterializedOn)
VALUES (@id, @profile, SYSDATETIME(), SYSDATETIME(), '{CleanupRunStatus.Planned}', @fingerprint, 1, @steps, '', @profileJson, @planNotes, SYSDATETIME())";
        await using (var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 0 })
        {
            command.Parameters.AddWithValue("@id", runId);
            command.Parameters.AddWithValue("@profile", plan.ProfileName);
            command.Parameters.AddWithValue("@fingerprint", plan.SchemaFingerprint);
            command.Parameters.AddWithValue("@steps", plan.Steps.Count);
            command.Parameters.AddWithValue("@profileJson", JsonSerializer.Serialize(profile, CleanupJournalJsonContext.Default.CleanupProfile));
            var notes = new CleanupPlanNotes(
                plan.TriggerDecisions,
                plan.Warnings,
                plan.StopEdges,
                plan.MissingRepointTargets ?? new List<string>(),
                plan.DataLinks, plan.KeptTables, plan.NamingLinks);
            command.Parameters.AddWithValue("@planNotes", JsonSerializer.Serialize(notes, CleanupJournalJsonContext.Default.CleanupPlanNotes));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertStepsAsync(session, runId, plan, cancellationToken, transaction);
        int stored = Convert.ToInt32(await ScalarAsync(connection, "SELECT COUNT(*) FROM _ch_cleanup_step WHERE RunId = '" + runId + "'", cancellationToken, transaction));
        await owned.CommitAsync(cancellationToken);
        return stored;
    }

    public Task InsertStepsAsync(ICleanupDbSession session, Guid runId, CleanupPlan plan, CancellationToken cancellationToken)
    {
        return InsertStepsAsync(session, runId, plan, cancellationToken, null);
    }

    private async Task InsertStepsAsync(ICleanupDbSession session, Guid runId, CleanupPlan plan, CancellationToken cancellationToken, SqlTransaction? transaction)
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
        table.Columns.Add("FilterOperator", typeof(string));
        table.Columns.Add("FilterDate", typeof(DateTime));
        table.Columns.Add("FilterMaxRows", typeof(long));
        table.Columns.Add("FilterKeepNewest", typeof(long));
        table.Columns.Add("FilterDropData", typeof(bool));
        table.Columns.Add("HasCreatedOnColumn", typeof(bool));
        table.Columns.Add("TriggerName", typeof(string));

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
            var filter = step.RowFilter;
            row["FilterOperator"] = filter is { HasDate: true } ? filter.DateOperator.ToString() : (object)DBNull.Value;
            row["FilterDate"] = filter is null || !filter.HasDate ? DBNull.Value : filter.Date!.Value;
            row["FilterMaxRows"] = filter is null || !filter.HasLimit ? DBNull.Value : filter.MaxRows!.Value;
            row["FilterKeepNewest"] = filter is null || !filter.HasKeepNewest ? DBNull.Value : filter.KeepNewest!.Value;
            row["FilterDropData"] = filter is null || !filter.HoldsRowsBack ? DBNull.Value : filter.DropData;
            row["HasCreatedOnColumn"] = step.HasCreatedOnColumn;
            row["TriggerName"] = step.Trigger ?? (object)DBNull.Value;
            table.Rows.Add(row);
        }

        using var copy = new SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction) { DestinationTableName = "_ch_cleanup_step", BulkCopyTimeout = 0 };
        foreach (DataColumn column in table.Columns)
        {
            copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        }
        await copy.WriteToServerAsync(table, cancellationToken);
    }

    public Task MarkStepAsync(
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
        return MarkStepsAsync(session, transaction, runId, [stepNumber], status, planned, affected, message, cancellationToken);
    }

    public async Task MarkStepsAsync(
        ICleanupDbSession session,
        ICleanupDbTransaction? transaction,
        Guid runId,
        IReadOnlyCollection<int> stepNumbers,
        string status,
        long planned,
        long affected,
        string? message,
        CancellationToken cancellationToken = default)
    {
        if (stepNumbers.Count == 0)
        {
            return;
        }

        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var sqlTransaction = MsSqlCleanupTransaction.TransactionOf(transaction);
        string sql = $@"
UPDATE _ch_cleanup_step
SET Status = @status,
    PlannedRows = @planned,
    AffectedRows = @affected,
    StartedOn = ISNULL(StartedOn, SYSDATETIME()),
    FinishedOn = CASE WHEN @status IN ('done', 'failed', 'skipped', 'cancelled') THEN SYSDATETIME() ELSE NULL END,
    Message = COALESCE(@message, Message)
WHERE RunId = @run AND StepNumber IN ({string.Join(", ", stepNumbers)})";
        await using var command = new SqlCommand(sql, connection, sqlTransaction) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@planned", planned);
        command.Parameters.AddWithValue("@affected", affected);
        command.Parameters.AddWithValue("@message", message ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@run", runId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveToolAsync(ICleanupDbSession session, Guid runId, IReadOnlyCollection<int> stepNumbers, CleanupToolChoice choice, bool preliminary, CancellationToken cancellationToken = default)
    {
        if (stepNumbers.Count == 0)
        {
            return;
        }
        string sql = $@"UPDATE _ch_cleanup_step SET Strategy = @strategy, Message = @message
WHERE RunId = @run AND StepNumber IN ({string.Join(", ", stepNumbers)})
  AND Status NOT IN ('done', 'skipped', 'failed', 'cancelled')";
        await using var command = new SqlCommand(sql, MsSqlCleanupSession.ConnectionOf(session)) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@run", runId);
        command.Parameters.AddWithValue("@strategy", choice.Strategy.ToString());
        command.Parameters.AddWithValue("@message", (preliminary ? "preflight estimate; rechecked before execution: " : "selected before execution: ") + choice.Describe());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetPhaseAsync(ICleanupDbSession session, Guid runId, string phase, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = "UPDATE _ch_cleanup_run SET Phase = @phase, HeartbeatOn = SYSDATETIME() WHERE Id = @id";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@id", runId);
        command.Parameters.AddWithValue("@phase", phase.Length == 0 ? (object)DBNull.Value : phase[..Math.Min(phase.Length, PhaseLength)]);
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
        command.Parameters.AddWithValue("@invariants", JsonSerializer.Serialize(invariants, CleanupJournalJsonContext.Default.ListCleanupInvariantResult));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CloseRunAsync(ICleanupDbSession session, Guid runId, string status, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = "UPDATE _ch_cleanup_run SET Status = @status, FinishedOn = SYSDATETIME(), HeartbeatOn = NULL WHERE Id = @id";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@id", runId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid?> ReadUnfinishedRunAsync(ICleanupDbSession session, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = "SELECT TOP 1 Id FROM _ch_cleanup_run WHERE FinishedOn IS NULL ORDER BY StartedOn DESC";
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
                invariants = JsonSerializer.Deserialize(invariantsJson, CleanupJournalJsonContext.Default.ListCleanupInvariantResult) ?? new List<CleanupInvariantResult>();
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
        await EnsureResumeColumnsAsync(session, cancellationToken);
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var state = await ReadPlanOfRunAsync(session, runId, cancellationToken);
        return state is null || state.Before.Fingerprint.Length == 0 || !state.MaterializationFinished ? null : state;
    }

    public async Task<CleanupResumeState?> ReadPlanOfRunAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken)
    {
        await EnsureResumeColumnsAsync(session, cancellationToken);
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string head = $@"
SELECT SchemaFingerprint, StepCount, BeforeFingerprint, BeforeProcessStateRows, BeforeOrphans, MaterializedRows,
       MaterializedOn, ProfileJson, ProfileName, DryRun, BeforeTotalRows, PlanNotesJson, Mechanism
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
        string? planNotesJson = null;
        bool dryRun = false;
        string? mechanism = null;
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
            dryRun = reader.GetBoolean(9);
            mechanism = reader.IsDBNull(12) ? null : reader.GetString(12);
            beforeTotal = reader.IsDBNull(10) ? 0 : reader.GetInt64(10);
            planNotesJson = reader.IsDBNull(11) ? null : reader.GetString(11);
        }

        if (profileJson is null)
        {
            return null;
        }

        CleanupProfile? profile;
        try
        {
            profile = JsonSerializer.Deserialize(profileJson, CleanupJournalJsonContext.Default.CleanupProfile);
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
       UsesStaging, FilterColumn, FilterValue, SelfReferenceColumn, TableClass,
       FilterOperator, FilterDate, FilterMaxRows, HasCreatedOnColumn, TriggerName, FilterKeepNewest, FilterDropData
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
                    || !Enum.TryParse<CleanupTableClass>(reader.IsDBNull(11) ? string.Empty : reader.GetString(11), out var tableClass))
                {
                    return null;
                }

                steps.Add(new CleanupPlanStep(
                    number,
                    reader.GetString(1),
                    tableClass,
                    action,
                    CleanupTableEmptier.PlannedWay(action),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    0,
                    0,
                    0,
                    reader.GetBoolean(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    "restored from the journal of the run this one continues",
                    reader.IsDBNull(16) ? null : reader.GetString(16),
                    ReadStepFilter(reader, 12, 13, 14, 17, 18),
                    !reader.IsDBNull(15) && reader.GetBoolean(15)));
            }
        }

        if (steps.Count != stepCount)
        {
            return null;
        }

        var notes = string.IsNullOrWhiteSpace(planNotesJson)
            ? null
            : JsonSerializer.Deserialize(planNotesJson, CleanupJournalJsonContext.Default.CleanupPlanNotes);
        var plan = new CleanupPlan(
            connection.Database,
            profileName,
            DateTimeOffset.Now,
            fingerprint,
            profile.Roots,
            Array.Empty<string>(),
            steps,
            notes?.TriggerDecisions ?? Array.Empty<CleanupTriggerDecision>(),
            notes?.Warnings ?? Array.Empty<string>(),
            notes?.StopEdges ?? Array.Empty<string>(),
            notes?.MissingRepointTargets,
            notes?.DataLinks,
            notes?.KeptTables,
            notes?.NamingLinks);

        return new CleanupResumeState(fingerprint, stepCount, new CleanupSnapshot(beforeFingerprint ?? string.Empty, beforeProcess, beforeOrphans, beforeTotal), finished, materialized, plan, profile, materializedDone, dryRun, mechanism);
    }

    public async Task<bool> IsRunAliveAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await EnsureHeartbeatColumnAsync(session, cancellationToken);
        string sql = $@"
SELECT CASE WHEN FinishedOn IS NULL AND (APPLOCK_MODE('public', 'CreatioHelper.Cleanup', 'Session') = 'Exclusive'
                 OR APPLOCK_TEST('public', 'CreatioHelper.Cleanup', 'Exclusive', 'Session') = 0)
            THEN 1 ELSE 0 END
FROM _ch_cleanup_run WHERE Id = '{runId}'";
        var value = await ScalarAsync(connection, sql, cancellationToken);
        return value is not null && Convert.ToInt32(value) == 1;
    }

    private static async Task<List<string>> ReadOwnTablesAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        string sql = $@"
SELECT t.name
FROM sys.tables t
WHERE SCHEMA_NAME(t.schema_id) = 'dbo'
  AND ({MsSqlCleanupWorkingTables.StartsWith("t.name", "_ch_cleanup_")} OR {MsSqlCleanupWorkingTables.IsOneOfThem("t.name")})
ORDER BY CASE WHEN t.name = '_ch_cleanup_run' THEN 1 ELSE 0 END, t.name";
        var result = new List<string>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    public async Task<CleanupTableRemoval> RemoveAllOwnTablesAsync(ICleanupDbSession session, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var tables = await ReadOwnTablesAsync(connection, cancellationToken);
        var outcome = await DropTablesAsync(
            connection,
            tables,
            "no table of this tool was present to remove",
            "the tables of this tool are gone by request: {0} table(s) removed, so this database keeps no decisions, no kept records, no roots, no settings and no record that it was ever cleaned",
            cancellationToken);
        return outcome;
    }

    public async Task RecordDroppedKeysAsync(ICleanupDbSession session, Guid runId, IReadOnlyList<CleanupDroppedKey> keys, CancellationToken cancellationToken = default)
    {
        foreach (var key in keys)
        {
            var connection = MsSqlCleanupSession.ConnectionOf(session);
            await using var command = new SqlCommand(@"
IF NOT EXISTS (SELECT 1 FROM _ch_cleanup_dropped_key WHERE RunId = @run AND Name = @name)
INSERT INTO _ch_cleanup_dropped_key (RunId, Name, ParentTable, ReferencedTable, Definition, WasTrusted)
VALUES (@run, @name, @parent, @referenced, @definition, @trusted)", connection) { CommandTimeout = 0 };
            command.Parameters.AddWithValue("@run", runId);
            command.Parameters.AddWithValue("@name", key.Name);
            command.Parameters.AddWithValue("@parent", key.ParentTable);
            command.Parameters.AddWithValue("@referenced", key.ReferencedTable);
            command.Parameters.AddWithValue("@definition", key.Definition);
            command.Parameters.AddWithValue("@trusted", key.WasTrusted);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task AdoptDroppedKeysAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var owned = await session.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(connection, $@"
INSERT INTO _ch_cleanup_schema_change (Id, RunId, ObjectName, ChangeKind, AppliedOn, RevertedOn, RevertScript)
SELECT NEWID(), k.RunId, k.ParentTable + '.' + k.Name, '{CleanupSchemaChangeKind.KeyDropped}', SYSDATETIME(), NULL,
       N'IF OBJECT_ID(N''' + REPLACE(QUOTENAME(k.Name), '''', '''''') + N''', ''F'') IS NULL ' + k.Definition + N';'
       + CASE WHEN k.WasTrusted = 1 THEN N' ALTER TABLE ' + QUOTENAME(k.ParentTable) + N' WITH CHECK CHECK CONSTRAINT ' + QUOTENAME(k.Name) + N';' ELSE N'' END
FROM _ch_cleanup_dropped_key k;
DELETE FROM _ch_cleanup_dropped_key;", cancellationToken, MsSqlCleanupTransaction.TransactionOf(owned));
        await owned.CommitAsync(cancellationToken);
    }

    public async Task MarkTableMaterializedAsync(ICleanupDbSession session, Guid runId, string stage, string table, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
IF NOT EXISTS (SELECT 1 FROM _ch_cleanup_materialized WHERE RunId = @run AND Stage = @stage AND TableName = @table)
INSERT INTO _ch_cleanup_materialized (RunId, Stage, TableName) VALUES (@run, @stage, @table)";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@run", runId);
        command.Parameters.AddWithValue("@stage", stage);
        command.Parameters.AddWithValue("@table", table);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ReadMaterializedTablesAsync(ICleanupDbSession session, Guid runId, string stage, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var found = new List<string>();
        if (!await ObjectExistsAsync(connection, "_ch_cleanup_materialized", cancellationToken))
        {
            return found;
        }

        await using var command = new SqlCommand("SELECT TableName FROM _ch_cleanup_materialized WHERE RunId = @run AND Stage = @stage", connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@run", runId);
        command.Parameters.AddWithValue("@stage", stage);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(reader.GetString(0));
        }

        return found;
    }

    public async Task MarkTableStayAsync(ICleanupDbSession session, Guid runId, CleanupTableStay stay, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = "INSERT INTO _ch_cleanup_materialized (RunId, Stage, TableName, State) VALUES (@run, @stage, @table, @state)";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@run", runId);
        command.Parameters.AddWithValue("@stage", StayStage);
        command.Parameters.AddWithValue("@table", stay.Table);
        command.Parameters.AddWithValue("@state", JsonSerializer.Serialize(stay, CleanupJournalJsonContext.Default.CleanupTableStay));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AddLostRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, Guid runId, string table, long rows, CancellationToken cancellationToken = default)
    {
        const string sql = @"
UPDATE _ch_cleanup_materialized SET State = CONVERT(bigint, State) + @rows WHERE RunId = @run AND Stage = @stage AND TableName = @table;
IF @@ROWCOUNT = 0
INSERT INTO _ch_cleanup_materialized (RunId, Stage, TableName, State) VALUES (@run, @stage, @table, @rows);";
        await using var command = new SqlCommand(sql, MsSqlCleanupSession.ConnectionOf(session), MsSqlCleanupTransaction.TransactionOf(transaction)) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@run", runId);
        command.Parameters.AddWithValue("@stage", LostStage);
        command.Parameters.AddWithValue("@table", table);
        command.Parameters.AddWithValue("@rows", rows);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, long>> ReadLostRowsAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var found = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (!await ObjectExistsAsync(connection, "_ch_cleanup_materialized", cancellationToken))
        {
            return found;
        }

        await using var command = new SqlCommand("SELECT TableName, CONVERT(bigint, State) FROM _ch_cleanup_materialized WHERE RunId = @run AND Stage = @stage", connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@run", runId);
        command.Parameters.AddWithValue("@stage", LostStage);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found[reader.GetString(0)] = reader.GetInt64(1);
        }

        return found;
    }

    public async Task<IReadOnlyList<CleanupTableStay>> ReadTableStaysAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var found = new List<CleanupTableStay>();
        if (!await ObjectExistsAsync(connection, "_ch_cleanup_materialized", cancellationToken))
        {
            return found;
        }

        await using var command = new SqlCommand("SELECT State FROM _ch_cleanup_materialized WHERE RunId = @run AND Stage = @stage", connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@run", runId);
        command.Parameters.AddWithValue("@stage", StayStage);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(JsonSerializer.Deserialize(reader.GetString(0), CleanupJournalJsonContext.Default.CleanupTableStay)!);
        }

        return found;
    }

    public async Task<string> RemoveJournalAsync(ICleanupDbSession session, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var tables = new List<string> { "_ch_cleanup_run_log", "_ch_cleanup_step", "_ch_cleanup_materialized", "_ch_cleanup_dropped_key", "_ch_cleanup_schema_change", "_ch_cleanup_run" };
        var outcome = await DropTablesAsync(
            connection,
            tables,
            "no journal tables were present to remove",
            "journal removed by request: {0} table(s) are gone, so this database keeps no record that it was cleaned and a later run cannot tell that one already happened",
            cancellationToken);
        return outcome.Note;
    }

    private static async Task<CleanupTableRemoval> DropTablesAsync(
        SqlConnection connection,
        IReadOnlyList<string> tables,
        string nothingNote,
        string removedNote,
        CancellationToken cancellationToken)
    {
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
            ? nothingNote
            : string.Format(CultureInfo.InvariantCulture, removedNote, removed);
        if (failures.Count > 0)
        {
            note += ". Still present: " + string.Join("; ", failures);
        }

        return new CleanupTableRemoval(failures.Count == 0, note);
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

    public async Task ClearHeartbeatAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        if (!await ObjectExistsAsync(connection, "_ch_cleanup_run", cancellationToken))
        {
            return;
        }

        const string sql = $"UPDATE _ch_cleanup_run SET HeartbeatOn = NULL WHERE Id = @id AND Status = '{CleanupRunStatus.Running}'";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        command.Parameters.AddWithValue("@id", runId);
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
WHERE RunId = @run AND RevertedOn IS NULL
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

    public async Task<IReadOnlyList<Guid>> ReadClosedRunsWithPendingSchemaChangesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        if (!await ObjectExistsAsync(connection, "_ch_cleanup_schema_change", cancellationToken))
        {
            return Array.Empty<Guid>();
        }

        const string sql = @"
SELECT c.RunId
FROM _ch_cleanup_schema_change c
JOIN _ch_cleanup_run r ON r.Id = c.RunId
WHERE c.RevertedOn IS NULL AND r.FinishedOn IS NOT NULL
GROUP BY c.RunId
ORDER BY MAX(c.AppliedOn) DESC";
        var runs = new List<Guid>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(reader.GetGuid(0));
        }

        return runs;
    }

    public async Task<long> CountAllPendingSchemaChangesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var value = await ScalarAsync(connection, "SELECT COUNT_BIG(*) FROM _ch_cleanup_schema_change WHERE RevertedOn IS NULL", cancellationToken);
        return Convert.ToInt64(value);
    }

    public async Task<IReadOnlyDictionary<string, long>> CountPendingSchemaChangesByKindAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var counted = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        const string sql = @"
SELECT ChangeKind, COUNT_BIG(*)
FROM _ch_cleanup_schema_change
WHERE RunId = @run AND RevertedOn IS NULL
GROUP BY ChangeKind";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@run", runId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counted[reader.GetString(0)] = reader.GetInt64(1);
        }

        return counted;
    }

    public async Task ResumeRunAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand($"UPDATE _ch_cleanup_run SET Status = '{CleanupRunStatus.Running}' WHERE Id = @id", connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@id", runId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CancelUnfinishedStepsAsync(ICleanupDbSession session, Guid runId, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = "UPDATE _ch_cleanup_step SET Status = 'cancelled', FinishedOn = SYSDATETIME() WHERE RunId = @id AND Status IN ('pending', 'running')";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@id", runId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid?> ReadLastPlannedRunAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
SELECT TOP 1 r.Id
FROM _ch_cleanup_run r
WHERE r.ProfileJson IS NOT NULL
  AND EXISTS (SELECT 1 FROM _ch_cleanup_step s WHERE s.RunId = r.Id AND s.UsesStaging IS NOT NULL)
ORDER BY CASE WHEN r.FinishedOn IS NULL THEN 0 ELSE 1 END, r.StartedOn DESC";
        var value = await ScalarAsync(connection, sql, cancellationToken);
        return value is Guid runId ? runId : null;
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

    private static async Task<object?> ScalarAsync(SqlConnection connection, string sql, CancellationToken cancellationToken, SqlTransaction? transaction = null)
    {
        await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 0 };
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
DECLARE @run uniqueidentifier = (SELECT TOP 1 Id FROM _ch_cleanup_run WHERE Status = '{CleanupRunStatus.Running}' ORDER BY StartedOn DESC);
IF @run IS NULL
    SELECT CONVERT(bit, 0) AS Running, CONVERT(bigint, 0) AS Finished, CONVERT(bigint, 0) AS Total,
           CONVERT(bigint, 0) AS Touched, CONVERT(bigint, 0) AS Deleted,
           CONVERT(sysname, '') AS TableName, CONVERT(nvarchar(40), '') AS ActionName,
           CONVERT(nvarchar(200), '') AS Phase, CONVERT(bit, 0) AS Alive, CONVERT(int, -1) AS HeartbeatAge,
           CONVERT(int, 0) AS CurrentStep, CONVERT(float, 0) AS CurrentStepSeconds, CONVERT(bigint, 0) AS Borrowed,
           CONVERT(uniqueidentifier, '00000000-0000-0000-0000-000000000000') AS RunId;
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
        ISNULL((SELECT TOP 1 CASE WHEN FinishedOn IS NULL AND (APPLOCK_MODE('public', 'CreatioHelper.Cleanup', 'Session') = 'Exclusive'
                          OR APPLOCK_TEST('public', 'CreatioHelper.Cleanup', 'Exclusive', 'Session') = 0) THEN CONVERT(bit, 1) ELSE CONVERT(bit, 0) END
                  FROM _ch_cleanup_run WHERE Id = @run), CONVERT(bit, 0)) AS Alive,
        ISNULL((SELECT TOP 1 CASE WHEN HeartbeatOn IS NULL THEN -1 ELSE DATEDIFF(second, HeartbeatOn, SYSDATETIME()) END
                  FROM _ch_cleanup_run WHERE Id = @run), -1) AS HeartbeatAge,
        CASE WHEN @onStep = 1 THEN @beat ELSE @closed END AS CurrentStep,
        CASE WHEN @onStep = 1
             THEN ISNULL((SELECT TOP 1 DATEDIFF(second, CurrentStepOn, SYSDATETIME()) FROM _ch_cleanup_run WHERE Id = @run), 0)
             ELSE 0 END AS CurrentStepSeconds,
        (SELECT COUNT_BIG(*) FROM _ch_cleanup_schema_change WHERE RunId = @run AND RevertedOn IS NULL) AS Borrowed,
        @run AS RunId;
END;";

        bool running;
        bool alive;
        long heartbeatAge;
        long finished, total, touched, deleted, borrowed;
        int currentStep;
        double currentStepSeconds;
        string table, action, phase;
        Guid runId;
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
            heartbeatAge = ReadLong(reader, "HeartbeatAge");
            currentStep = (int)ReadLong(reader, "CurrentStep");
            runId = ReadGuid(reader, "RunId");
            currentStepSeconds = ReadDouble(reader, "CurrentStepSeconds");
            borrowed = ReadLong(reader, "Borrowed");
        }

        if (!running)
        {
            return empty;
        }

        var recent = new List<CleanupStepTrace>();
        const string stepsSql = $@"
DECLARE @run uniqueidentifier = (SELECT TOP 1 Id FROM _ch_cleanup_run WHERE Status = '{CleanupRunStatus.Running}' ORDER BY StartedOn DESC);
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

        return new CleanupRunProgress(true, alive, finished, total, touched, table, action, phase, recent, currentStep, currentStepSeconds, borrowed, deleted, runId, heartbeatAge);
    }

    private static CleanupRowFilter? ReadStepFilter(SqlDataReader reader, int operatorOrdinal, int dateOrdinal, int maxRowsOrdinal, int keepNewestOrdinal, int dropDataOrdinal)
    {

        var dateOperator = CleanupDateOperator.None;
        DateTime? date = null;
        if (!reader.IsDBNull(operatorOrdinal) && !reader.IsDBNull(dateOrdinal)
            && Enum.TryParse<CleanupDateOperator>(reader.GetString(operatorOrdinal), true, out var parsed))
        {
            dateOperator = parsed;
            date = reader.GetDateTime(dateOrdinal);
        }

        long? maxRows = reader.IsDBNull(maxRowsOrdinal) ? null : reader.GetInt64(maxRowsOrdinal);
        long? keepNewest = keepNewestOrdinal < 0 || reader.IsDBNull(keepNewestOrdinal) ? null : reader.GetInt64(keepNewestOrdinal);
        bool dropData = !reader.IsDBNull(dropDataOrdinal) && reader.GetBoolean(dropDataOrdinal);
        var filter = new CleanupRowFilter(dateOperator, date, maxRows, keepNewest, dropData);
        return filter.IsSet ? filter : null;
    }

    private static Guid ReadGuid(SqlDataReader reader, string column)
    {
        int ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? Guid.Empty : reader.GetGuid(ordinal);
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
