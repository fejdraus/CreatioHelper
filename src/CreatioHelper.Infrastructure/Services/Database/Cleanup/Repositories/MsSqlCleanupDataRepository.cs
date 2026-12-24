using System.Data;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

public sealed class MsSqlCleanupDataRepository : ICleanupDataRepository
{
    private const string AccountTable = "Account";
    private const string OwnCompanyAccountTypeId = "57412FAD-53E6-DF11-971B-001D60E938C6";
    private const string SingleThread = " OPTION (MAXDOP 1)";

    public async Task<Guid?> ReadSupervisorContactAsync(ICleanupDbSession session, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = "SELECT TOP 1 ContactId FROM SysAdminUnit WHERE Name = 'Supervisor' AND ContactId IS NOT NULL";
        var value = await ScalarAsync(connection, sql, cancellationToken);
        return value is Guid id ? id : null;
    }

    public async Task<Guid?> ReadSupervisorUnitAsync(ICleanupDbSession session, CancellationToken cancellationToken)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = "SELECT TOP 1 Id FROM SysAdminUnit WHERE Name = 'Supervisor'";
        var value = await ScalarAsync(connection, sql, cancellationToken);
        return value is Guid id ? id : null;
    }

    public async Task<Guid?> ReadOwnCompanyAccountAsync(ICleanupDbSession session, IReadOnlyCollection<string> keptAccountIds, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        if (keptAccountIds.Count == 0)
        {
            return null;
        }

        string values = string.Join(", ", keptAccountIds.Select(id => "'" + id.Replace("'", "''") + "'"));
        string sql = $@"
SELECT TOP 1 a.Id
FROM {Quote(AccountTable)} a
WHERE a.Id IN ({values})
ORDER BY CASE WHEN a.TypeId = '{OwnCompanyAccountTypeId}' THEN 0 ELSE 1 END, a.Id";
        return await ScalarAsync(connection, sql, cancellationToken) is Guid found ? found : null;
    }

    public async Task<long> CountOrphansAsync(ICleanupDbSession session, IReadOnlyList<CleanupOrphanProbe> probes, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        if (probes.Count == 0)
        {
            return 0;
        }

        string sql = "SELECT " + string.Join(" + ", probes.Select(OrphanProbeSql));
        try
        {
            return Convert.ToInt64(await ScalarAsync(connection, sql, cancellationToken));
        }
        catch (SqlException)
        {
            long total = 0;
            foreach (var probe in probes)
            {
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

    private static string OrphanProbeSql(CleanupOrphanProbe probe)
    {
        string filter = probe.FilterColumn is null || probe.FilterValue is null
            ? string.Empty
            : $" AND c.{Quote(probe.FilterColumn)} = '{probe.FilterValue.Replace("'", "''")}'";
        return $"(SELECT COUNT_BIG(*) FROM {Quote(probe.Child)} c WHERE c.{Quote(probe.ChildColumn)} IS NOT NULL"
            + filter
            + $" AND NOT EXISTS (SELECT 1 FROM {Quote(probe.Parent)} p WHERE p.{Quote(probe.ParentColumn)} = c.{Quote(probe.ChildColumn)}))";
    }

    public async Task<long> CountRowsAsync(ICleanupDbSession session, string table, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        return Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT_BIG(*) FROM {Quote(table)}", cancellationToken));
    }

    public async Task<long> CountTotalRowsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
SELECT ISNULL(SUM(p.rows), 0)
FROM sys.tables t
JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
WHERE SCHEMA_NAME(t.schema_id) = 'dbo' AND t.name NOT LIKE '[_]ch[_]%'";
        return Convert.ToInt64(await ScalarAsync(connection, sql, cancellationToken));
    }

    public async Task<long> CountMeasuredRowsAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
SELECT ISNULL(SUM(p.row_count), 0)
FROM sys.dm_db_partition_stats p
JOIN sys.tables t ON t.object_id = p.object_id
WHERE p.index_id IN (0, 1) AND t.name NOT LIKE '[_]ch[_]%'";
        return Convert.ToInt64(await ScalarAsync(connection, sql, cancellationToken));
    }

    public async Task<long> CountProcessStateRowsAsync(ICleanupDbSession session, IReadOnlyCollection<string> tables, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        if (tables.Count == 0)
        {
            return 0;
        }

        long total = 0;
        foreach (string table in tables)
        {
            try
            {
                total += Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT_BIG(*) FROM {Quote(table)}", cancellationToken));
            }
            catch (SqlException)
            {
                continue;
            }
        }

        return total;
    }

    public async Task<CleanupTableRows> CountTableRowsAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, CleanupTableStay stay, CancellationToken cancellationToken = default)
    {
        string sql = stay.Kind switch
        {
            CleanupStayKind.EverythingStays => $"SELECT COUNT_BIG(*), CONVERT(bigint, 0) FROM {Quote(stay.Table)}",
            CleanupStayKind.NothingStays => $"SELECT COUNT_BIG(*), COUNT_BIG(*) FROM {Quote(stay.Table)}",
            CleanupStayKind.BySet => $@"
DECLARE @rows bigint, @staying bigint;
IF {MsSqlCleanupSchemaRepository.IdIsUnique($"OBJECT_ID(N'{Quote(stay.Table).Replace("'", "''")}')")}
BEGIN
    SELECT @rows = COUNT_BIG(*) FROM {Quote(stay.Table)};
    SELECT @staying = COUNT_BIG(*) FROM {Quote(stay.Table)} t JOIN {Quote(MsSqlCleanupWorkingTables.Stay + stay.Table)} s ON s.Id = t.Id;
    SELECT @staying += COUNT_BIG(*) FROM {Quote(stay.Table)} t WHERE t.Id IS NULL AND {MsSqlCleanupStaySql.RowStays(stay, "t")};
    SELECT @rows, @rows - @staying;
END
ELSE
BEGIN
    {EveryRowAsked(stay)};
END",
            _ => EveryRowAsked(stay)
        };
        await using var command = CommandFor(session, transaction, sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new CleanupTableRows(reader.GetInt64(0), reader.GetInt64(1));
    }

    private static string EveryRowAsked(CleanupTableStay stay)
    {
        return $@"SELECT COUNT_BIG(*), ISNULL(SUM(x.Goes), 0)
FROM (SELECT CASE WHEN {MsSqlCleanupStaySql.RowGoes(stay, "t")} THEN CONVERT(bigint, 1) ELSE 0 END AS Goes FROM {Quote(stay.Table)} t) x";
    }

    public async Task<long> DeleteGoingRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, string? selfReferenceColumn, int batchSize, CancellationToken cancellationToken = default)
    {
        return await ChangeRowsAsync(session, transaction, $@"
DELETE TOP ({batchSize}) t
FROM {Quote(stay.Table)} t
WHERE {MsSqlCleanupStaySql.RowGoes(stay, "t")}{IsLeaf(stay.Table, selfReferenceColumn)}{SingleThread}", cancellationToken);
    }

    public async Task<CleanupWalkedRange> DeleteNextGoingRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CleanupIdWalk walk, CleanupIdBorder? after, CancellationToken cancellationToken = default)
    {
        string range = after is null ? "t.Id IS NOT NULL" : "t.Id > @after";
        CleanupIdBorder? upTo = null;
        await using (var finding = CommandFor(session, transaction, $@"
SELECT MAX(x.Id), COUNT_BIG(*)
FROM (SELECT TOP ({walk.BatchSize}) WITH TIES t.Id
      FROM {Quote(stay.Table)} t WITH (INDEX({Quote(walk.Index)}))
      WHERE {range} AND {MsSqlCleanupStaySql.RowGoes(stay, "t")}{IsLeaf(stay.Table, walk.SelfReferenceColumn)}
      ORDER BY t.Id) x{SingleThread}"))
        {
            AddBorder(finding, "@after", after);
            await using var reader = await finding.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            long found = reader.GetInt64(1);
            if (found == 0)
            {
                return new CleanupWalkedRange(0, null);
            }

            if (found >= walk.BatchSize)
            {
                upTo = new CleanupIdBorder(reader.GetValue(0), reader.GetDataTypeName(0));
                range += " AND t.Id <= @upTo";
            }
        }

        return new CleanupWalkedRange(await DeleteRangeAsync(session, transaction, stay, walk, string.Empty, range, after, upTo, cancellationToken), upTo);
    }

    public async Task<long> DeleteGoingRowsWithoutIdAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CleanupIdWalk walk, CancellationToken cancellationToken = default)
    {
        return await DeleteRangeAsync(session, transaction, stay, walk, $"TOP ({walk.BatchSize}) ", "t.Id IS NULL", null, null, cancellationToken);
    }

    private static async Task<long> DeleteRangeAsync(
        ICleanupDbSession session,
        ICleanupDbTransaction transaction,
        CleanupTableStay stay,
        CleanupIdWalk walk,
        string top,
        string range,
        CleanupIdBorder? after,
        CleanupIdBorder? upTo,
        CancellationToken cancellationToken)
    {
        string going = $@"
FROM {Quote(stay.Table)} t WITH (INDEX({Quote(walk.Index)}))
WHERE {range} AND {MsSqlCleanupStaySql.RowGoes(stay, "t")}";
        string deleting = $"DELETE {top}t{going}{IsLeaf(stay.Table, walk.SelfReferenceColumn)}{SingleThread}";
        if (!walk.TriggerDeletes)
        {
            return await ChangeRowsAsync(session, transaction, deleting, cancellationToken, ("@after", after), ("@upTo", upTo));
        }

        await using var counting = CommandFor(session, transaction, $"SELECT COUNT_BIG(*){going}{SingleThread}");
        AddBorder(counting, "@after", after);
        AddBorder(counting, "@upTo", upTo);
        long before = Convert.ToInt64(await counting.ExecuteScalarAsync(cancellationToken));
        await ChangeRowsAsync(session, transaction, deleting, cancellationToken, ("@after", after), ("@upTo", upTo));
        return before - Convert.ToInt64(await counting.ExecuteScalarAsync(cancellationToken));
    }

    private static void AddBorder(SqlCommand command, string name, CleanupIdBorder? border)
    {
        if (border is not null)
        {
            command.Parameters.Add(new SqlParameter(name, Enum.Parse<SqlDbType>(border.Type, true)) { Value = border.Value });
        }
    }

    private static string IsLeaf(string table, string? selfReferenceColumn)
    {
        return selfReferenceColumn is null
            ? string.Empty
            : $" AND NOT EXISTS (SELECT 1 FROM {Quote(table)} child WHERE child.{Quote(selfReferenceColumn)} = t.Id)";
    }

    public async Task<CleanupIdBorder?> ReadLoopRowAsync(ICleanupDbSession session, CleanupTableStay stay, CancellationToken cancellationToken = default)
    {
        await using var command = CommandFor(session, null, $@"
SELECT TOP (1) t.Id
FROM {Quote(stay.Table)} t
WHERE {MsSqlCleanupStaySql.RowGoes(stay, "t")}");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new CleanupIdBorder(reader.GetValue(0), reader.GetDataTypeName(0)) : null;
    }

    public async Task<long> PointLoopRowsAtAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, string selfReferenceColumn, CleanupIdBorder last, int batchSize, CancellationToken cancellationToken = default)
    {
        return await ChangeRowsAsync(session, transaction, $@"
UPDATE TOP ({batchSize}) t SET t.{Quote(selfReferenceColumn)} = @last
FROM {Quote(stay.Table)} t
WHERE {MsSqlCleanupStaySql.RowGoes(stay, "t")} AND t.{Quote(selfReferenceColumn)} <> @last", cancellationToken, ("@last", last));
    }

    public async Task<long> DeleteLoopRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CancellationToken cancellationToken = default)
    {
        return await ChangeRowsAsync(session, transaction, $@"
DELETE t
FROM {Quote(stay.Table)} t
WHERE {MsSqlCleanupStaySql.RowGoes(stay, "t")}", cancellationToken);
    }

    public async Task<long> DeleteLastLoopRowAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, string selfReferenceColumn, CleanupIdBorder last, CancellationToken cancellationToken = default)
    {
        return await ChangeRowsAsync(session, transaction, $@"
DELETE t
FROM {Quote(stay.Table)} t
WHERE t.Id = @last AND NOT EXISTS (SELECT 1 FROM {Quote(stay.Table)} c WHERE c.{Quote(selfReferenceColumn)} = @last AND c.Id <> @last)", cancellationToken, ("@last", last));
    }

    public async Task<long> CopyStayingRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CancellationToken cancellationToken = default)
    {
        string copy = Quote(MsSqlCleanupWorkingTables.Copy + stay.Table);
        await LockTableAsync(session, transaction, stay.Table, cancellationToken);
        string columns = await ReadWritableColumnsAsync(session, transaction, stay.Table, cancellationToken);
        await ExecuteAsync(session, transaction, $"DROP TABLE IF EXISTS {copy}", cancellationToken);
        return await ExecuteAsync(session, transaction, $@"
SELECT {columns}
INTO {copy}
FROM {Quote(stay.Table)} t
WHERE {MsSqlCleanupStaySql.RowStays(stay, "t")}", cancellationToken);
    }

    public async Task<CleanupTruncatedTable> TruncateTableAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken = default)
    {
        await LockTableAsync(session, transaction, table, cancellationToken);
        await using var counting = CommandFor(session, transaction, $"SELECT COUNT_BIG(*) FROM {Quote(table)}");
        long standing = Convert.ToInt64(await counting.ExecuteScalarAsync(cancellationToken));
        await using var numbering = CommandFor(session, transaction, @"
SELECT CONVERT(nvarchar(40), ISNULL(CONVERT(numeric(38, 0), i.last_value) + CONVERT(numeric(38, 0), i.increment_value), IDENT_CURRENT(@table)))
FROM sys.identity_columns i WHERE i.object_id = OBJECT_ID(@table)");
        numbering.Parameters.AddWithValue("@table", Quote(table));
        string? nextNumber = await numbering.ExecuteScalarAsync(cancellationToken) as string;
        await ExecuteAsync(session, transaction, $"TRUNCATE TABLE {Quote(table)}", cancellationToken);
        return new CleanupTruncatedTable(standing, nextNumber);
    }

    public async Task ContinueNumbersAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string nextNumber, CancellationToken cancellationToken = default)
    {
        await using var command = CommandFor(session, transaction, @"
DECLARE @next numeric(38, 0) = @number;
DECLARE @sql nvarchar(max) = (
    SELECT N'DBCC CHECKIDENT (N''' + REPLACE(@table, '''', '''''') + N''', RESEED, ' + CONVERT(nvarchar(40), IIF(i.last_value IS NULL, @next, @next - CONVERT(numeric(38, 0), i.increment_value))) + N') WITH NO_INFOMSGS;'
    FROM sys.identity_columns i WHERE i.object_id = OBJECT_ID(@table));
EXEC sp_executesql @sql;");
        command.Parameters.AddWithValue("@table", Quote(table));
        command.Parameters.AddWithValue("@number", nextNumber);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> PutRowsBackAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken = default)
    {
        string copy = Quote(MsSqlCleanupWorkingTables.Copy + table);
        string columns = await ReadWritableColumnsAsync(session, transaction, table, cancellationToken);
        await using var hasNumbers = CommandFor(session, transaction, "SELECT ISNULL(OBJECTPROPERTY(OBJECT_ID(@table), 'TableHasIdentity'), 0)");
        hasNumbers.Parameters.AddWithValue("@table", Quote(table));
        string putBack = $@"
INSERT INTO {Quote(table)} WITH (TABLOCK) ({columns})
SELECT {columns} FROM {copy};";
        if (Convert.ToInt32(await hasNumbers.ExecuteScalarAsync(cancellationToken)) == 1)
        {
            putBack = $@"
BEGIN TRY
    SET IDENTITY_INSERT {Quote(table)} ON;{putBack}
    SET IDENTITY_INSERT {Quote(table)} OFF;
END TRY
BEGIN CATCH
    SET IDENTITY_INSERT {Quote(table)} OFF;
    THROW;
END CATCH";
        }

        await ExecuteAsync(session, transaction, putBack, cancellationToken);
        await ExecuteAsync(session, transaction, $"DROP TABLE {copy}", cancellationToken);
        await using var counting = CommandFor(session, transaction, $"SELECT COUNT_BIG(*) FROM {Quote(table)}");
        return Convert.ToInt64(await counting.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task LockTableAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken)
    {
        await ExecuteAsync(session, transaction, $"SELECT TOP (1) 1 FROM {Quote(table)} WITH (TABLOCKX, HOLDLOCK){SingleThread}", cancellationToken);
    }

    private static async Task<string> ReadWritableColumnsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CancellationToken cancellationToken)
    {
        await using var command = CommandFor(session, transaction, @"
SELECT c.name
FROM sys.columns c
WHERE c.object_id = OBJECT_ID(@table) AND c.is_computed = 0 AND c.is_column_set = 0 AND c.system_type_id <> 189
ORDER BY c.column_id");
        command.Parameters.AddWithValue("@table", Quote(table));
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(Quote(reader.GetString(0)));
        }
        if (columns.Count == 0)
        {
            throw new InvalidOperationException($"{table}: no writable columns were found");
        }
        return string.Join(", ", columns);
    }

    public async Task<bool> StayingRowPointsAtGoingRowAsync(ICleanupDbSession session, CleanupTableStay rows, CleanupIncomingKey key, CleanupTableStay parent, CancellationToken cancellationToken = default)
    {
        await using var command = CommandFor(session, null, $@"
SELECT TOP (1) 1
FROM {Quote(rows.Table)} c
WHERE {string.Join(" AND ", key.Columns.Select(column => $"c.{Quote(column.Child)} IS NOT NULL"))}
  AND EXISTS (SELECT 1 FROM {Quote(parent.Table)} p WHERE {PointsThrough(key, "c", "p")} AND {MsSqlCleanupStaySql.RowGoes(parent, "p")})
  AND {MsSqlCleanupStaySql.RowStays(rows, "c")}");
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async Task<long> DeleteGoingRowsPointedAtAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay stay, CleanupIncomingKey key, int batchSize, CancellationToken cancellationToken = default)
    {
        return await ChangeRowsAsync(session, transaction, $@"
DELETE TOP ({batchSize}) t
FROM {Quote(stay.Table)} t
WHERE {MsSqlCleanupStaySql.RowGoes(stay, "t")}
  AND EXISTS (SELECT 1 FROM {Quote(key.ChildTable)} c WHERE {PointsThrough(key, "c", "t")}){SingleThread}", cancellationToken);
    }

    private static string PointsThrough(CleanupIncomingKey key, string child, string parent)
    {
        return string.Join(" AND ", key.Columns.Select(column => $"{child}.{Quote(column.Child)} = {parent}.{Quote(column.Parent)}"));
    }

    public async Task<long> ChangeReferencesAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, CleanupReferenceChange change, int? batchSize, CancellationToken cancellationToken = default)
    {
        string column = "c." + Quote(change.Column);
        string value = ValueOf(change.Value);
        if (change.KeptIds.Count > 0 && change.KeptValue is not null)
        {
            value = $"CASE WHEN {MsSqlCleanupStaySql.IdIsIn(change.KeptIds, "c")} AND c.Id <> '{change.KeptValue}' THEN '{change.KeptValue}' ELSE {value} END";
        }

        string top = batchSize is null ? string.Empty : $"TOP ({batchSize}) ";
        return await ChangeRowsAsync(session, transaction, $@"
UPDATE {top}c SET {column} = {value}
FROM {Quote(change.Rows.Table)} c
WHERE {PointsAtGoingRow(change)}", cancellationToken);
    }

    public async Task<long> CountReferencesToChangeAsync(ICleanupDbSession session, CleanupReferenceChange change, CancellationToken cancellationToken = default)
    {
        return await CountAsync(session, $@"
SELECT COUNT_BIG(*)
FROM {Quote(change.Rows.Table)} c
WHERE {PointsAtGoingRow(change)}", cancellationToken);
    }

    public async Task<long> ClearDanglingReferenceAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupReferenceChange change, CancellationToken cancellationToken = default)
    {
        return await ChangeRowsAsync(session, transaction, $@"
UPDATE c SET c.{Quote(change.Column)} = {ValueOf(change.Value)}
FROM {Quote(change.Rows.Table)} c
WHERE {PointsAtMissingRow(change)}", cancellationToken);
    }

    public async Task<long> CountDanglingReferencesAsync(ICleanupDbSession session, CleanupReferenceChange change, CancellationToken cancellationToken = default)
    {
        return await CountAsync(session, $@"
SELECT COUNT_BIG(*)
FROM {Quote(change.Rows.Table)} c
WHERE {PointsAtMissingRow(change)}", cancellationToken);
    }

    private static string ValueOf(Guid? value)
    {
        return value is null ? "NULL" : $"'{value}'";
    }

    private static string PointsAtGoingRow(CleanupReferenceChange change)
    {
        string moved = change.Value is null ? string.Empty : $" AND c.{Quote(change.Column)} <> '{change.Value}'";
        var link = new CleanupStayLink(change.Column, change.Parent, change.FilterColumn, change.FilterValue, false, false);
        return $"c.{Quote(change.Column)} IS NOT NULL AND {MsSqlCleanupStaySql.PointsAtDeletedRow(link, "c")}{moved} AND {MsSqlCleanupStaySql.RowStays(change.Rows, "c")}";
    }

    private static string PointsAtMissingRow(CleanupReferenceChange change)
    {
        var orphan = new CleanupStayOrphan(change.Column, change.Parent.Table, change.FilterColumn, change.FilterValue);
        string spared = change.KeptIds.Count == 0 ? string.Empty : $" AND NOT {MsSqlCleanupStaySql.IdIsIn(change.KeptIds, "c")}";
        return $"{MsSqlCleanupStaySql.ParentIsMissing(orphan, "c")} AND {MsSqlCleanupStaySql.RowStays(change.Rows, "c")}{spared}";
    }

    public async Task<long> CountStayingRowsPointingAtGoingRowsAsync(ICleanupDbSession session, string table, CleanupTableStay? rows, string column, CleanupTableStay parent, CancellationToken cancellationToken = default)
    {
        string staying = rows is null ? string.Empty : " AND " + MsSqlCleanupStaySql.RowStays(rows, "c");
        string holding = $"FROM {Quote(table)} c WHERE c.{Quote(column)} IS NOT NULL AND {MsSqlCleanupStaySql.ParentRowGoes(parent, "c." + Quote(column))}{staying}";
        if (await CountAsync(session, $"SELECT CONVERT(bigint, CASE WHEN EXISTS (SELECT 1 {holding}) THEN 1 ELSE 0 END)", cancellationToken) == 0)
        {
            return 0;
        }

        return await CountAsync(session, $"SELECT COUNT_BIG(*) {holding}", cancellationToken);
    }

    public async Task<(long Deleted, long WereStaying)> DeleteRowsPointingAtGoingRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupTableStay rows, string column, CleanupTableStay parent, IReadOnlyList<string> sparedIds, CancellationToken cancellationToken = default)
    {
        string pointing = $"c.{Quote(column)} IS NOT NULL AND {MsSqlCleanupStaySql.ParentRowGoes(parent, "c." + Quote(column))} AND {MsSqlCleanupStaySql.RowGoes(rows, "c")}";

        if (sparedIds.Count > 0)
        {
            pointing += " AND NOT " + MsSqlCleanupStaySql.IdIsIn(sparedIds, "c");
        }

        long staying = await CountAsync(session, $"SELECT COUNT_BIG(*) FROM {Quote(rows.Table)} c WHERE {pointing} AND {MsSqlCleanupStaySql.RowStays(rows, "c")}", cancellationToken, transaction);
        long deleted = await ChangeRowsAsync(session, transaction, $"DELETE c FROM {Quote(rows.Table)} c WHERE {pointing}", cancellationToken);
        return (deleted, staying);
    }

    public async Task<long> CountUnusedBlobsAsync(ICleanupDbSession session, string table, IReadOnlyCollection<CleanupColumnRef> holders, long minBytes, CancellationToken cancellationToken = default)
    {
        return await CountAsync(session, $"SELECT COUNT_BIG(*) FROM {Quote(table)} t {UnusedBlobFilter(holders, minBytes)}", cancellationToken);
    }

    public async Task<long> DeleteUnusedBlobsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, IReadOnlyCollection<CleanupColumnRef> holders, long minBytes, int batchSize, CancellationToken cancellationToken = default)
    {
        return await DeleteBatchMatchingFilterAsync(session, table, UnusedBlobFilter(holders, minBytes), batchSize, cancellationToken, transaction);
    }

    public async Task<long> DeleteBatchMatchingFilterAsync(ICleanupDbSession session, string table, string filter, int batchSize, CancellationToken cancellationToken = default, ICleanupDbTransaction? transaction = null)
    {
        return await ChangeRowsAsync(session, transaction, $"DELETE TOP ({batchSize}) t FROM {Quote(table)} t {filter}", cancellationToken);
    }

    private static string UnusedBlobFilter(IReadOnlyCollection<CleanupColumnRef> holders, long minBytes)
    {
        string unreferenced = holders.Count == 0
            ? string.Empty
            : " AND NOT EXISTS (SELECT 1 FROM ("
                + string.Join(" UNION ALL ", holders.Select(holder => $"SELECT {Quote(holder.Column)} AS Id FROM {Quote(holder.Table)} WHERE {Quote(holder.Column)} IS NOT NULL"))
                + ") refs WHERE refs.Id = t.Id)";
        return $"WHERE t.HasRef = 0 AND DATALENGTH(t.[Data]) > {minBytes}{unreferenced}";
    }

    private static SqlCommand CommandFor(ICleanupDbSession session, ICleanupDbTransaction? transaction, string sql)
    {
        return new SqlCommand(sql, MsSqlCleanupSession.ConnectionOf(session), MsSqlCleanupTransaction.TransactionOf(transaction)) { CommandTimeout = 0 };
    }

    private static async Task<long> ChangeRowsAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, string sql, CancellationToken cancellationToken, params (string Name, CleanupIdBorder? Value)[] borders)
    {
        await using var command = CommandFor(session, transaction, sql + ";\nSET @changed = @@ROWCOUNT;");
        foreach (var (name, value) in borders)
        {
            AddBorder(command, name, value);
        }

        var changed = command.Parameters.Add("@changed", SqlDbType.BigInt);
        changed.Direction = ParameterDirection.Output;
        await command.ExecuteNonQueryAsync(cancellationToken);
        return (long)changed.Value;
    }

    private static async Task<long> ExecuteAsync(ICleanupDbSession session, ICleanupDbTransaction? transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = CommandFor(session, transaction, sql);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> CountAsync(ICleanupDbSession session, string sql, CancellationToken cancellationToken, ICleanupDbTransaction? transaction = null)
    {
        await using var command = CommandFor(session, transaction, sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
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
}
