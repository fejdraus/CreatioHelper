using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

public sealed class MsSqlCleanupDataRepository : ICleanupDataRepository
{
    private const string AccountTable = "Account";
    private const string OwnCompanyAccountTypeId = "57412FAD-53E6-DF11-971B-001D60E938C6";
    private const string StagingPrefix = "_ch_del_";
    private const string KeepPrefix = "_ch_keep_";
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

    public async Task<long> CountRowsJoinedWithSetAsync(ICleanupDbSession session, string table, string column, CleanupSetKind parentSet, string parentTable, string? filterColumn, string? filterValue, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string set = StagingPrefix + parentTable;
        string filter = filterColumn is null || filterValue is null
            ? string.Empty
            : $" WHERE c.{Quote(filterColumn)} = '{filterValue.Replace("'", "''")}'";
        string sql = $"SELECT COUNT_BIG(*) FROM {Quote(table)} c JOIN {Quote(set)} p ON p.Id = c.{Quote(column)}{filter}";
        return Convert.ToInt64(await ScalarAsync(connection, sql, cancellationToken));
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

    public async Task<long> CountStagedRowsLeftAsync(ICleanupDbSession session, string table, string stagingSet, string sparedCondition, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string sql = $"SELECT COUNT_BIG(*) FROM {Quote(table)} t JOIN {Quote(stagingSet)} d ON d.Id = t.Id"
            + (sparedCondition.Length > 0 ? " WHERE" + sparedCondition.Substring(" AND".Length) : string.Empty);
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

    public async Task<long> CountSetRowsAsync(ICleanupDbSession session, string setName, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        return Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT_BIG(*) FROM {Quote(setName)}", cancellationToken));
    }

    public async Task<long> CountRowsJoinedWithSetNameAsync(ICleanupDbSession session, string table, string column, string setName, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string probe = $"SELECT COUNT_BIG(*) FROM {Quote(table)} t JOIN {Quote(setName)} p ON p.Id = t.{Quote(column)}";
        return Convert.ToInt64(await ScalarAsync(connection, probe, cancellationToken));
    }

    public async Task<long> CountRowsMatchingBlobFilterAsync(ICleanupDbSession session, string table, string filter, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string sql = $"SELECT COUNT_BIG(*) FROM {Quote(table)} t {filter}";
        return Convert.ToInt64(await ScalarAsync(connection, sql, cancellationToken));
    }

    public async Task<long> DeleteBatchAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, CleanupKeepScope spared, bool excludeKeepSet, int batchSize, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var sqlTransaction = MsSqlCleanupTransaction.TransactionOf(transaction);
        var conditions = new List<string>();
        if (excludeKeepSet)
        {
            conditions.Add($"NOT EXISTS (SELECT 1 FROM {Quote(KeepPrefix + table)} h WHERE h.Id = t.Id)");
        }

        if (spared.AllowedAdminUnitTypes is not null && spared.AllowedAdminUnitTypes.Count > 0)
        {
            conditions.Add($"t.SysAdminUnitTypeValue IN ({string.Join(", ", spared.AllowedAdminUnitTypes)})");
        }

        if (spared.ProtectedIds.Count > 0)
        {
            var values = spared.ProtectedIds.Select(id => "'" + id.Replace("'", "''") + "'");
            conditions.Add($"t.Id NOT IN ({string.Join(", ", values)})");
        }

        string where = conditions.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", conditions);
        string sql = $"DELETE TOP ({batchSize}) t FROM {Quote(table)} t{where}{SingleThread}";
        await using var command = new SqlCommand(sql, connection, sqlTransaction) { CommandTimeout = 0 };
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> DeleteBatchBySetAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, CleanupDeleteBySetRequest request, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var sqlTransaction = MsSqlCleanupTransaction.TransactionOf(transaction);
        string top = request.BatchSize is null ? string.Empty : $"TOP ({request.BatchSize}) ";
        var conditions = new List<string>();
        if (request.SelfReferenceColumn is not null)
        {
            conditions.Add($"NOT EXISTS (SELECT 1 FROM {Quote(request.Table)} child WHERE child.{Quote(request.SelfReferenceColumn)} = t.Id)");
        }

        if (request.Spared.AllowedAdminUnitTypes is not null && request.Spared.AllowedAdminUnitTypes.Count > 0)
        {
            conditions.Add($"t.SysAdminUnitTypeValue IN ({string.Join(", ", request.Spared.AllowedAdminUnitTypes)})");
        }

        if (request.Spared.ProtectedIds.Count > 0)
        {
            var values = request.Spared.ProtectedIds.Select(id => "'" + id.Replace("'", "''") + "'");
            conditions.Add($"t.Id NOT IN ({string.Join(", ", values)})");
        }

        if (request.ParentColumn is not null && request.KeptParentIds.Count > 0)
        {
            string stayingIds = string.Join(", ", request.KeptParentIds.Select(id => "'" + id.Replace("'", "''") + "'"));
            conditions.Add($"(t.{Quote(request.ParentColumn)} IS NULL OR t.{Quote(request.ParentColumn)} NOT IN ({stayingIds}))");
        }

        if (request.ExcludeKeepSet)
        {
            conditions.Add($"NOT EXISTS (SELECT 1 FROM {Quote(KeepPrefix + request.Table)} h WHERE h.Id = t.Id)");
        }

        string where = conditions.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", conditions);
        string sql = $@"
DELETE {top}t
FROM {Quote(request.Table)} t
JOIN {Quote(request.SetName)} d ON d.Id = t.{Quote(request.JoinColumn)}{where}{(top.Length == 0 ? string.Empty : SingleThread)}";
        await using var command = new SqlCommand(sql, connection, sqlTransaction) { CommandTimeout = 0 };
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> ClearDanglingReferenceAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string column, string parentTable, Guid? newValue, string? filterColumn, string? filterValue, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var sqlTransaction = MsSqlCleanupTransaction.TransactionOf(transaction);
        string filter = filterColumn is null || filterValue is null
            ? string.Empty
            : $" AND c.{Quote(filterColumn)} = '{filterValue.Replace("'", "''")}'";
        string value = newValue is not null ? "'" + newValue.Value + "'" : "NULL";
        string sql = $@"
UPDATE c SET c.{Quote(column)} = {value}
FROM {Quote(table)} c
LEFT JOIN {Quote(parentTable)} p ON p.Id = c.{Quote(column)}
WHERE c.{Quote(column)} IS NOT NULL AND p.Id IS NULL{filter}";
        await using var command = new SqlCommand(sql, connection, sqlTransaction) { CommandTimeout = 0 };
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> DeleteJoinedWithSetAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string setName, string joinColumn, IReadOnlyCollection<CleanupColumnRef> heldBy, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var sqlTransaction = MsSqlCleanupTransaction.TransactionOf(transaction);
        string stillHeld = heldBy.Count == 0
            ? string.Empty
            : " WHERE " + string.Join(" AND ", heldBy.Select(holder => $"NOT EXISTS (SELECT 1 FROM {Quote(holder.Table)} h WHERE h.{Quote(holder.Column)} = t.Id)"));
        string sql = $@"
DELETE t
FROM {Quote(table)} t
JOIN {Quote(setName)} d ON d.Id = t.{Quote(joinColumn)}{stillHeld}";
        await using var command = new SqlCommand(sql, connection, sqlTransaction) { CommandTimeout = 0 };
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> DeleteUnreferencedFromSetAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string setName, IReadOnlyCollection<CleanupColumnRef> referencedBy, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var sqlTransaction = MsSqlCleanupTransaction.TransactionOf(transaction);
        var holders = referencedBy
            .Select(holder => "SELECT " + Quote(holder.Column) + " AS Id FROM " + Quote(holder.Table) + " WHERE " + Quote(holder.Column) + " IS NOT NULL")
            .ToList();
        string stillUsed = holders.Count == 0
            ? string.Empty
            : " WHERE NOT EXISTS (SELECT 1 FROM (" + string.Join(" UNION ALL ", holders) + ") refs WHERE refs.Id = t.Id)";
        string sql = $@"
DELETE t
FROM {Quote(table)} t
JOIN {Quote(setName)} d ON d.Id = t.Id{stillUsed}";
        await using var command = new SqlCommand(sql, connection, sqlTransaction) { CommandTimeout = 0 };
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> DeleteBatchMatchingFilterAsync(ICleanupDbSession session, string table, string filter, int batchSize, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string sql = $"DELETE TOP ({batchSize}) t FROM {Quote(table)} t {filter}";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> MoveReferenceOfKeptRowsAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string column, string parentSetName, IReadOnlyCollection<string> keptIds, Guid replacement, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var sqlTransaction = MsSqlCleanupTransaction.TransactionOf(transaction);
        string ids = string.Join(", ", keptIds.Select(id => "'" + id.Replace("'", "''") + "'"));
        string sql = $@"
UPDATE t SET t.{Quote(column)} = '{replacement}'
FROM {Quote(table)} t
JOIN {Quote(parentSetName)} p ON p.Id = t.{Quote(column)}
WHERE t.Id IN ({ids}) AND t.Id <> '{replacement}'";
        await using var command = new SqlCommand(sql, connection, sqlTransaction) { CommandTimeout = 0 };
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> SetReferenceBySetAsync(ICleanupDbSession session, ICleanupDbTransaction transaction, string table, string column, string parentSetName, Guid? value, IReadOnlyCollection<string> survivingIds, Guid? survivingReplacement, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var sqlTransaction = MsSqlCleanupTransaction.TransactionOf(transaction);
        string survivors = string.Empty;
        if (survivingIds.Count > 0 && survivingReplacement is not null)
        {
            string ids = string.Join(", ", survivingIds.Select(id => "'" + id.Replace("'", "''") + "'"));
            survivors = $" WHERE t.Id NOT IN ({ids}) OR t.Id = '{survivingReplacement.Value}'";
        }

        string newValue = value is null ? "NULL" : "'" + value.Value + "'";
        string sql = $@"
UPDATE t SET t.{Quote(column)} = {newValue}
FROM {Quote(table)} t
JOIN {Quote(parentSetName)} p ON p.Id = t.{Quote(column)}{survivors}";
        await using var command = new SqlCommand(sql, connection, sqlTransaction) { CommandTimeout = 0 };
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
}
