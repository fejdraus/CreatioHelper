using System.Globalization;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

public sealed class MsSqlCleanupWorkingSetRepository : ICleanupWorkingSetRepository
{
    private const string StagingPrefix = "_ch_del_";
    private const string FrontierPrefix = "_ch_frn_";
    private const string KeepPrefix = "_ch_keep_";
    private const string KeepFrontierPrefix = "_ch_kfr_";
    private const string KeepPendingPrefix = "_ch_kpn_";
    private const string PendingPrefix = "_ch_pnd_";
    private const string ReverseStagingPrefix = "_ch_rgc_";

    public async Task CreateSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default)
    {
        string name = NameOf(kind, table);
        string sql = $@"
IF OBJECT_ID(N'{name.Replace("'", "''")}') IS NULL
CREATE TABLE {Quote(name)} (Id uniqueidentifier NOT NULL PRIMARY KEY CLUSTERED);
ELSE
TRUNCATE TABLE {Quote(name)};";
        await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task EnsureSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default)
    {
        string name = NameOf(kind, table);
        string sql = $@"
IF OBJECT_ID(N'{name.Replace("'", "''")}') IS NULL
CREATE TABLE {Quote(name)} (Id uniqueidentifier NOT NULL PRIMARY KEY CLUSTERED);";
        await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> RefillFrontierAsync(ICleanupDbSession session, string table, CleanupSetKind from, CleanupSetKind to, CancellationToken cancellationToken = default)
    {
        if (!await SetExistsAsync(session, from, table, cancellationToken))
        {
            return 0;
        }

        await EnsureSetAsync(session, to, table, cancellationToken);
        string frontier = Quote(NameOf(to, table));
        await ExecuteAsync(session, $"TRUNCATE TABLE {frontier}", cancellationToken);
        return await ExecuteAsync(session, $"INSERT INTO {frontier} (Id) SELECT Id FROM {Quote(NameOf(from, table))}", cancellationToken);
    }

    public async Task<bool> SetExistsAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand("SELECT OBJECT_ID(@name)", connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@name", NameOf(kind, table));
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is not null && value is not DBNull;
    }

    public async Task<bool> SetHasRowsAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default)
    {
        if (!await SetExistsAsync(session, kind, table, cancellationToken))
        {
            return false;
        }

        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand($"SELECT TOP (1) 1 FROM {Quote(NameOf(kind, table))}", connection) { CommandTimeout = 0 };
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is not null && value is not DBNull;
    }

    public async Task<long> CountSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default)
    {
        if (!await SetExistsAsync(session, kind, table, cancellationToken))
        {
            return 0;
        }

        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand($"SELECT COUNT_BIG(*) FROM {Quote(NameOf(kind, table))}", connection) { CommandTimeout = 0 };
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(value);
    }

    public async Task<long> SeedAllRowsAsync(ICleanupDbSession session, string table, CleanupKeepScope keep, string? filterColumn, string? filterValue, long? maxRows, string? orderColumn, CancellationToken cancellationToken = default)
    {
        string keepPredicate = BuildKeepPredicate(keep);
        string rootFilter = filterColumn is null || filterValue is null
            ? string.Empty
            : $" AND t.{Quote(filterColumn)} = '{filterValue.Replace("'", "''")}'";
        string head = maxRows is > 0 ? $"TOP ({maxRows.Value}) t.Id" : "DISTINCT t.Id";
        string tail = maxRows is > 0
            ? Environment.NewLine + "GROUP BY t.Id" + Environment.NewLine + "ORDER BY "
                + (orderColumn is null ? "t.Id" : $"MIN(t.{Quote(orderColumn)}), t.Id")
            : string.Empty;
        string sql = $@"
INSERT INTO {Quote(NameOf(CleanupSetKind.Pending, table))} (Id)
SELECT {head}
FROM {Quote(table)} t
WHERE NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Staging, table))} d WHERE d.Id = t.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Pending, table))} q WHERE q.Id = t.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Keep, table))} h WHERE h.Id = t.Id){keepPredicate}{rootFilter}{tail}";
        return await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> SeedKeptRowsByDateAsync(ICleanupDbSession session, string table, CleanupRowFilter filter, CancellationToken cancellationToken = default)
    {
        if (!filter.HasDate)
        {
            return 0;
        }

        string survives = SurvivesTheDate(filter, "t");
        string sql = $@"
INSERT INTO {Quote(NameOf(CleanupSetKind.KeepPending, table))} (Id)
SELECT DISTINCT t.Id
FROM {Quote(table)} t
WHERE ({survives})
  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Keep, table))} d WHERE d.Id = t.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.KeepPending, table))} q WHERE q.Id = t.Id)";
        return await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> SeedKeptNewestRowsAsync(ICleanupDbSession session, string table, long count, CancellationToken cancellationToken = default)
    {
        if (count <= 0)
        {
            return 0;
        }

        string keep = Quote(NameOf(CleanupSetKind.Keep, table));
        long newest = await ExecuteAsync(session, $@"
INSERT INTO {keep} (Id)
SELECT n.Id
FROM (SELECT TOP ({count}) Id FROM {Quote(table)} WHERE CreatedOn IS NOT NULL ORDER BY CreatedOn DESC, Id DESC) n
WHERE NOT EXISTS (SELECT 1 FROM {keep} d WHERE d.Id = n.Id)", cancellationToken);
        long undated = await ExecuteAsync(session, $@"
INSERT INTO {keep} (Id)
SELECT t.Id
FROM {Quote(table)} t
WHERE t.CreatedOn IS NULL
  AND NOT EXISTS (SELECT 1 FROM {keep} d WHERE d.Id = t.Id)", cancellationToken);
        return newest + undated;
    }

    private static string SurvivesTheDate(CleanupRowFilter filter, string alias)
    {
        string day = filter.Date!.Value.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string nextDay = filter.Date!.Value.Date.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return filter.DateOperator switch
        {
            CleanupDateOperator.Before => $"{alias}.CreatedOn IS NULL OR {alias}.CreatedOn >= '{day}'",
            CleanupDateOperator.After => $"{alias}.CreatedOn IS NULL OR {alias}.CreatedOn < '{nextDay}'",
            _ => $"{alias}.CreatedOn IS NULL OR {alias}.CreatedOn < '{day}' OR {alias}.CreatedOn >= '{nextDay}'",
        };
    }

    private static string IsAmongTheNewest(CleanupRowFilter filter, string alias, string table)
    {
        return $"{alias}.CreatedOn IS NULL OR {alias}.Id IN (SELECT TOP ({filter.KeepNewest!.Value}) n.Id FROM {Quote(table)} n WHERE n.CreatedOn IS NOT NULL ORDER BY n.CreatedOn DESC, n.Id DESC)";
    }

    private static string Survives(CleanupRowFilter filter, string alias, string table)
    {
        var reasons = new List<string>();
        if (filter.HasDate)
        {
            reasons.Add(SurvivesTheDate(filter, alias));
        }

        if (filter.HasKeepNewest)
        {
            reasons.Add(IsAmongTheNewest(filter, alias, table));
        }

        return string.Join(" OR ", reasons);
    }

    public async Task<long> CountDateHeldGiveUpsAsync(ICleanupDbSession session, string table, string column, string parentTable, CleanupRowFilter filter, CancellationToken cancellationToken = default)
    {
        if (!filter.HoldsRowsBack)
        {
            return 0;
        }

        if (!await SetExistsAsync(session, CleanupSetKind.Keep, table, cancellationToken)
            || !await SetExistsAsync(session, CleanupSetKind.Staging, parentTable, cancellationToken))
        {
            return 0;
        }

        string survives = Survives(filter, "c", table);
        string sql = $@"
SELECT COUNT_BIG(DISTINCT c.Id)
FROM {Quote(table)} c
JOIN {Quote(NameOf(CleanupSetKind.Keep, table))} k ON k.Id = c.Id
JOIN {Quote(NameOf(CleanupSetKind.Staging, parentTable))} d ON d.Id = c.{Quote(column)}
WHERE ({survives})";
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(value);
    }

    public async Task<long> CountProtectedGiveUpsAsync(ICleanupDbSession session, string table, string column, string parentTable, IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
        {
            return 0;
        }

        if (!await SetExistsAsync(session, CleanupSetKind.Keep, table, cancellationToken)
            || !await SetExistsAsync(session, CleanupSetKind.Staging, parentTable, cancellationToken))
        {
            return 0;
        }

        string sql = $@"
SELECT COUNT_BIG(DISTINCT c.Id)
FROM {Quote(table)} c
JOIN {Quote(NameOf(CleanupSetKind.Keep, table))} k ON k.Id = c.Id
JOIN {Quote(NameOf(CleanupSetKind.Staging, parentTable))} d ON d.Id = c.{Quote(column)}
WHERE c.Id IN ({IdList(ids)})";
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(value);
    }

    public async Task<IReadOnlyList<string>> SelectSetMembersAsync(ICleanupDbSession session, CleanupSetKind kind, string table, IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default)
    {
        var found = new List<string>();
        if (ids.Count == 0 || !await SetExistsAsync(session, kind, table, cancellationToken))
        {
            return found;
        }

        string sql = $"SELECT s.Id FROM {Quote(NameOf(kind, table))} s WHERE s.Id IN ({IdList(ids)})";
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(reader.GetGuid(0).ToString());
        }

        return found;
    }

    private static string IdList(IReadOnlyCollection<string> ids)
    {
        return string.Join(", ", ids.Select(id => "'" + id.Replace("'", "''") + "'"));
    }

    public async Task<long> SeedOrphansAsync(ICleanupDbSession session, string table, string column, string parentTable, string? filterColumn, string? filterValue, long? maxRows, CancellationToken cancellationToken = default)
    {
        string filter = filterColumn is null || filterValue is null
            ? string.Empty
            : $" AND c.{Quote(filterColumn)} = '{filterValue.Replace("'", "''")}'";
        string head = maxRows is > 0 ? $"TOP ({maxRows.Value}) c.Id" : "DISTINCT c.Id";
        string sql = $@"
INSERT INTO {Quote(NameOf(CleanupSetKind.Pending, table))} (Id)
SELECT {head}
FROM {Quote(table)} c
LEFT JOIN {Quote(parentTable)} p ON p.Id = c.{Quote(column)}
WHERE c.{Quote(column)} IS NOT NULL AND p.Id IS NULL{filter}
  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Staging, table))} d WHERE d.Id = c.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Pending, table))} q WHERE q.Id = c.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Keep, table))} h WHERE h.Id = c.Id)";
        return await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> PushEdgeAsync(ICleanupDbSession session, CleanupPushEdgeRequest request, CancellationToken cancellationToken = default)
    {
        string filter = request.FilterColumn is null || request.FilterValue is null
            ? string.Empty
            : $" AND c.{Quote(request.FilterColumn)} = '{request.FilterValue.Replace("'", "''")}'";
        string childKeep = BuildKeepPredicate(request.Keep, "c");
        if (request.KeptParentIds.Count > 0)
        {
            string stayingIds = string.Join(", ", request.KeptParentIds.Select(id => "'" + id.Replace("'", "''") + "'"));
            childKeep += $" AND (c.{Quote(request.Column)} IS NULL OR c.{Quote(request.Column)} NOT IN ({stayingIds}))";
        }

        string distinct = request.IdIsUnique ? string.Empty : "DISTINCT ";
        string sql = $@"
INSERT INTO {Quote(NameOf(CleanupSetKind.Pending, request.Table))} (Id)
SELECT {distinct}c.Id
FROM {Quote(request.Table)} c
JOIN {Quote(NameOf(CleanupSetKind.Frontier, request.ParentTable))} f ON f.Id = c.{Quote(request.Column)}
WHERE NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Staging, request.Table))} d WHERE d.Id = c.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Pending, request.Table))} q WHERE q.Id = c.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Keep, request.Table))} h WHERE h.Id = c.Id){filter}{childKeep}";
        return await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> SeedSurvivorsOfCoveredParentAsync(ICleanupDbSession session, string table, string column, string parentTable, CancellationToken cancellationToken = default)
    {
        string sql = $@"
INSERT INTO {Quote(NameOf(CleanupSetKind.Keep, table))} (Id)
SELECT DISTINCT c.Id
FROM {Quote(table)} c
WHERE NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Keep, table))} h WHERE h.Id = c.Id)
  AND (c.{Quote(column)} IS NULL
       OR EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Keep, parentTable))} k WHERE k.Id = c.{Quote(column)})
       OR NOT EXISTS (SELECT 1 FROM {Quote(parentTable)} p WHERE p.Id = c.{Quote(column)}))";
        return await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> SeedKeptRowsAsync(ICleanupDbSession session, string table, IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
        {
            return 0;
        }

        var values = ids.Select(id => "'" + id.Replace("'", "''") + "'");
        string sql = $@"
INSERT INTO {Quote(NameOf(CleanupSetKind.KeepPending, table))} (Id)
SELECT DISTINCT t.Id
FROM {Quote(table)} t
WHERE t.Id IN ({string.Join(", ", values)})
  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Keep, table))} d WHERE d.Id = t.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.KeepPending, table))} q WHERE q.Id = t.Id)";
        return await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> PushKeptEdgeAsync(ICleanupDbSession session, string table, string column, string parentTable, string? filterColumn, string? filterValue, CancellationToken cancellationToken = default)
    {
        string filter = filterColumn is null || filterValue is null
            ? string.Empty
            : $" AND c.{Quote(filterColumn)} = '{filterValue.Replace("'", "''")}'";
        string sql = $@"
INSERT INTO {Quote(NameOf(CleanupSetKind.KeepPending, table))} (Id)
SELECT DISTINCT c.Id
FROM {Quote(table)} c
JOIN {Quote(NameOf(CleanupSetKind.KeepFrontier, parentTable))} f ON f.Id = c.{Quote(column)}
WHERE NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Keep, table))} d WHERE d.Id = c.Id)
  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.KeepPending, table))} q WHERE q.Id = c.Id){filter}";
        return await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> ReleaseKeptLinkAsync(ICleanupDbSession session, string table, string column, string parentTable, string? replacement, int batchSize, CancellationToken cancellationToken = default)
    {
        string value = replacement is not null ? "'" + replacement.Replace("'", "''") + "'" : "NULL";
        string guard = replacement is not null ? $"{Environment.NewLine}WHERE c.{Quote(column)} <> {value}" : string.Empty;
        string sql = $@"
UPDATE TOP ({batchSize}) c SET c.{Quote(column)} = {value}
FROM {Quote(table)} c
JOIN {Quote(NameOf(CleanupSetKind.Keep, table))} k ON k.Id = c.Id
JOIN {Quote(NameOf(CleanupSetKind.Staging, parentTable))} d ON d.Id = c.{Quote(column)}{guard}";
        return await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> CountKeptLinksToReleaseAsync(ICleanupDbSession session, string table, string column, string parentTable, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string sql = $@"
SELECT COUNT_BIG(*)
FROM {Quote(table)} c
JOIN {Quote(NameOf(CleanupSetKind.Keep, table))} k ON k.Id = c.Id
JOIN {Quote(NameOf(CleanupSetKind.Staging, parentTable))} d ON d.Id = c.{Quote(column)}";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(value);
    }

    public async Task<long> GiveUpKeptRowsAsync(ICleanupDbSession session, string table, string column, string parentTable, CancellationToken cancellationToken = default)
    {
        string join = $@"
FROM {Quote(table)} c
JOIN {Quote(NameOf(CleanupSetKind.Keep, table))} k ON k.Id = c.Id
JOIN {Quote(NameOf(CleanupSetKind.Staging, parentTable))} d ON d.Id = c.{Quote(column)}";
        long given = await ExecuteAsync(session, $@"
INSERT INTO {Quote(NameOf(CleanupSetKind.Staging, table))} (Id)
SELECT DISTINCT c.Id{join}
WHERE NOT EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Staging, table))} s WHERE s.Id = c.Id)", cancellationToken);
        if (given == 0)
        {
            return 0;
        }

        await ExecuteAsync(session, $@"
DELETE k
FROM {Quote(NameOf(CleanupSetKind.Keep, table))} k
JOIN {Quote(NameOf(CleanupSetKind.Staging, table))} s ON s.Id = k.Id", cancellationToken);
        return given;
    }

    public async Task<long> SeedOwnedHoldersAsync(ICleanupDbSession session, string setName, string holderTable, string holderColumn, string sourceSetName, CancellationToken cancellationToken = default)
    {
        string sql = $@"
INSERT INTO {Quote(setName)} (Id)
SELECT DISTINCT p.{Quote(holderColumn)}
FROM {Quote(holderTable)} p
JOIN {Quote(sourceSetName)} d ON d.Id = p.Id
WHERE p.{Quote(holderColumn)} IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM {Quote(setName)} s WHERE s.Id = p.{Quote(holderColumn)})";
        return await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> DeleteRowsHoldingParentAsync(ICleanupDbSession session, string childTable, string childColumn, string parentTable, bool excludeKeepSet, CancellationToken cancellationToken = default)
    {
        string keepFilter = excludeKeepSet
            ? " AND NOT EXISTS (SELECT 1 FROM " + Quote(NameOf(CleanupSetKind.Keep, childTable)) + " h WHERE h.Id = c.Id)"
            : string.Empty;
        string sql = "DELETE c FROM " + Quote(childTable) + " c JOIN " + Quote(NameOf(CleanupSetKind.Staging, parentTable)) + " d ON d.Id = c." + Quote(childColumn)
            + " WHERE 1 = 1" + keepFilter;
        return await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> PromoteAsync(ICleanupDbSession session, string table, CleanupSetKind from, CleanupSetKind to, CleanupSetKind source, CancellationToken cancellationToken = default)
    {
        string frontier = Quote(NameOf(to, table));
        string pending = Quote(NameOf(source, table));
        string main = Quote(NameOf(from, table));
        string move = $@"
TRUNCATE TABLE {frontier};
INSERT INTO {frontier} (Id)
SELECT DISTINCT q.Id
FROM {pending} q
WHERE NOT EXISTS (SELECT 1 FROM {main} d WHERE d.Id = q.Id);
TRUNCATE TABLE {pending};";
        await ExecuteAsync(session, move, cancellationToken);
        return await ExecuteAsync(session, $"INSERT INTO {main} (Id) SELECT Id FROM {frontier}", cancellationToken);
    }

    public async Task ReleaseSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default)
    {
        string prefix = PrefixOf(kind);
        string sql = $@"
DECLARE @sql nvarchar(max) = N'';
SELECT @sql = @sql + N'DROP TABLE ' + QUOTENAME(t.name) + N';'
FROM sys.tables t
WHERE SCHEMA_NAME(t.schema_id) = 'dbo' AND t.name LIKE '{prefix}%';
IF @sql <> N'' EXEC sp_executesql @sql;";
        await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<string> ReleaseAllSetsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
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
                await ExecuteAsync(session, "DROP TABLE " + Quote(name), cancellationToken);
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

    public async Task<IReadOnlyCollection<string>> ReadNonEmptySetsAsync(ICleanupDbSession session, CleanupSetKind kind, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string prefix = PrefixOf(kind);
        string sql = $@"
DECLARE @sql nvarchar(max) = N'';
SELECT @sql = @sql + N'SELECT held = ''' + REPLACE(t.name, '''', '''''') + N''' WHERE EXISTS (SELECT 1 FROM ' + QUOTENAME(t.name) + N') UNION ALL '
FROM sys.tables t
WHERE SCHEMA_NAME(t.schema_id) = 'dbo' AND t.name LIKE '{prefix}%';
IF @sql <> N''
BEGIN
    SET @sql = LEFT(@sql, LEN(@sql) - 10);
    EXEC sp_executesql @sql;
END";
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            held.Add(reader.GetString(0));
        }

        return held;
    }

    public async Task<IReadOnlyList<string>> ReadSetTablesAsync(ICleanupDbSession session, CleanupSetKind kind, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string prefix = PrefixOf(kind);
        var found = new List<string>();
        string sql = $@"
SELECT SUBSTRING(t.name, {prefix.Length + 1}, 128)
FROM sys.tables t
WHERE SCHEMA_NAME(t.schema_id) = 'dbo' AND t.name LIKE '{prefix}%'";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(reader.GetString(0));
        }

        return found;
    }

    private static string BuildKeepPredicate(CleanupKeepScope keep, string alias = "t")
    {
        string structural = keep.AllowedAdminUnitTypes is null || keep.AllowedAdminUnitTypes.Count == 0
            ? string.Empty
            : $" AND {alias}.SysAdminUnitTypeValue IN ({string.Join(", ", keep.AllowedAdminUnitTypes)})";
        if (keep.ProtectedIds.Count == 0)
        {
            return structural;
        }

        var values = keep.ProtectedIds.Select(id => "'" + id.Replace("'", "''") + "'");
        return structural + " AND " + alias + ".Id NOT IN (" + string.Join(", ", values) + ")";
    }

    private static string NameOf(CleanupSetKind kind, string table)
    {
        return PrefixOf(kind) + table;
    }

    private static string PrefixOf(CleanupSetKind kind)
    {
        return kind switch
        {
            CleanupSetKind.Staging => StagingPrefix,
            CleanupSetKind.Pending => PendingPrefix,
            CleanupSetKind.Frontier => FrontierPrefix,
            CleanupSetKind.Keep => KeepPrefix,
            CleanupSetKind.KeepFrontier => KeepFrontierPrefix,
            CleanupSetKind.KeepPending => KeepPendingPrefix,
            CleanupSetKind.ReverseStaging => ReverseStagingPrefix,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "This kind of working set has no table prefix.")
        };
    }

    private static async Task<long> ExecuteAsync(ICleanupDbSession session, string sql, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string Quote(string identifier)
    {
        return "[" + identifier.Replace("]", "]]") + "]";
    }
}
