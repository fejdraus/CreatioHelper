using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class MsSqlCleanupDecisionStore : ICleanupDecisionStore
{
    private const string Schema = @"
IF OBJECT_ID('_ch_cleanup_decision') IS NULL
CREATE TABLE _ch_cleanup_decision (
    TableName sysname NOT NULL,
    DecidedAction nvarchar(20) NOT NULL,
    DecidedOn datetime2 NOT NULL,
    CONSTRAINT PK_ch_cleanup_decision PRIMARY KEY (TableName)
);
IF OBJECT_ID('_ch_cleanup_keep') IS NULL
CREATE TABLE _ch_cleanup_keep (
    TableName sysname NOT NULL,
    RecordId uniqueidentifier NOT NULL,
    RecordName nvarchar(400) NULL,
    Reason nvarchar(1000) NULL,
    KeepLinkedData bit NOT NULL,
    Released bit NOT NULL,
    DecidedOn datetime2 NOT NULL,
    CONSTRAINT PK_ch_cleanup_keep PRIMARY KEY (TableName, RecordId)
);
IF COL_LENGTH('_ch_cleanup_keep', 'IsRepointTarget') IS NULL
ALTER TABLE _ch_cleanup_keep ADD IsRepointTarget bit NOT NULL CONSTRAINT DF_ch_cleanup_keep_target DEFAULT 0;
IF OBJECT_ID('_ch_cleanup_log') IS NULL
CREATE TABLE _ch_cleanup_log (
    TableName sysname NOT NULL,
    DecidedOn datetime2 NOT NULL,
    CONSTRAINT PK_ch_cleanup_log PRIMARY KEY (TableName)
);
IF OBJECT_ID('_ch_cleanup_option') IS NULL
CREATE TABLE _ch_cleanup_option (
    Name sysname NOT NULL,
    Value nvarchar(100) NOT NULL,
    DecidedOn datetime2 NOT NULL,
    CONSTRAINT PK_ch_cleanup_option PRIMARY KEY (Name)
);
IF OBJECT_ID('_ch_cleanup_root') IS NULL
CREATE TABLE _ch_cleanup_root (
    TableName sysname NOT NULL,
    DecidedOn datetime2 NOT NULL,
    CONSTRAINT PK_ch_cleanup_root PRIMARY KEY (TableName)
);";

    private const string ClearSql = @"
TRUNCATE TABLE _ch_cleanup_decision;
TRUNCATE TABLE _ch_cleanup_keep;
TRUNCATE TABLE _ch_cleanup_root;
TRUNCATE TABLE _ch_cleanup_option;
TRUNCATE TABLE _ch_cleanup_log;";

    public async Task<CleanupDecisions> LoadAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(connectionString, cancellationToken);
        await RunAsync(connection, Schema, cancellationToken);

        var tables = new List<CleanupTableOverride>();
        var kept = new List<CleanupKeepEntry>();
        var released = new List<string>();
        var roots = new List<string>();

        await using (var command = new SqlCommand("SELECT TableName, DecidedAction FROM _ch_cleanup_decision", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (Enum.TryParse<CleanupOverrideAction>(reader.GetString(1), true, out var action))
                {
                    tables.Add(new CleanupTableOverride(reader.GetString(0), null, action));
                }
            }
        }

        await using (var command = new SqlCommand("SELECT TableName, RecordId, RecordName, Reason, KeepLinkedData, Released, IsRepointTarget FROM _ch_cleanup_keep", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                string table = reader.GetString(0);
                var id = reader.GetGuid(1);
                if (reader.GetBoolean(5))
                {
                    released.Add(table + "|" + id);
                    continue;
                }

                kept.Add(new CleanupKeepEntry(
                    table,
                    id,
                    reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                    reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                    reader.GetBoolean(4),
                    false,
                    reader.GetBoolean(6)));
            }
        }

        var logTables = new List<string>();
        await using (var command = new SqlCommand("SELECT TableName FROM _ch_cleanup_log", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                logTables.Add(reader.GetString(0));
            }
        }

        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using (var command = new SqlCommand("SELECT Name, Value FROM _ch_cleanup_option", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                options[reader.GetString(0)] = reader.GetString(1);
            }
        }

        await using (var command = new SqlCommand("SELECT TableName FROM _ch_cleanup_root", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                roots.Add(reader.GetString(0));
            }
        }

        return new CleanupDecisions(tables, kept, released, roots, options, logTables);
    }

    public async Task SaveAsync(string connectionString, CleanupDecisions decisions, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(connectionString, cancellationToken);
        await RunAsync(connection, Schema, cancellationToken);
        await RunAsync(connection, ClearSql, cancellationToken);

        foreach (var table in decisions.Tables)
        {
            await using var command = new SqlCommand(
                "INSERT INTO _ch_cleanup_decision (TableName, DecidedAction, DecidedOn) VALUES (@table, @action, SYSDATETIME())",
                connection);
            command.Parameters.AddWithValue("@table", table.Table);
            command.Parameters.AddWithValue("@action", table.Action.ToString());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var record in decisions.KeptRecords)
        {
            await SaveRecordAsync(connection, record.Table, record.Id, record.Name, record.Reason, record.KeepLinkedData, false, record.RepointTarget, cancellationToken);
        }

        foreach (var released in decisions.ReleasedRecords)
        {
            var parts = released.Split('|');
            if (parts.Length != 2 || !Guid.TryParse(parts[1], out var id))
            {
                continue;
            }

            await SaveRecordAsync(connection, parts[0], id, null, null, true, true, false, cancellationToken);
        }

        foreach (var root in decisions.Roots)
        {
            await using var command = new SqlCommand(
                "INSERT INTO _ch_cleanup_root (TableName, DecidedOn) VALUES (@table, SYSDATETIME())",
                connection);
            command.Parameters.AddWithValue("@table", root);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var table in decisions.LogTables ?? new List<string>())
        {
            await using var command = new SqlCommand(
                "INSERT INTO _ch_cleanup_log (TableName, DecidedOn) VALUES (@table, SYSDATETIME())",
                connection);
            command.Parameters.AddWithValue("@table", table);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        if (decisions.Options is null)
        {
            return;
        }

        foreach (var option in decisions.Options)
        {
            await using var command = new SqlCommand(
                "INSERT INTO _ch_cleanup_option (Name, Value, DecidedOn) VALUES (@name, @value, SYSDATETIME())",
                connection);
            command.Parameters.AddWithValue("@name", option.Key);
            command.Parameters.AddWithValue("@value", option.Value);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task SaveRecordAsync(
        SqlConnection connection,
        string table,
        Guid id,
        string? name,
        string? reason,
        bool keepLinkedData,
        bool released,
        bool repointTarget,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(@"
MERGE _ch_cleanup_keep AS target
USING (SELECT @table AS TableName, @id AS RecordId) AS source
ON target.TableName = source.TableName AND target.RecordId = source.RecordId
WHEN MATCHED THEN UPDATE SET RecordName = @name, Reason = @reason, KeepLinkedData = @keep, Released = @released, IsRepointTarget = @target, DecidedOn = SYSDATETIME()
WHEN NOT MATCHED THEN INSERT (TableName, RecordId, RecordName, Reason, KeepLinkedData, Released, IsRepointTarget, DecidedOn)
VALUES (@table, @id, @name, @reason, @keep, @released, @target, SYSDATETIME());", connection);
        command.Parameters.AddWithValue("@table", table);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@name", (object?)name ?? DBNull.Value);
        command.Parameters.AddWithValue("@reason", (object?)reason ?? DBNull.Value);
        command.Parameters.AddWithValue("@keep", keepLinkedData);
        command.Parameters.AddWithValue("@released", released);
        command.Parameters.AddWithValue("@target", repointTarget);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!connectionString.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
        {
            builder.TrustServerCertificate = true;
        }

        var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task RunAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
