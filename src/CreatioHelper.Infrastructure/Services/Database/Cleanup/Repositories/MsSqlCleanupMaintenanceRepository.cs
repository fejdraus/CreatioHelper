using System.Globalization;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

public sealed class MsSqlCleanupMaintenanceRepository : ICleanupMaintenanceRepository
{
    internal const int MinimumIndexPages = 1000;
    internal const double MinimumFragmentation = 10;
    private const int ConversationBatch = 5000;

    private static readonly string ConversationTables = "'sysdercv', 'sysdesend', 'sysconvgroup', 'sysxmitqueue'";

    private static readonly IReadOnlyList<string> DeadStates = ["CD", "DI", "DO", "ER"];

    private const string LiveState = "CO";

    private static string DeadStateList => string.Join(", ", DeadStates.Select(state => "'" + state + "'"));

    public async Task<IReadOnlyList<CleanupDatabaseFile>> ReadFilesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
SELECT name, type, CAST(size AS bigint) * 8 / 1024, CAST(ISNULL(FILEPROPERTY(name, 'SpaceUsed'), 0) AS bigint) * 8 / 1024, CASE WHEN growth = 0 THEN 1 ELSE 0 END
FROM sys.database_files
WHERE type IN (0, 1)
ORDER BY type, file_id";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var files = new List<CleanupDatabaseFile>();
        while (await reader.ReadAsync(cancellationToken))
        {
            files.Add(new CleanupDatabaseFile(reader.GetString(0), reader.GetByte(1) == 1, reader.GetInt64(2), reader.GetInt64(3), reader.GetInt32(4) == 1));
        }

        return files;
    }

    public async Task<IReadOnlyList<string>> ShrinkFilesAsync(ICleanupDbSession session, Action<string> report, Action<int, int>? fileStarted = null, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        var files = new List<(int Id, string Name, bool IsLog, long SizeMb)>();
        await using (var list = new SqlCommand("SELECT file_id, name, type, CAST(size AS bigint) * 8 / 1024 FROM sys.database_files WHERE type IN (0, 1) ORDER BY type, file_id", connection) { CommandTimeout = 0 })
        await using (var reader = await list.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                files.Add((reader.GetInt32(0), reader.GetString(1), reader.GetByte(2) == 1, reader.GetInt64(3)));
            }
        }

        await using (var checkpoint = new SqlCommand("CHECKPOINT", connection) { CommandTimeout = 0 })
        {
            await checkpoint.ExecuteNonQueryAsync(cancellationToken);
        }

        var failures = new List<string>();
        for (int index = 0; index < files.Count; index++)
        {
            var file = files[index];
            fileStarted?.Invoke(index, files.Count);
            report($"shrinking {(file.IsLog ? "log" : "data")} file {file.Name} of {file.SizeMb:N0} MB");
            string sql = "DBCC SHRINKFILE (" + file.Id.ToString(CultureInfo.InvariantCulture) + ", 1) WITH NO_INFOMSGS";
            try
            {
                await using var shrink = new SqlCommand(sql, connection) { CommandTimeout = 0 };
                await shrink.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
            {
                failures.Add($"{file.Name}: {ex.Message}");
                report($"{file.Name} was not shrunk: {ex.Message}");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return failures;
    }

    public async Task<CleanupIndexRebuild> RebuildFragmentedIndexesAsync(ICleanupDbSession session, Action<string> report, Action<double>? done = null, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        report("looking for fragmented indexes, this can take several minutes");
        const string find = @"
SET LOCK_TIMEOUT 60000;
SELECT s.name + N'.' + o.name + N'.' + i.name,
       N'ALTER INDEX ' + QUOTENAME(i.name) + N' ON ' + QUOTENAME(s.name) + N'.' + QUOTENAME(o.name) + N' REBUILD;',
       p.Pages / 128
FROM
(
    SELECT object_id, index_id, SUM(page_count) AS Pages, MAX(avg_fragmentation_in_percent) AS Fragmentation
    FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'LIMITED')
    WHERE index_id > 0 AND alloc_unit_type_desc = 'IN_ROW_DATA' AND index_level = 0
    GROUP BY object_id, index_id
) p
JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
JOIN sys.objects o ON o.object_id = p.object_id
JOIN sys.schemas s ON s.schema_id = o.schema_id
WHERE p.Pages >= @minPages
  AND p.Fragmentation >= @minFragmentation
  AND i.type IN (1, 2)
  AND i.is_disabled = 0
  AND o.is_ms_shipped = 0
ORDER BY p.Pages, i.index_id";
        var work = new List<(string Name, string Command, long Mb)>();
        await using (var command = new SqlCommand(find, connection) { CommandTimeout = 0 })
        {
            command.Parameters.AddWithValue("@minPages", (long)MinimumIndexPages);
            command.Parameters.AddWithValue("@minFragmentation", MinimumFragmentation);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                work.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
            }
        }

        report($"{work.Count:N0} index(es) of {work.Sum(item => item.Mb):N0} MB to rebuild");
        int rebuilt = 0;
        long megabytes = 0;
        long totalMb = work.Sum(item => item.Mb);
        long handledMb = 0;
        var failures = new List<string>();
        for (int index = 0; index < work.Count; index++)
        {
            var item = work[index];
            try
            {
                await using var rebuild = new SqlCommand("SET LOCK_TIMEOUT 60000; " + item.Command, connection) { CommandTimeout = 0 };
                await rebuild.ExecuteNonQueryAsync(cancellationToken);
                rebuilt++;
                megabytes += item.Mb;
                report($"{index + 1:N0} of {work.Count:N0}: {item.Name}, {item.Mb:N0} MB");
            }
            catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
            {
                failures.Add($"{item.Name}: {ex.Message}");
                report($"{index + 1:N0} of {work.Count:N0}: {item.Name} was not rebuilt: {ex.Message}");
            }

            handledMb += item.Mb;
            if (totalMb > 0)
            {
                done?.Invoke((double)handledMb / totalMb);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        report("updating statistics");
        await using (var statistics = new SqlCommand("SET LOCK_TIMEOUT 60000; EXEC sys.sp_updatestats; SET LOCK_TIMEOUT -1;", connection) { CommandTimeout = 0 })
        {
            await statistics.ExecuteNonQueryAsync(cancellationToken);
        }

        return new CleanupIndexRebuild(rebuilt, megabytes, failures);
    }

    public async Task<CleanupBrokerFootprint> ReadBrokerFootprintAsync(ICleanupDbSession session, int commandTimeout, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string sql = $@"
SELECT CAST(is_broker_enabled AS int) FROM sys.databases WHERE database_id = DB_ID();
SELECT o.name, ISNULL(SUM(CAST(p.used_page_count AS bigint)), 0) * 8 / 1024
FROM sys.objects o
LEFT JOIN sys.dm_db_partition_stats p ON p.object_id = o.object_id
WHERE o.type = 'S' AND o.name IN ({ConversationTables})
GROUP BY o.name
ORDER BY o.name";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = commandTimeout };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        bool enabled = await reader.ReadAsync(cancellationToken) && reader.GetInt32(0) == 1;
        await reader.NextResultAsync(cancellationToken);
        var tables = new List<CleanupBrokerTable>();
        while (await reader.ReadAsync(cancellationToken))
        {
            tables.Add(new CleanupBrokerTable(reader.GetString(0), reader.GetInt64(1)));
        }

        return new CleanupBrokerFootprint(enabled, tables);
    }

    public async Task<IReadOnlyList<CleanupConversationCount>> CountConversationsByStateAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand("SELECT state, state_desc, COUNT_BIG(*) FROM sys.conversation_endpoints GROUP BY state, state_desc ORDER BY state_desc", connection) { CommandTimeout = 30 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var counts = new List<CleanupConversationCount>();
        while (await reader.ReadAsync(cancellationToken))
        {
            string state = reader.GetString(0).Trim();
            bool dead = DeadStates.Contains(state, StringComparer.OrdinalIgnoreCase);
            bool live = string.Equals(state, LiveState, StringComparison.OrdinalIgnoreCase);
            counts.Add(new CleanupConversationCount(reader.GetString(1), reader.GetInt64(2), dead, live));
        }

        return counts;
    }

    public async Task ResetBrokerAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        const string sql = @"
DECLARE @enabled bit = (SELECT is_broker_enabled FROM sys.databases WHERE database_id = DB_ID());
ALTER DATABASE CURRENT SET NEW_BROKER WITH ROLLBACK IMMEDIATE;
IF @enabled = 0
BEGIN
    ALTER DATABASE CURRENT SET DISABLE_BROKER WITH ROLLBACK IMMEDIATE;
END";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> CloseDeadConversationsAsync(ICleanupDbSession session, Action<long> progress, CancellationToken cancellationToken = default)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        string sql = $@"
SET NOCOUNT ON;
DECLARE @handle uniqueidentifier, @closed int = 0;
DECLARE dead CURSOR LOCAL STATIC READ_ONLY FOR
    SELECT TOP ({ConversationBatch}) conversation_handle FROM sys.conversation_endpoints WHERE state IN ({DeadStateList});
OPEN dead;
FETCH NEXT FROM dead INTO @handle;
WHILE @@FETCH_STATUS = 0
BEGIN
    END CONVERSATION @handle WITH CLEANUP;
    SET @closed += 1;
    FETCH NEXT FROM dead INTO @handle;
END
CLOSE dead;
DEALLOCATE dead;
SELECT @closed;";
        long total = 0;
        while (true)
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
            object? found = await command.ExecuteScalarAsync(cancellationToken);
            int closed = found is null || found == DBNull.Value ? 0 : Convert.ToInt32(found, CultureInfo.InvariantCulture);
            if (closed == 0)
            {
                return total;
            }

            total += closed;
            progress(total);
        }
    }
}
