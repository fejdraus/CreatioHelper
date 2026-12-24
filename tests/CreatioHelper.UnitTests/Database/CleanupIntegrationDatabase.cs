using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;
using Microsoft.Data.SqlClient;
using Moq;
using Xunit;

namespace CreatioHelper.Tests.Database;

[CollectionDefinition("cleanup characterization", DisableParallelization = true)]
public sealed class CleanupIntegrationCollection;

internal sealed class CleanupIntegrationDatabase : IAsyncDisposable
{
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromMinutes(2));
    private readonly string _suffix = Guid.NewGuid().ToString("N");
    private bool _ownsTables;

    private CleanupIntegrationDatabase(string connectionString)
    {
        ConnectionString = connectionString;
    }

    public string ConnectionString { get; }
    private string? _parentName;

    public string Parent => _parentName ?? "_ch_it_parent_" + _suffix;
    public string Child => "_ch_it_child_" + _suffix;
    public string Audit => "_ch_it_audit_" + _suffix;
    public string Phases => "_ch_it_phases_" + _suffix;
    public string Trigger => "_ch_it_trigger_" + _suffix;
    public string PhaseTrigger => "_ch_it_phasetrigger_" + _suffix;
    public string Index => "_ch_it_index_" + _suffix;
    private string SetWatch => "_ch_it_setwatch_" + _suffix;
    public CancellationToken Token => _deadline.Token;
    public Guid? OwnCompany { get; set; }
    public MsSqlCleanupSession Session { get; private set; } = null!;
    public MsSqlCleanupJournalRepository Journal { get; } = new();
    public MsSqlCleanupWorkingSetRepository Sets { get; } = new();
    public MsSqlCleanupDataRepository Data { get; } = new();
    public MsSqlCleanupSchemaRepository Schema { get; } = new();

    public static async Task<CleanupIntegrationDatabase> CreateAsync(bool nullable = true, string? parentName = null)
    {
        string? value = Environment.GetEnvironmentVariable("CH_CLEANUP_TEST_CONNECTION");
        Skip.If(string.IsNullOrWhiteSpace(value), "CH_CLEANUP_TEST_CONNECTION is unset.");
        var builder = new SqlConnectionStringBuilder(value);
        string host = builder.DataSource;
        if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            host = host[4..];
        }

        host = host.Split('\\', ',')[0];
        Assert.True(new[] { ".", "localhost", "127.0.0.1", "::1", "(local)", "(localdb)", Environment.MachineName }
            .Contains(host, StringComparer.OrdinalIgnoreCase), "Only a local throwaway SQL Server instance is allowed.");
        Assert.False(string.IsNullOrWhiteSpace(builder.InitialCatalog), "An explicit throwaway database is required.");
        Assert.DoesNotContain(builder.InitialCatalog.ToLowerInvariant(), new[] { "master", "model", "msdb", "tempdb" });

        var db = new CleanupIntegrationDatabase(value!) { _parentName = parentName };
        try
        {
            db.Session = await MsSqlCleanupSession.OpenAsync(value!, db.Token);
            Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped = 0"));
            db._ownsTables = true;
            await db.SqlAsync($"""
                CREATE TABLE [{db.Parent}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, CreatedOn datetime2 NULL);
                CREATE TABLE [{db.Child}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, Flag int NOT NULL DEFAULT 0,
                    CreatedOn datetime2 NULL, ParentId uniqueidentifier {(nullable ? "NULL" : "NOT NULL")}
                    REFERENCES [{db.Parent}](Id));
                CREATE TABLE [{db.Audit}] (Changed int NOT NULL, RunStatus nvarchar(20) NULL, CreatedTable nvarchar(128) NULL);
                INSERT INTO [{db.Parent}] VALUES (NEWID(), 1, '20200101'), (NEWID(), 2, '20250101'), (NEWID(), 3, '20250101');
                """);
            await db.Journal.EnsureJournalAsync(db.Session, db.Token);
            await db.Journal.EnsureResumeColumnsAsync(db.Session, db.Token);
            await db.Journal.EnsureProgressColumnsAsync(db.Session, db.Token);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    public async Task SeedParentsAsync(int count)
    {
        await SqlAsync($"""
            WITH digit(n) AS (SELECT n FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) d(n)),
            numbers(n) AS (SELECT 1+a.n+10*b.n+100*c.n+1000*d.n+10000*e.n FROM digit a CROSS JOIN digit b CROSS JOIN digit c CROSS JOIN digit d CROSS JOIN digit e)
            INSERT INTO [{Parent}] (Id, Number, CreatedOn)
            SELECT NEWID(), 1000 + n, '20250101' FROM numbers WHERE n <= {count};
            """);
    }

    public async Task SeedChildrenAsync(int count)
    {
        await SqlAsync($"""
            WITH digit(n) AS (SELECT n FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) d(n)),
            numbers(n) AS (SELECT 1+a.n+10*b.n+100*c.n+1000*d.n+10000*e.n FROM digit a CROSS JOIN digit b CROSS JOIN digit c CROSS JOIN digit d CROSS JOIN digit e)
            INSERT INTO [{Child}] (Id, Number, CreatedOn, ParentId)
            SELECT NEWID(), n, '20250101', p.Id FROM numbers CROSS JOIN [{Parent}] p WHERE n <= {count} AND p.Number = 1;
            INSERT INTO [{Child}] (Id, Number, CreatedOn, ParentId)
            SELECT NEWID(), -Number, '20250101', Id FROM [{Parent}] WHERE Number IN (2,3);
            INSERT INTO [{Child}] (Id, Number, CreatedOn, ParentId)
            SELECT NEWID(), -1, '20200101', Id FROM [{Parent}] WHERE Number = 1;
            """);
    }

    public async Task<CleanupReferenceChange> PrepareLinkToReleaseAsync(Guid? replacement)
    {
        return new CleanupReferenceChange(
            await ListStayingRowsAsync(Child, "Number <> -1"),
            "ParentId",
            await ListStayingRowsAsync(Parent, replacement is null ? "Number <> 1" : "Number NOT IN (1, 2)"),
            null,
            null,
            replacement,
            [],
            null);
    }

    public async Task<CleanupTableStay> ListStayingRowsAsync(string table, string condition)
    {
        await SqlAsync($"SELECT ISNULL(Id, NEWID()) AS Id, CONVERT(bit, 0) AS DropsData INTO [_ch_stay_{table}] FROM [{table}] WHERE {condition};");
        return new CleanupTableStay(table, CleanupStayKind.BySet);
    }

    public async Task StopWhenAListIsCreatedForAsync(string table)
    {
        await SqlAsync($"INSERT INTO [{Audit}] (Changed, RunStatus) VALUES (0, 'trip');");
        await SqlAsync($"""
            CREATE TRIGGER [{SetWatch}] ON DATABASE FOR CREATE_TABLE AS
            BEGIN
                IF OBJECT_ID('dbo._ch_stay_{table}') IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.[{Audit}] WHERE RunStatus = 'trip')
                BEGIN
                    THROW 51000, 'preparation stopped on purpose', 1;
                END
            END
            """);
    }

    public string Extra(string name)
    {
        return $"_ch_it_{name}_{_suffix}";
    }

    public async Task WatchDeleteListTablesAsync()
    {
        await SqlAsync($"""
            CREATE TRIGGER [{SetWatch}] ON DATABASE FOR CREATE_TABLE AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @name nvarchar(128) = EVENTDATA().value('(/EVENT_INSTANCE/ObjectName)[1]', 'nvarchar(128)');
                IF LEFT(@name, 8) IN ('_ch_del_', '_ch_pnd_', '_ch_frn_', '_ch_rgc_') AND OBJECT_ID('dbo.{Audit}') IS NOT NULL
                BEGIN
                    INSERT INTO dbo.[{Audit}] (Changed, CreatedTable) VALUES (0, @name);
                END
            END
            """);
    }

    public async Task<IReadOnlyList<string>> DeleteListTablesEverCreatedAsync()
    {
        return await ReadAsync($"SELECT DISTINCT LEFT(CreatedTable, 8) FROM [{Audit}] WHERE CreatedTable IS NOT NULL", reader => reader.GetString(0));
    }

    public async Task<string> ForeignKeyNameAsync()
    {
        return (string)(await ScalarAsync($"SELECT TOP (1) name FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('{Child}') AND referenced_object_id = OBJECT_ID('{Parent}')"))!;
    }

    public async Task CreateUpdateAuditAsync()
    {
        await SqlAsync($"""
            CREATE TRIGGER [{Trigger}] ON [{Child}] AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT INTO [{Audit}] (Changed) SELECT COUNT(*) FROM inserted;
            END
            """);
    }

    public async Task CreatePhaseAuditAsync()
    {
        await SqlAsync($"""
            CREATE TABLE [{Phases}] (Ordinal int IDENTITY(1,1) NOT NULL, Phase nvarchar(400) NULL);
            """);
        await SqlAsync($"""
            CREATE TRIGGER [{PhaseTrigger}] ON [_ch_cleanup_run] AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT INTO [{Phases}] (Phase) SELECT Phase FROM inserted WHERE Phase IS NOT NULL;
            END
            """);
    }

    public async Task<CleanupPlan> PlanAsync(params CleanupPlanStep[] steps)
    {
        return new CleanupPlan(Session.Database, "characterization", DateTimeOffset.UtcNow,
            await Schema.ReadFingerprintAsync(Session, Token), [Parent], [], steps, [], [], []);
    }

    public CleanupPlanStep Step(int order, string table, CleanupAction action = CleanupAction.DeleteAllRows, bool staged = true)
    {
        return new CleanupPlanStep(order, table, CleanupTableClass.Business, action, CleanupStrategy.ChosenAtRunTime,
            action == CleanupAction.DeleteLinkedRows ? "ParentId" : null,
            action == CleanupAction.DeleteLinkedRows ? Parent : null,
            20003, 1, 0, staged, null, null, null, "synthetic cleanup characterization");
    }

    public CleanupProfile Profile(IReadOnlyDictionary<string, IReadOnlyList<string>>? keep = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? dropData = null)
    {
        return new CleanupProfile("characterization", [Parent], keep ?? new Dictionary<string, IReadOnlyList<string>>(),
            dropData ?? new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, CleanupTableOverride>(), false, false, false, 0);
    }

    public async Task<SchemaIntrospectionResult> IntrospectionAsync(bool nullable = true)
    {
        var triggers = await ReadAsync("""
            SELECT t.name, OBJECT_NAME(t.parent_id), t.is_instead_of_trigger, t.is_disabled,
                OBJECTPROPERTY(t.object_id, 'ExecIsInsertTrigger'), OBJECTPROPERTY(t.object_id, 'ExecIsUpdateTrigger'), OBJECTPROPERTY(t.object_id, 'ExecIsDeleteTrigger'), OBJECT_DEFINITION(t.object_id)
            FROM sys.triggers t WHERE t.parent_class = 1
            """, r => new CleanupTriggerInfo(r.GetString(0), r.GetString(1), r.GetBoolean(2), r.GetInt32(4) == 1, r.GetInt32(5) == 1, r.GetInt32(6) == 1, r.GetBoolean(3), r.GetString(7)));
        var tables = await ReadAsync($"""
            SELECT t.name,
                CASE WHEN COL_LENGTH(t.name, 'Id') IS NULL THEN 0 ELSE 1 END,
                CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = t.object_id AND i.is_unique = 1
                    AND (SELECT STRING_AGG(COL_NAME(c.object_id, c.column_id), ',') FROM sys.index_columns c WHERE c.object_id = i.object_id AND c.index_id = i.index_id) = 'Id') THEN 1 ELSE 0 END,
                CASE WHEN COL_LENGTH(t.name, 'CreatedOn') IS NULL THEN 0 ELSE 1 END
            FROM sys.tables t
            WHERE (t.name LIKE '[_]ch[_]it[_]%' OR t.name = '{Parent}') AND t.name NOT IN ('{Audit}', '{Phases}')
            """, r => new CleanupTableInfo(r.GetString(0), 20003, 1, true, false, true, r.GetInt32(1) == 1, r.GetInt32(2) == 1, true, DateTime.UnixEpoch, r.GetInt32(3) == 1));
        var keys = await ReadAsync("""
            SELECT k.name, OBJECT_NAME(k.parent_object_id), p.name, OBJECT_NAME(k.referenced_object_id), COL_NAME(c.referenced_object_id, c.referenced_column_id),
                k.delete_referential_action_desc, k.is_disabled, k.is_not_trusted, p.is_nullable
            FROM sys.foreign_keys k
            JOIN sys.foreign_key_columns c ON c.constraint_object_id = k.object_id
            JOIN sys.columns p ON p.object_id = c.parent_object_id AND p.column_id = c.parent_column_id
            """, r => new CleanupForeignKeyInfo(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetString(5), r.GetBoolean(6), r.GetBoolean(7), nullable && r.GetBoolean(8), r.GetString(1) == r.GetString(3)));

        return new SchemaIntrospectionResult(Session.Database, "", DateTimeOffset.UtcNow, "", CreatioProductInfo.Unknown, null,
            tables, [], keys, triggers, GuidColumns, [], [], new OrphanSweepEstimate(0, 0, 0, 0), new SysImageBreakdown(0, 0, 0, 0), []);
    }

    public IReadOnlyList<CleanupGuidColumnInfo> GuidColumns { get; set; } = [];

    public int BatchSize { get; set; } = 20000;
    public bool SuspendUpdateTriggersOnRepoint { get; set; } = true;

    public ICleanupExecutor Executor(ICleanupDataRepository? data = null, ICleanupSchemaRepository? schema = null, ICleanupJournalRepository? journal = null, ICleanupMaintenanceRepository? maintenance = null)
    {
        var settings = new Mock<IAppSettingsManager>();
        settings.Setup(x => x.Load()).Returns(new AppSettings { OrphanProbeLanes = 1, CleanupBatchSize = BatchSize, SuspendUpdateTriggersOnRepoint = SuspendUpdateTriggersOnRepoint });
        return new CleanupExecutor(settings.Object, journal ?? Journal, schema ?? Schema, new MsSqlCleanupSessionFactory(), Sets,
            data ?? new CleanupSyntheticDataRepository { OwnCompany = OwnCompany }, new MsSqlCleanupDbErrors(), maintenance ?? new MsSqlCleanupMaintenanceRepository());
    }

    public async Task<CleanupRunResult> ExecuteAsync(CleanupPlan plan, CleanupProfile? profile = null, bool nullable = true, ICleanupExecutor? executor = null, bool dryRun = false)
    {
        return await (executor ?? Executor()).ExecuteAsync(ConnectionString, await IntrospectionAsync(nullable), plan, profile ?? Profile(), dryRun, false, false, Token);
    }

    public async Task SqlAsync(string sql)
    {
        await using var command = new SqlCommand(sql, Session.Connection) { CommandTimeout = 30 };
        await command.ExecuteNonQueryAsync(Token);
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var command = new SqlCommand(sql, Session.Connection) { CommandTimeout = 30 };
        return await command.ExecuteScalarAsync(Token);
    }

    private async Task<IReadOnlyList<T>> ReadAsync<T>(string sql, Func<SqlDataReader, T> map)
    {
        var rows = new List<T>();
        await using var command = new SqlCommand(sql, Session.Connection) { CommandTimeout = 30 };
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
        {
            rows.Add(map(reader));
        }

        return rows;
    }

    public async Task<long> NumberAsync(string sql)
    {
        return Convert.ToInt64(await ScalarAsync(sql));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_ownsTables)
            {
                await using var command = new SqlCommand($"""
                    DROP TRIGGER IF EXISTS [{SetWatch}] ON DATABASE;
                    DECLARE @sql nvarchar(max) = N'';
                    SELECT @sql += N'ALTER TABLE ' + QUOTENAME(OBJECT_NAME(parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(name) + N';'
                    FROM sys.foreign_keys;
                    SELECT @sql += N'DROP TABLE ' + QUOTENAME(name) + N';'
                    FROM sys.tables WHERE is_ms_shipped = 0 AND (name LIKE '[_]ch[_]%' OR name = '{Parent}');
                    EXEC sp_executesql @sql;
                    """, Session.Connection)
                {
                    CommandTimeout = 30
                };
                await command.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
        finally
        {
            if (Session is not null)
            {
                await Session.DisposeAsync();
            }

            _deadline.Dispose();
        }
    }
}

