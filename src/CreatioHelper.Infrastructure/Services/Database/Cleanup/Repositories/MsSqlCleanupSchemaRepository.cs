using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

public sealed class MsSqlCleanupSchemaRepository : ICleanupSchemaRepository
{
    private const string ProductSql = @"
DECLARE @allUsers uniqueidentifier = 'A29A3BA5-4B0D-DE11-9A51-005056C00008';
DECLARE @version nvarchar(250) = NULL, @culture nvarchar(250) = NULL, @product nvarchar(250) = NULL;
IF OBJECT_ID('SysSettingsValue') IS NOT NULL AND OBJECT_ID('SysSettings') IS NOT NULL
BEGIN
    SELECT @version = v.TextValue
    FROM SysSettingsValue v
    JOIN SysSettings s ON s.Id = v.SysSettingsId
    WHERE s.Code = 'ConfigurationVersion' AND v.SysAdminUnitId = @allUsers;

    IF OBJECT_ID('SysCulture') IS NOT NULL
    BEGIN
        SELECT @culture = c.Name
        FROM SysSettingsValue v
        JOIN SysSettings s ON s.Id = v.SysSettingsId
        JOIN SysCulture c ON c.Id = v.GuidValue
        WHERE s.Code = 'PrimaryCulture' AND v.SysAdminUnitId = @allUsers;
    END
END
IF OBJECT_ID('SysPackage') IS NOT NULL
BEGIN
    SELECT @product = CASE
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankOnboardingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankSalesSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'Lending%')
            THEN 'Bank Sales & Bank Customer Journey & Lending & Marketing'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankOnboardingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankSalesSoftkey%')
            THEN 'Bank Sales & Bank Customer Journey'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesEnterprise')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'ServiceEnterpriseSoftkey')
            THEN 'Sales Enterprise & Marketing & Service Enterprise'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesEnterprise')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'CustomerCenterSoftkey')
            THEN 'Sales Enterprise & Marketing & Customer Center'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesCommerce')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'CustomerCenterSoftkey')
            THEN 'Sales Commerce & Marketing & Customer Center'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesTeam')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'CustomerCenterSoftkey')
            THEN 'Sales Team & Marketing & Customer Center'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesTeam')
            THEN 'Sales Team & Marketing'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesTeam') THEN 'Sales Team'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesCommerce') THEN 'Sales Commerce'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesEnterprise') THEN 'Sales Enterprise'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%') THEN 'Marketing'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'CustomerCenterSoftkey') THEN 'Customer Center'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'ServiceEnterpriseSoftkey') THEN 'Service Enterprise'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'Studio%') THEN 'Studio'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'Lending%') THEN 'Lending'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankSalesSoftkey%') THEN 'Bank Sales'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankOnboardingSoftkey%') THEN 'Bank Customer Journey'
        ELSE '?' END;
END
SELECT @product, @version, @culture;";

    public async Task<CreatioProductInfo> ReadProductAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand(ProductSql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return CreatioProductInfo.Unknown;
        }

        return new CreatioProductInfo(
            reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
            reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
            reader.IsDBNull(2) ? string.Empty : reader.GetString(2));
    }

    public async Task<bool> ObjectExistsAsync(ICleanupDbSession session, string name, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand("SELECT OBJECT_ID(@name)", connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@name", name);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is not null && value is not DBNull;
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
