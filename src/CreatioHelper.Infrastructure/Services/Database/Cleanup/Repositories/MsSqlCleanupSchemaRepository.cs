using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

public sealed class MsSqlCleanupSchemaRepository : ICleanupSchemaRepository
{
    public async Task<bool> ObjectExistsAsync(ICleanupDbSession session, string name, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand("SELECT OBJECT_ID(@name)", connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@name", name);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is not null && value is not DBNull;
    }

    public async Task<IReadOnlyCollection<string>> ReadObjectNamesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = new SqlCommand(
            "SELECT name FROM sys.tables WHERE SCHEMA_NAME(schema_id) = 'dbo' UNION ALL SELECT name FROM sys.views WHERE SCHEMA_NAME(schema_id) = 'dbo'",
            connection)
        { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public async Task<IReadOnlyList<CleanupDroppedKey>> ReadKeysReferencingAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
SELECT fk.name,
       parent_table = OBJECT_NAME(fk.parent_object_id),
       referenced_table = OBJECT_NAME(fk.referenced_object_id),
       was_trusted = CASE WHEN fk.is_not_trusted = 0 AND fk.is_disabled = 0 THEN 1 ELSE 0 END,
       definition = 'ALTER TABLE ' + QUOTENAME(OBJECT_NAME(fk.parent_object_id))
           + ' WITH NOCHECK ADD CONSTRAINT ' + QUOTENAME(fk.name) + ' FOREIGN KEY ('
           + (SELECT STRING_AGG(QUOTENAME(pc.name) COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY fkc.constraint_column_id)
              FROM sys.foreign_key_columns fkc
              JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
              WHERE fkc.constraint_object_id = fk.object_id)
           + ') REFERENCES ' + QUOTENAME(OBJECT_NAME(fk.referenced_object_id)) + ' ('
           + (SELECT STRING_AGG(QUOTENAME(rc.name) COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY fkc.constraint_column_id)
              FROM sys.foreign_key_columns fkc
              JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
              WHERE fkc.constraint_object_id = fk.object_id)
           + ')'
           + CASE WHEN fk.delete_referential_action_desc <> 'NO_ACTION' THEN ' ON DELETE ' + REPLACE(fk.delete_referential_action_desc, '_', ' ') ELSE '' END
           + CASE WHEN fk.update_referential_action_desc <> 'NO_ACTION' THEN ' ON UPDATE ' + REPLACE(fk.update_referential_action_desc, '_', ' ') ELSE '' END
FROM sys.foreign_keys fk
WHERE fk.referenced_object_id = OBJECT_ID(@table) AND fk.parent_object_id <> fk.referenced_object_id";
        var keys = new List<CleanupDroppedKey>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@table", table);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            keys.Add(new CleanupDroppedKey(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(4), reader.GetInt32(3) == 1));
        }

        return keys;
    }

    public async Task<IReadOnlyCollection<string>> ReadNonClusteredIndexNamesAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
SELECT i.name FROM sys.indexes i
WHERE i.object_id = OBJECT_ID(@table) AND i.type_desc = 'NONCLUSTERED'
  AND i.is_primary_key = 0 AND i.is_unique_constraint = 0 AND i.is_disabled = 0";
        var names = new List<string>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@table", table);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public async Task<bool> HasGeneratedColumnsAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
SELECT COUNT(*) FROM sys.columns
WHERE object_id = OBJECT_ID(@table) AND (is_computed = 1 OR is_identity = 1 OR is_rowguidcol = 1)";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@table", table);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is int count && count > 0;
    }

    public async Task<IReadOnlyCollection<string>> ReadPartitionedTablesAsync(ICleanupDbSession session, bool onlyWithAlignedIndexes, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string sql = onlyWithAlignedIndexes
            ? @"SELECT t.name
FROM sys.tables t
JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id IN (0, 1)
WHERE SCHEMA_NAME(t.schema_id) = 'dbo' AND i.data_space_id IN (SELECT data_space_id FROM sys.partition_schemes)
GROUP BY t.name, t.object_id
HAVING NOT EXISTS (
    SELECT 1 FROM sys.indexes o
    WHERE o.object_id = t.object_id AND o.index_id > 1
      AND o.data_space_id NOT IN (SELECT data_space_id FROM sys.partition_schemes))"
            : @"SELECT t.name
FROM sys.tables t
JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id IN (0, 1)
WHERE SCHEMA_NAME(t.schema_id) = 'dbo' AND i.data_space_id IN (SELECT data_space_id FROM sys.partition_schemes)";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public async Task<bool> HasRowsAsync(ICleanupDbSession session, string name, CancellationToken cancellationToken = default)
    {
        if (!await ObjectExistsAsync(session, name, cancellationToken))
        {
            return false;
        }

        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand($"SELECT TOP (1) 1 FROM {Quote(name)}", connection) { CommandTimeout = 0 };
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is not null && value is not DBNull;
    }

    public async Task<string> ReadFingerprintAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand(CleanupFingerprint.Sql, connection) { CommandTimeout = 0 };
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value?.ToString() ?? string.Empty;
    }

    public async Task<IReadOnlyList<CleanupIndexOnColumn>> ReadDisabledIndexesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var found = new List<CleanupIndexOnColumn>();
        const string sql = @"
SELECT t.name, c.name, i.name
FROM sys.indexes i
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 AND ic.key_ordinal = 1
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
JOIN sys.tables t ON t.object_id = i.object_id
WHERE i.is_disabled = 1 AND i.type_desc = 'NONCLUSTERED' AND t.name NOT LIKE '[_]ch[_]%'";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new CleanupIndexOnColumn(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        return found;
    }

    public async Task<IReadOnlyList<CleanupFilteredIndex>> ReadFilteredIndexesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var found = new List<CleanupFilteredIndex>();
        const string sql = @"
SELECT t.name, c.name, i.name, i.filter_definition
FROM sys.indexes i
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 AND ic.key_ordinal = 1
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
JOIN sys.tables t ON t.object_id = i.object_id
WHERE i.has_filter = 1 AND i.is_disabled = 0 AND i.type_desc = 'NONCLUSTERED'
  AND i.is_primary_key = 0 AND i.is_unique_constraint = 0 AND t.name NOT LIKE '[_]ch[_]%'";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new CleanupFilteredIndex(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? string.Empty : reader.GetString(3)));
        }

        return found;
    }

    public async Task<IReadOnlyList<CleanupColumnRef>> ReadNotNullColumnsOfFilteredTablesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var found = new List<CleanupColumnRef>();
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
            found.Add(new CleanupColumnRef(reader.GetString(0), reader.GetString(1)));
        }

        return found;
    }

    public async Task<IReadOnlyList<CleanupFilteredIndex>> ReadFilteredIndexesReachedByTriggersAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var found = new List<CleanupFilteredIndex>();
        const string sql = @"
SELECT DISTINCT t.name, c.name, i.name, i.filter_definition
FROM sys.triggers tr
JOIN sys.sql_expression_dependencies d ON d.referencing_id = tr.object_id
JOIN sys.tables t ON t.object_id = d.referenced_id
JOIN sys.indexes i ON i.object_id = t.object_id AND i.has_filter = 1 AND i.is_disabled = 0
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 AND ic.key_ordinal = 1
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE tr.parent_id = OBJECT_ID(@table)
  AND tr.is_disabled = 0
  AND i.is_primary_key = 0 AND i.is_unique_constraint = 0
  AND t.name NOT LIKE '[_]ch[_]%'";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@table", table);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new CleanupFilteredIndex(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? string.Empty : reader.GetString(3)));
        }

        return found;
    }

    public async Task<bool> FilterMatchesNoRowAsync(ICleanupDbSession session, string table, string filter, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand($"SELECT TOP (1) 1 FROM {Quote(table)} WHERE {filter}", connection) { CommandTimeout = 0 };
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null || value is DBNull;
    }

    public async Task EnableIndexAsync(ICleanupDbSession session, string table, string index, CancellationToken cancellationToken = default)
    {
        await RunSchemaScriptAsync(session, $"ALTER INDEX {Quote(index)} ON {Quote(table)} REBUILD", cancellationToken);
    }

    public async Task<string?> BuildIndexWithoutFilterScriptAsync(ICleanupDbSession session, string table, string index, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

    public async Task SuspendForeignKeyAsync(ICleanupDbSession session, string parentTable, string constraint, CancellationToken cancellationToken = default)
    {
        await RunSchemaScriptAsync(session, $"ALTER TABLE {Quote(parentTable)} NOCHECK CONSTRAINT {Quote(constraint)}", cancellationToken);
    }

    public async Task<ICleanupRunLock> TakeRunLockAsync(ICleanupDbSession session, TimeSpan wait, Action<string>? report, CancellationToken cancellationToken = default)
    {
        return await CleanupDatabaseLock.TakeAsync(session, wait, cancellationToken, report);
    }

    public async Task<string?> ReadRecoveryModelAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand("SELECT CONVERT(nvarchar(20), DATABASEPROPERTYEX(DB_NAME(), 'Recovery'))", connection) { CommandTimeout = 30 };
        object? found = await command.ExecuteScalarAsync(cancellationToken);
        return found as string;
    }

    public async Task<int> ReadSessionIdAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand("SELECT @@SPID", connection) { CommandTimeout = 30 };
        object? found = await command.ExecuteScalarAsync(cancellationToken);
        return found is null || found == DBNull.Value ? 0 : Convert.ToInt32(found);
    }

    public async Task<double?> ReadRollbackProgressAsync(ICleanupDbSession session, int databaseSessionId, CancellationToken cancellationToken = default)
    {
        if (databaseSessionId <= 0)
        {
            return null;
        }

        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
SELECT TOP (1) r.percent_complete
FROM sys.dm_exec_requests r
WHERE r.session_id = @id AND r.percent_complete > 0";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        command.Parameters.AddWithValue("@id", databaseSessionId);
        object? found = await command.ExecuteScalarAsync(cancellationToken);
        return found is null || found == DBNull.Value ? null : Convert.ToDouble(found);
    }

    public async Task RunSchemaScriptAsync(ICleanupDbSession session, string script, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand(script, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> SuspendUpdateTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var sqlTransaction = MsSqlCleanupTransaction.TransactionOf(transaction);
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
        await using (var command = new SqlCommand(sql, connection, sqlTransaction) { CommandTimeout = 0 })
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
            await using var disable = new SqlCommand($"ALTER TABLE {Quote(table)} DISABLE TRIGGER {Quote(name)}", connection, sqlTransaction) { CommandTimeout = 0 };
            await disable.ExecuteNonQueryAsync(cancellationToken);
        }

        return names;
    }

    public async Task<IReadOnlyList<string>> SuspendNamedTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, string table, IReadOnlyCollection<string> triggers, CancellationToken cancellationToken = default)
    {
        if (triggers.Count == 0)
        {
            return new List<string>();
        }

        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var sqlTransaction = MsSqlCleanupTransaction.TransactionOf(transaction);
        var wanted = triggers.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var names = new List<string>();
        string placeholders = string.Join(", ", wanted.Select((_, i) => "@t" + i.ToString()));
        string sql = @"
SELECT tr.name
FROM sys.triggers tr
WHERE tr.parent_class = 1
  AND tr.parent_id = OBJECT_ID(@table)
  AND tr.is_disabled = 0
  AND tr.name IN (" + placeholders + ")";
        await using (var command = new SqlCommand(sql, connection, sqlTransaction) { CommandTimeout = 0 })
        {
            command.Parameters.AddWithValue("@table", table);
            for (int i = 0; i < wanted.Count; i++)
            {
                command.Parameters.AddWithValue("@t" + i.ToString(), wanted[i]);
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                names.Add(reader.GetString(0));
            }
        }

        foreach (string name in names)
        {
            await using var disable = new SqlCommand($"ALTER TABLE {Quote(table)} DISABLE TRIGGER {Quote(name)}", connection, sqlTransaction) { CommandTimeout = 0 };
            await disable.ExecuteNonQueryAsync(cancellationToken);
        }

        return names;
    }

    public async Task ResumeTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, string table, IReadOnlyCollection<string> triggers, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var sqlTransaction = MsSqlCleanupTransaction.TransactionOf(transaction);
        foreach (string name in triggers)
        {
            await using var enable = new SqlCommand($"ALTER TABLE {Quote(table)} ENABLE TRIGGER {Quote(name)}", connection, sqlTransaction) { CommandTimeout = 0 };
            await enable.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<IReadOnlyList<CleanupDatabaseSession>> ReadOtherSessionsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var found = new List<CleanupDatabaseSession>();
        const string sql = @"
SELECT ISNULL(s.program_name, '(unnamed)') AS Program, ISNULL(s.host_name, '(unknown host)') AS HostName, COUNT(*) AS Sessions
FROM sys.dm_exec_sessions s
WHERE s.database_id = DB_ID() AND s.session_id <> @@SPID AND s.is_user_process = 1
GROUP BY s.program_name, s.host_name
ORDER BY COUNT(*) DESC";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new CleanupDatabaseSession(reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
        }

        return found;
    }

    public async Task<CleanupDisconnectResult> DisconnectOtherSessionsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

        return new CleanupDisconnectResult(closed, failed);
    }

    public async Task<CleanupForeignKeyEnd?> ReadForeignKeyEndAsync(ICleanupDbSession session, string constraint, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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

        if (childTable is null || childColumn is null || parentTable is null)
        {
            return null;
        }

        return new CleanupForeignKeyEnd(childTable, childColumn, parentTable, nullable, columns);
    }

    private static string Quote(string identifier)
    {
        return "[" + identifier.Replace("]", "]]") + "]";
    }
}