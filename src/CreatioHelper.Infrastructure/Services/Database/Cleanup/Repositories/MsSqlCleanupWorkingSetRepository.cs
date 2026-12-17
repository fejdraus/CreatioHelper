using System.Globalization;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

public sealed class MsSqlCleanupWorkingSetRepository : ICleanupWorkingSetRepository
{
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

    private static async Task<bool> SetExistsAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand("SELECT OBJECT_ID(@name)", connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@name", NameOf(kind, table));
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

    public async Task<long> SeedKeptRowsByDateAsync(ICleanupDbSession session, string table, CleanupRowFilter filter, CleanupSetKind into, IReadOnlyList<string> except, CancellationToken cancellationToken = default)
    {
        return filter.HasDate
            ? await SeedHeldRowsAsync(session, table, $"{Quote(table)} t WHERE ({SurvivesTheDate(filter, "t")})", into, except, cancellationToken)
            : 0;
    }

    public async Task<long> SeedKeptNewestRowsAsync(ICleanupDbSession session, string table, long count, CleanupSetKind into, IReadOnlyList<string> except, CancellationToken cancellationToken = default)
    {
        if (count <= 0)
        {
            return 0;
        }

        long newest = await SeedHeldRowsAsync(session, table, $"(SELECT TOP ({count}) Id FROM {Quote(table)} WHERE CreatedOn IS NOT NULL ORDER BY CreatedOn DESC, Id DESC) t WHERE 1 = 1", into, except, cancellationToken);
        return newest + await SeedHeldRowsAsync(session, table, $"{Quote(table)} t WHERE t.CreatedOn IS NULL", into, except, cancellationToken);
    }

    private static async Task<long> SeedHeldRowsAsync(ICleanupDbSession session, string table, string rows, CleanupSetKind into, IReadOnlyList<string> except, CancellationToken cancellationToken)
    {
        string left = except.Count == 0 ? string.Empty : $"{Environment.NewLine}  AND NOT {MsSqlCleanupStaySql.IdIsIn(except, "t")}";
        return await ExecuteAsync(session, $@"
INSERT INTO {Quote(NameOf(into, table))} (Id)
SELECT DISTINCT t.Id
FROM {rows}
  AND t.Id IS NOT NULL{NotTakenYet(table, into, "t")}{left}", cancellationToken);
    }

    internal static string SurvivesTheDate(CleanupRowFilter filter, string alias)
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

    internal static string Survives(CleanupRowFilter filter, string alias, string table)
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

    internal static string SurvivesWithoutAnId(CleanupRowFilter filter, string alias, string table)
    {
        string newest = $"{alias}.CreatedOn IS NULL OR {alias}.CreatedOn >= (SELECT MIN(n.CreatedOn) FROM (SELECT TOP ({filter.KeepNewest ?? 0}) n.CreatedOn FROM {Quote(table)} n WHERE n.CreatedOn IS NOT NULL ORDER BY n.CreatedOn DESC, n.Id DESC) n)";
        return string.Join(" OR ", new[] { filter.HasDate ? SurvivesTheDate(filter, alias) : null, filter.HasKeepNewest ? newest : null }.OfType<string>());
    }

    public async Task<long> SeedKeptRowsAsync(ICleanupDbSession session, string table, IReadOnlyCollection<string> ids, CleanupSetKind into, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
        {
            return 0;
        }

        var values = ids.Select(id => "'" + id.Replace("'", "''") + "'");
        string sql = $@"
INSERT INTO {Quote(NameOf(into, table))} (Id)
SELECT DISTINCT t.Id
FROM {Quote(table)} t
WHERE t.Id IN ({string.Join(", ", values)}){NotTakenYet(table, into, "t")}";
        return await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> PushKeptEdgeAsync(ICleanupDbSession session, string table, string column, string parentTable, string? filterColumn, string? filterValue, CleanupSetKind into, CancellationToken cancellationToken = default)
    {
        string filter = filterColumn is null || filterValue is null
            ? string.Empty
            : $" AND c.{Quote(filterColumn)} = '{filterValue.Replace("'", "''")}'";
        string sql = $@"
INSERT INTO {Quote(NameOf(into, table))} (Id)
SELECT DISTINCT c.Id
FROM {Quote(table)} c
JOIN {Quote(NameOf(CleanupSetKind.KeepFrontier, parentTable))} f ON f.Id = c.{Quote(column)}
WHERE c.Id IS NOT NULL{NotTakenYet(table, into, "c")}{filter}";
        return await ExecuteAsync(session, sql, cancellationToken);
    }

    public async Task<long> SeedNamedRecordsAsync(ICleanupDbSession session, CleanupStayRules? marked, CleanupDataLink link, CancellationToken cancellationToken = default)
    {
        string filter = link.FilterColumn is null || link.FilterValue is null
            ? string.Empty
            : $" AND c.{Quote(link.FilterColumn)} = '{link.FilterValue.Replace("'", "''")}'";
        return await ExecuteAsync(session, $@"
INSERT INTO {Quote(NameOf(CleanupSetKind.KeepWithoutData, link.ParentTable))} (Id)
SELECT DISTINCT p.Id
FROM {Quote(link.Table)} c
JOIN {Quote(link.ParentTable)} p ON p.Id = c.{Quote(link.Column)}
WHERE {(marked is null ? "1 = 1" : MsSqlCleanupStaySql.Marked(marked, "c"))}{filter}{NotTakenYet(link.ParentTable, CleanupSetKind.KeepWithoutData, "p")}", cancellationToken);
    }

    private static string NotTakenYet(string table, CleanupSetKind into, string alias)
    {
        return string.Concat(new[] { CleanupSetKind.Keep, into }.Distinct()
            .Select(kind => $"{Environment.NewLine}  AND NOT EXISTS (SELECT 1 FROM {Quote(NameOf(kind, table))} q WHERE q.Id = {alias}.Id)"));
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
        string sql = $@"
DECLARE @sql nvarchar(max) = N'';
SELECT @sql = @sql + N'DROP TABLE ' + QUOTENAME(t.name) + N';'
FROM sys.tables t
WHERE SCHEMA_NAME(t.schema_id) = 'dbo' AND {MsSqlCleanupWorkingTables.StartsWith("t.name", PrefixOf(kind))};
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
  AND {MsSqlCleanupWorkingTables.IsOneOfThem("t.name")}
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

        string note = $"working sets released: {released} table(s) holding {rows:N0} row(s) are gone, the journal is kept";
        if (failures.Count > 0)
        {
            note += $". {failures.Count} could not be released and are still in the database: " + string.Join("; ", failures.Take(3));
        }

        return note;
    }

    public async Task<IReadOnlyCollection<string>> ReadNonEmptySetsAsync(ICleanupDbSession session, CleanupSetKind kind, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string sql = $@"
DECLARE @sql nvarchar(max) = N'';
SELECT @sql = @sql + N'SELECT held = ''' + REPLACE(t.name, '''', '''''') + N''' WHERE EXISTS (SELECT 1 FROM ' + QUOTENAME(t.name) + N') UNION ALL '
FROM sys.tables t
WHERE SCHEMA_NAME(t.schema_id) = 'dbo' AND {MsSqlCleanupWorkingTables.StartsWith("t.name", PrefixOf(kind))};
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

    public async Task DropSetAsync(ICleanupDbSession session, CleanupSetKind kind, string table, CancellationToken cancellationToken = default)
    {
        await ExecuteAsync(session, $"DROP TABLE IF EXISTS {Quote(NameOf(kind, table))}", cancellationToken);
    }

    public async Task<bool> AnyRowIsMarkedAsync(ICleanupDbSession session, CleanupStayRules rules, CancellationToken cancellationToken = default)
    {
        return await CountAsync(session, $@"
DECLARE @one bigint = 1;
SELECT COUNT_BIG(*)
FROM (SELECT TOP (@one) 1 AS Found FROM {Quote(rules.Table)} c WHERE {MsSqlCleanupStaySql.RowDataGoes(rules, "c")}) x
OPTION (OPTIMIZE FOR (@one = {long.MaxValue}));", cancellationToken) > 0;
    }

    public async Task<long> FillStaySetAsync(ICleanupDbSession session, CleanupStayRules rules, CleanupStayLink? searchFrom, CancellationToken cancellationToken = default)
    {
        string set = Quote(NameOf(CleanupSetKind.Stay, rules.Table));
        string goes = MsSqlCleanupStaySql.RowGoes(rules, "c");
        string dropsData = MsSqlCleanupStaySql.HoldsRowsWithoutData(rules)
            ? $"CASE WHEN {MsSqlCleanupStaySql.RowDropsItsData(rules, "c")} THEN 1 ELSE 0 END"
            : "0";
        string staying = rules.IdIsUnique
            ? string.Join($"{Environment.NewLine}UNION ALL", PlacesToLook(rules, searchFrom).Select(place => $@"
SELECT c.Id, {dropsData}
FROM {Quote(rules.Table)} c
WHERE c.Id IS NOT NULL{place} AND NOT {goes}"))
            : $@"
SELECT x.Id, MAX(x.DropsData)
FROM (SELECT c.Id, {dropsData} AS DropsData, CASE WHEN {goes} THEN 1 ELSE 0 END AS Goes FROM {Quote(rules.Table)} c WHERE c.Id IS NOT NULL) x
GROUP BY x.Id
HAVING MAX(x.Goes) = 0";
        await ExecuteAsync(session, $@"
DROP TABLE IF EXISTS {set};
CREATE TABLE {set} (Id uniqueidentifier NOT NULL PRIMARY KEY CLUSTERED, DropsData bit NOT NULL);", cancellationToken);
        return await ExecuteAsync(session, $"INSERT INTO {set} WITH (TABLOCK) (Id, DropsData){staying}", cancellationToken);
    }

    private static IReadOnlyList<string> PlacesToLook(CleanupStayRules rules, CleanupStayLink? searchFrom)
    {
        if (searchFrom is null)
        {
            return [string.Empty];
        }

        string link = "c." + Quote(searchFrom.Column);
        var parents = new List<string>();
        if (searchFrom.Parent.Kind == CleanupStayKind.BySet)
        {
            parents.Add($"SELECT Id FROM {Quote(NameOf(CleanupSetKind.Stay, searchFrom.Parent.Table))}");
        }

        var held = new List<string>();
        if (rules.HasKeepSet)
        {
            held.Add($"SELECT Id FROM {Quote(NameOf(CleanupSetKind.Keep, rules.Table))}");
        }

        if (rules.HasWithoutDataSet)
        {
            held.Add($"SELECT Id FROM {Quote(NameOf(CleanupSetKind.KeepWithoutData, rules.Table))}");
        }

        if (rules.ProtectedIds.Count + rules.DropDataIds.Count > 0)
        {
            held.Add(ListOf([.. rules.ProtectedIds, .. rules.DropDataIds]));
        }

        var places = new List<string> { $" AND {link} IS NULL" };
        string elsewhere = $" AND {link} IS NOT NULL";
        if (parents.Count > 0)
        {
            string staying = string.Join(" UNION ALL ", parents);
            places.Add($" AND {link} IN ({staying})");
            elsewhere += $" AND NOT EXISTS (SELECT 1 FROM ({staying}) y WHERE y.Id = {link})";
        }

        if (held.Count > 0)
        {
            places.Add($" AND c.Id IN ({string.Join(" UNION ALL ", held)}){elsewhere}");
        }

        return places;
    }

    private static string ListOf(IReadOnlyCollection<string> ids)
    {
        return $"SELECT CONVERT(uniqueidentifier, v.Id) AS Id FROM (VALUES {string.Join(", ", ids.Select(id => $"('{id.Replace("'", "''")}')"))}) v(Id)";
    }

    public async Task<bool> StayingRowHangsOnAGoingOneAsync(ICleanupDbSession session, CleanupTableStay stay, string hierarchyColumn, CancellationToken cancellationToken = default)
    {
        return await CountAsync(session, $@"
SELECT COUNT_BIG(*)
FROM (SELECT TOP (1) 1 AS Found
      FROM {Quote(stay.Table)} c
      JOIN {Quote(stay.Table)} p ON p.Id = c.{Quote(hierarchyColumn)}
      WHERE {MsSqlCleanupStaySql.RowStays(stay, "c")} AND {MsSqlCleanupStaySql.RowGoes(stay, "p")}) x", cancellationToken) > 0;
    }

    public async Task<(long Changed, long Above)> KeepRowsAboveStayingOnesAsync(ICleanupDbSession session, CleanupStayRules rules, string hierarchyColumn, CancellationToken cancellationToken = default)
    {
        string set = Quote(NameOf(CleanupSetKind.Stay, rules.Table));
        string table = Quote(rules.Table);
        string parent = "c." + Quote(hierarchyColumn);
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand($@"
DROP TABLE IF EXISTS #above;
CREATE TABLE #above (Id uniqueidentifier NOT NULL PRIMARY KEY);
DECLARE @added bigint = 1, @changed bigint = 0;
INSERT INTO #above (Id)
SELECT DISTINCT {parent}
FROM {table} c
JOIN {set} s ON s.Id = c.Id
WHERE {parent} IS NOT NULL AND NOT {IsAboveStayingOnes(rules, "s")}
  AND NOT EXISTS (SELECT 1 FROM {set} x WHERE x.Id = {parent} AND NOT {IsAboveStayingOnes(rules, "x")});
WHILE @added > 0
BEGIN
    INSERT INTO #above (Id)
    SELECT DISTINCT {parent}
    FROM {table} c
    JOIN #above a ON a.Id = c.Id
    WHERE {parent} IS NOT NULL
      AND NOT EXISTS (SELECT 1 FROM #above x WHERE x.Id = {parent})
      AND NOT EXISTS (SELECT 1 FROM {set} x WHERE x.Id = {parent} AND NOT {IsAboveStayingOnes(rules, "x")});
    SET @added = @@ROWCOUNT;
END;
DELETE s FROM {set} s WHERE {IsAboveStayingOnes(rules, "s")} AND NOT EXISTS (SELECT 1 FROM #above a WHERE a.Id = s.Id);
SET @changed = @@ROWCOUNT;
INSERT INTO {set} (Id, DropsData)
SELECT p.Id, 1 FROM {table} p JOIN #above a ON a.Id = p.Id
WHERE NOT EXISTS (SELECT 1 FROM {set} s WHERE s.Id = p.Id);
SET @changed += @@ROWCOUNT;
SELECT @changed, (SELECT COUNT_BIG(*) FROM {set} s WHERE {IsAboveStayingOnes(rules, "s")});
DROP TABLE #above;", connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static string IsAboveStayingOnes(CleanupStayRules rules, string alias)
    {
        return $"({alias}.DropsData = 1 AND NOT {MsSqlCleanupStaySql.ListedWithoutData(rules, alias)})";
    }

    public async Task<long> NarrowStaySetAsync(ICleanupDbSession session, CleanupStayRules rules, bool holdsRowsAbove, CancellationToken cancellationToken = default)
    {
        string join = $@"
FROM {Quote(NameOf(CleanupSetKind.Stay, rules.Table))} s
JOIN {Quote(rules.Table)} c ON c.Id = s.Id";
        long changed = MsSqlCleanupStaySql.HoldsRowsWithoutData(rules)
            ? await ExecuteAsync(session, $"UPDATE s SET DropsData = 1{join}{Environment.NewLine}WHERE s.DropsData = 0 AND {MsSqlCleanupStaySql.RowDropsItsData(rules, "c")}", cancellationToken)
            : 0;
        return changed + await ExecuteAsync(session, $"DELETE s{join}{Environment.NewLine}WHERE {MsSqlCleanupStaySql.RowGoes(rules, "c")}{(holdsRowsAbove ? $" AND NOT {IsAboveStayingOnes(rules, "s")}" : string.Empty)}", cancellationToken);
    }

    public async Task<long> CountStayingRowsAsync(ICleanupDbSession session, CleanupTableStay stay, CancellationToken cancellationToken = default)
    {
        return await CountAsync(session, $"SELECT COUNT_BIG(*) FROM {Quote(stay.Table)} c WHERE NOT ({MsSqlCleanupStaySql.RowGoes(stay, "c")})", cancellationToken);
    }

    public async Task<bool> RecordGoesAsync(ICleanupDbSession session, CleanupTableStay stay, string id, CancellationToken cancellationToken = default)
    {
        return await CountAsync(session, $"SELECT COUNT_BIG(*) FROM {Quote(stay.Table)} c WHERE {MsSqlCleanupStaySql.IdIsIn([id], "c")} AND {MsSqlCleanupStaySql.RowGoes(stay, "c")}", cancellationToken) > 0;
    }

    public async Task<CleanupLimitBorder> ReadSharedLimitBorderAsync(ICleanupDbSession session, CleanupStayRules unlimited, CleanupStayRules withoutTheShare, bool listed, long maxRows, bool orderedByDate, CancellationToken cancellationToken = default)
    {
        string staying = listed ? $"{Environment.NewLine}      AND EXISTS (SELECT 1 FROM {Quote(NameOf(CleanupSetKind.Stay, unlimited.Table))} s WHERE s.Id = c.Id)" : string.Empty;
        return await ReadBorderAsync(session, unlimited.Table, $@"{MsSqlCleanupStaySql.RowGoes(unlimited, "c")}
      AND NOT {MsSqlCleanupStaySql.RowGoes(withoutTheShare, "c")}{staying}", maxRows, orderedByDate, cancellationToken);
    }

    private static async Task<CleanupLimitBorder> ReadBorderAsync(ICleanupDbSession session, string table, string condition, long maxRows, bool orderedByDate, CancellationToken cancellationToken)
    {
        string created = orderedByDate ? "MIN(c.CreatedOn)" : "CONVERT(datetime2(7), NULL)";
        string order = orderedByDate ? created + ", c.Id" : "c.Id";
        string sql = $@"
SELECT TOP (1) x.Id, CONVERT(nvarchar(40), CONVERT(datetime2(7), x.CreatedOn), 126), COUNT_BIG(*) OVER ()
FROM (
    SELECT TOP ({maxRows}) c.Id, {created} AS CreatedOn
    FROM {Quote(table)} c
    WHERE c.Id IS NOT NULL AND {condition}
    GROUP BY c.Id
    ORDER BY {order}) x
ORDER BY x.CreatedOn DESC, x.Id DESC";
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new CleanupLimitBorder(0, null);
        }

        return new CleanupLimitBorder(
            reader.GetInt64(2),
            new CleanupStayBorder(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1), orderedByDate));
    }

    public async Task<CleanupSetSize> MeasureStaySetsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        string sql = $@"
SELECT COUNT(DISTINCT t.object_id), ISNULL(SUM(CASE WHEN p.index_id IN (0, 1) THEN p.row_count END), 0), ISNULL(SUM(p.reserved_page_count), 0) * 8 / 1024.0
FROM sys.dm_db_partition_stats p
JOIN sys.tables t ON t.object_id = p.object_id
WHERE SCHEMA_NAME(t.schema_id) = 'dbo' AND {MsSqlCleanupWorkingTables.StartsWith("t.name", MsSqlCleanupWorkingTables.Stay)}";
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new CleanupSetSize(reader.GetInt32(0), reader.GetInt64(1), Convert.ToDouble(reader.GetValue(2)));
    }

    public async Task<IReadOnlyList<CleanupStaySetSize>> ReadStaySetSizesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        string sql = $@"
SELECT SUBSTRING(t.name, {MsSqlCleanupWorkingTables.Stay.Length + 1}, 128), SUM(CASE WHEN p.index_id IN (0, 1) THEN p.row_count ELSE 0 END), SUM(p.reserved_page_count) * 8 / 1024.0
FROM sys.dm_db_partition_stats p
JOIN sys.tables t ON t.object_id = p.object_id
WHERE SCHEMA_NAME(t.schema_id) = 'dbo' AND {MsSqlCleanupWorkingTables.StartsWith("t.name", MsSqlCleanupWorkingTables.Stay)}
GROUP BY t.name";
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var found = new List<CleanupStaySetSize>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new CleanupStaySetSize(reader.GetString(0), reader.GetInt64(1), Convert.ToDouble(reader.GetValue(2))));
        }

        return found;
    }

    private static async Task<long> CountAsync(ICleanupDbSession session, string sql, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static string NameOf(CleanupSetKind kind, string table)
    {
        return PrefixOf(kind) + table;
    }

    private static string PrefixOf(CleanupSetKind kind)
    {
        return kind switch
        {
            CleanupSetKind.Keep => MsSqlCleanupWorkingTables.Keep,
            CleanupSetKind.KeepFrontier => MsSqlCleanupWorkingTables.KeepFrontier,
            CleanupSetKind.KeepPending => MsSqlCleanupWorkingTables.KeepPending,
            CleanupSetKind.KeepWithoutData => MsSqlCleanupWorkingTables.KeepWithoutData,
            CleanupSetKind.Stay => MsSqlCleanupWorkingTables.Stay,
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
