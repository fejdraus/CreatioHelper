using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using System.Text.RegularExpressions;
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

    public async Task<IReadOnlyList<CleanupIncomingKey>> ReadKeysPointingAtAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
SELECT fk.name, OBJECT_SCHEMA_NAME(fk.parent_object_id), OBJECT_NAME(fk.parent_object_id),
       OBJECT_SCHEMA_NAME(fk.referenced_object_id), OBJECT_NAME(fk.referenced_object_id),
       fk.delete_referential_action_desc, fk.update_referential_action_desc,
       fk.is_disabled, fk.is_not_trusted, fk.is_not_for_replication,
       COL_NAME(fkc.parent_object_id, fkc.parent_column_id), COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id),
       CONVERT(bit, CASE WHEN fk.parent_object_id = fk.referenced_object_id THEN 1 ELSE 0 END),
       CONVERT(bit, ISNULL(HAS_PERMS_BY_NAME(QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)), 'OBJECT', 'ALTER'), 0))
FROM sys.foreign_keys fk
JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
WHERE fk.referenced_object_id = OBJECT_ID(@table)
ORDER BY fk.object_id, fkc.constraint_column_id";
        var ends = new List<(CleanupIncomingKey Key, string Child, string Parent, string Actions, string State)>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@table", Quote(table));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string name = reader.GetString(0);
            string child = Quote(reader.GetString(1)) + "." + Quote(reader.GetString(2));
            string actions = ActionOf("DELETE", reader.GetString(5)) + ActionOf("UPDATE", reader.GetString(6)) + (reader.GetBoolean(9) ? " NOT FOR REPLICATION" : string.Empty);
            string state = reader.GetBoolean(7)
                ? $" ALTER TABLE {child} NOCHECK CONSTRAINT {Quote(name)};"
                : reader.GetBoolean(8) ? string.Empty : $" ALTER TABLE {child} WITH CHECK CHECK CONSTRAINT {Quote(name)};";
            ends.Add((
                new CleanupIncomingKey(
                    name,
                    reader.GetString(2),
                    [new CleanupKeyColumn(reader.GetString(10), reader.GetString(11))],
                    reader.GetString(5) == "NO_ACTION",
                    reader.GetBoolean(7),
                    reader.GetBoolean(12),
                    $"ALTER TABLE {child} DROP CONSTRAINT {Quote(name)};",
                    $"IF OBJECT_ID(N'{(Quote(reader.GetString(1)) + "." + Quote(name)).Replace("'", "''")}', 'F') IS NULL",
                    reader.GetBoolean(13)),
                child,
                Quote(reader.GetString(3)) + "." + Quote(reader.GetString(4)),
                actions,
                state));
        }

        return ends
            .GroupBy(end => end.Key.DropScript)
            .Select(group =>
            {
                var first = group.First();
                var columns = group.SelectMany(end => end.Key.Columns).ToList();
                string childColumns = string.Join(", ", columns.Select(column => Quote(column.Child)));
                string parentColumns = string.Join(", ", columns.Select(column => Quote(column.Parent)));
                return first.Key with
                {
                    Columns = columns,
                    RestoreScript = $"{first.Key.RestoreScript} ALTER TABLE {first.Child} WITH NOCHECK ADD CONSTRAINT {Quote(first.Key.Name)} FOREIGN KEY ({childColumns}) REFERENCES {first.Parent} ({parentColumns}){first.Actions};{first.State}"
                };
            })
            .ToList();
    }

    private static string ActionOf(string change, string action)
    {
        return action == "NO_ACTION" ? string.Empty : $" ON {change} {action.Replace('_', ' ')}";
    }

    public async Task<IReadOnlyList<CleanupLinkToSearch>> ReadLinksToSearchAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        string sql = $@"
SELECT OBJECT_NAME(fk.parent_object_id), COL_NAME(fkc.parent_object_id, fkc.parent_column_id), OBJECT_NAME(fk.referenced_object_id)
FROM sys.foreign_keys fk
JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
WHERE fk.is_disabled = 0 AND fk.is_not_trusted = 0
  AND OBJECT_SCHEMA_NAME(fk.parent_object_id) = 'dbo' AND OBJECT_SCHEMA_NAME(fk.referenced_object_id) = 'dbo'
  AND COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id) = 'Id'
  AND NOT EXISTS (SELECT 1 FROM sys.foreign_key_columns o WHERE o.constraint_object_id = fk.object_id AND o.constraint_column_id > 1)
  AND EXISTS (SELECT 1 FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
              WHERE i.object_id = fk.parent_object_id AND i.type IN (1, 2) AND i.is_disabled = 0 AND i.has_filter = 0 AND i.is_hypothetical = 0
                AND ic.key_ordinal = 1 AND ic.column_id = fkc.parent_column_id)
  AND {IdIsUnique("fk.parent_object_id")}";
        var links = new List<CleanupLinkToSearch>();
        await using var command = new SqlCommand(sql, MsSqlCleanupSession.ConnectionOf(session)) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            links.Add(new CleanupLinkToSearch(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        return links;
    }

    internal static string IdIsUnique(string table)
    {
        return $@"EXISTS (SELECT 1 FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
              WHERE i.object_id = {table} AND i.type IN (1, 2) AND i.is_unique = 1 AND i.is_disabled = 0 AND i.has_filter = 0 AND i.is_hypothetical = 0
              GROUP BY i.index_id
              HAVING COUNT(*) = 1 AND MAX(COL_NAME(ic.object_id, ic.column_id)) = 'Id')";
    }

    public async Task<CleanupTableTraits> ReadTableTraitsAsync(ICleanupDbSession session, string table, IReadOnlyCollection<string> heldTriggers, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string sql = $@"
DECLARE @id int = OBJECT_ID(@table);
DECLARE @live TABLE (Name sysname, IsInsteadOf bit);
INSERT INTO @live (Name, IsInsteadOf)
SELECT tr.name, tr.is_instead_of_trigger
FROM sys.triggers tr
WHERE tr.parent_id = @id AND tr.is_disabled = 0
  AND EXISTS (SELECT 1 FROM sys.trigger_events e WHERE e.object_id = tr.object_id AND e.type_desc = 'DELETE')
  AND tr.name NOT IN ({string.Join(", ", heldTriggers.Select(name => "N'" + name.Replace("'", "''") + "'").DefaultIfEmpty("N''"))});
SELECT CAST(NULL AS nvarchar(1)),
    CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM @live) THEN 1 ELSE 0 END),
    CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM @live WHERE IsInsteadOf = 1) THEN 1 ELSE 0 END),
    ISNULL(id.is_nullable, 0),
    (SELECT i.name
     FROM sys.indexes i
     JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 1 AND ic.column_id = id.column_id
     WHERE i.object_id = @id AND i.type = 1 AND i.is_disabled = 0),
    (SELECT TOP (1) i.name
     FROM sys.indexes i
     JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 1 AND ic.column_id = id.column_id
     WHERE i.object_id = @id AND i.type = 2 AND i.is_disabled = 0 AND i.has_filter = 0 AND i.is_hypothetical = 0
     ORDER BY i.is_unique DESC, i.index_id),
    CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM sys.sql_expression_dependencies d JOIN sys.views v ON v.object_id = d.referencing_id JOIN sys.indexes i ON i.object_id = v.object_id WHERE d.referenced_id = @id) THEN 1 ELSE 0 END),
    CONVERT(bit, CASE WHEN t.is_published = 1 OR t.is_merge_published = 1 OR t.is_schema_published = 1 OR t.is_replicated = 1 THEN 1 ELSE 0 END),
    t.is_tracked_by_cdc,
    CONVERT(bit, CASE WHEN t.temporal_type <> 0 THEN 1 ELSE 0 END),
    t.is_memory_optimized,
    CONVERT(bit, CASE WHEN {StorageFilter(connection.ServerVersion)} THEN 1 ELSE 0 END),
    CONVERT(bit, ISNULL(HAS_PERMS_BY_NAME(@table, 'OBJECT', 'ALTER'), 0)),
    CONVERT(bit, ISNULL(HAS_PERMS_BY_NAME(@table, 'OBJECT', 'DELETE'), 0)),
    CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM sys.columns c WHERE c.object_id = @id AND (c.system_type_id = 189 OR c.generated_always_type <> 0)) THEN 1 ELSE 0 END),
    CONVERT(bit, CASE WHEN EXISTS (
        SELECT 1 FROM sys.triggers tr WHERE tr.parent_id = @id AND tr.is_disabled = 0
          AND EXISTS (SELECT 1 FROM sys.trigger_events e WHERE e.object_id = tr.object_id AND e.type_desc = 'INSERT')
          AND tr.name NOT IN ({string.Join(", ", heldTriggers.Select(name => "N'" + name.Replace("'", "''") + "'").DefaultIfEmpty("N''"))})
    ) THEN 1 ELSE 0 END),
    CONVERT(bit, ISNULL(HAS_PERMS_BY_NAME(@table, 'OBJECT', 'SELECT'), 0)),
    CONVERT(bit, ISNULL(HAS_PERMS_BY_NAME(@table, 'OBJECT', 'INSERT'), 0)),
    CONVERT(bit, CASE WHEN HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE') = 1 AND HAS_PERMS_BY_NAME(OBJECT_SCHEMA_NAME(@id), 'SCHEMA', 'ALTER') = 1 THEN 1 ELSE 0 END)
FROM sys.tables t
LEFT JOIN sys.columns id ON id.object_id = t.object_id AND id.name = 'Id'
WHERE t.object_id = @id";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@table", Quote(table));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new CleanupTableTraits(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.GetBoolean(1),
            reader.GetBoolean(2),
            reader.GetBoolean(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetBoolean(6), reader.GetBoolean(7), reader.GetBoolean(8), reader.GetBoolean(9),
            reader.GetBoolean(10), reader.GetBoolean(11), reader.GetBoolean(12), reader.GetBoolean(13),
            reader.GetBoolean(14), reader.GetBoolean(15), false,
            reader.GetBoolean(16), reader.GetBoolean(17), reader.GetBoolean(18));
    }

    private static string StorageFilter(string version)
    {
        var engine = CleanupEngineCapabilities.ForMsSql(version, "unknown");
        return CleanupToolCatalog.Supports(engine, CleanupSqlFeature.LedgerMetadata) ? "t.is_node = 1 OR t.is_edge = 1 OR t.ledger_type <> 0"
            : CleanupToolCatalog.Supports(engine, CleanupSqlFeature.GraphMetadata) ? "t.is_node = 1 OR t.is_edge = 1" : "1 = 0";
    }

    public async Task<IReadOnlyList<CleanupTriggerTarget>> ReadTriggerTargetsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var found = new List<CleanupTriggerTarget>();
        const string sql = @"
SELECT DISTINCT OBJECT_NAME(tr.parent_id), tr.name, OBJECT_NAME(d.referenced_id), m.definition
FROM sys.triggers tr
JOIN sys.sql_modules m ON m.object_id = tr.object_id
JOIN sys.sql_expression_dependencies d ON d.referencing_id = tr.object_id
JOIN sys.tables t ON t.object_id = d.referenced_id
WHERE tr.parent_class = 1 AND tr.is_disabled = 0 AND d.referenced_id <> tr.parent_id AND m.definition IS NOT NULL";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string target = reader.GetString(2);
            string body = reader.GetString(3);
            string name = $@"(?:\[?dbo\]?\s*\.\s*)?\[?{Regex.Escape(target)}\b";
            bool inserts = Regex.IsMatch(body, $@"\b(?:INSERT|MERGE)(?:\s+INTO)?\s+{name}", RegexOptions.IgnoreCase);
            bool deletes = Regex.IsMatch(body, $@"\bDELETE(?:\s+FROM)?\s+{name}", RegexOptions.IgnoreCase)
                || Regex.IsMatch(body, $@"\bDELETE(?:\s+FROM)?\s+(?<alias>\w+)\b[\s\S]{{0,400}}?{name}\]?\s+(?:AS\s+)?\k<alias>\b", RegexOptions.IgnoreCase);
            found.Add(new CleanupTriggerTarget(reader.GetString(0), reader.GetString(1), target, inserts, deletes));
        }

        return found;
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

    public async Task<CleanupIndexScripts?> BuildIndexFilterScriptsAsync(ICleanupDbSession session, string table, string index, string filter, CancellationToken cancellationToken = default)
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
        if (await command.ExecuteScalarAsync(cancellationToken) is not string script)
        {
            return null;
        }

        int with = script.LastIndexOf(" WITH (", StringComparison.OrdinalIgnoreCase);
        return new CleanupIndexScripts(script, script[..with] + " WHERE " + filter + script[with..] + ";");
    }

    public string DisableIndexScript(string table, string index)
    {
        return $"ALTER INDEX {Quote(index)} ON {Quote(table)} DISABLE;";
    }

    public string ResumeForeignKeyScript(string table, string constraint, bool wasTrusted)
    {
        return wasTrusted
            ? $"ALTER TABLE {Quote(table)} WITH CHECK CHECK CONSTRAINT {Quote(constraint)};"
            : $"ALTER TABLE {Quote(table)} CHECK CONSTRAINT {Quote(constraint)};";
    }

    public string ResumeTriggerScript(string table, string trigger)
    {
        return $"ALTER TABLE {Quote(table)} ENABLE TRIGGER {Quote(trigger)};";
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

    public async Task<IReadOnlyList<string>> ReadEnabledTriggersAsync(ICleanupDbSession session, string table, IReadOnlyCollection<string> triggers, CancellationToken cancellationToken = default)
    {
        var names = await ReadTriggerNamesAsync(session, null, table, string.Empty, cancellationToken);
        return names.Where(name => triggers.Contains(name, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    public async Task<IReadOnlyList<string>> SuspendInsertTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken = default)
    {
        var names = await ReadTriggerNamesAsync(session, transaction, table,
            " AND EXISTS (SELECT 1 FROM sys.trigger_events e WHERE e.object_id = tr.object_id AND e.type_desc = 'INSERT')", cancellationToken);
        await SuspendTriggersAsync(session, transaction, table, names, cancellationToken);
        return names;
    }

    public async Task<IReadOnlyList<string>> SuspendUpdateTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken = default)
    {
        var names = await ReadTriggerNamesAsync(session, transaction, table, @"
  AND tr.is_instead_of_trigger = 0
  AND UPPER(OBJECT_DEFINITION(tr.object_id)) NOT LIKE '%RAISERROR%'
  AND UPPER(OBJECT_DEFINITION(tr.object_id)) NOT LIKE '%THROW%'
  AND EXISTS (SELECT 1 FROM sys.trigger_events e WHERE e.object_id = tr.object_id AND e.type_desc = 'UPDATE')", cancellationToken);
        await SuspendTriggersAsync(session, transaction, table, names, cancellationToken);
        return names;
    }

    private static async Task<List<string>> ReadTriggerNamesAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, string table, string condition, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        string sql = $@"
SELECT tr.name
FROM sys.triggers tr
WHERE tr.parent_class = 1 AND tr.parent_id = OBJECT_ID(@table) AND tr.is_disabled = 0{condition}";
        await using var command = new SqlCommand(sql, MsSqlCleanupSession.ConnectionOf(session), MsSqlCleanupTransaction.TransactionOf(transaction)) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@table", Quote(table));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public async Task SuspendTriggersAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, string table, IReadOnlyCollection<string> triggers, CancellationToken cancellationToken = default)
    {
        foreach (string name in triggers)
        {
            await using var disable = new SqlCommand($"ALTER TABLE {Quote(table)} DISABLE TRIGGER {Quote(name)}", MsSqlCleanupSession.ConnectionOf(session), MsSqlCleanupTransaction.TransactionOf(transaction)) { CommandTimeout = 0 };
            await disable.ExecuteNonQueryAsync(cancellationToken);
        }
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
