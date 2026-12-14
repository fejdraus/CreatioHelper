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
                CREATE TABLE [{db.Audit}] (Changed int NOT NULL, RunStatus nvarchar(20) NULL);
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

    public async Task PrepareReleaseSetsAsync(bool stageReplacement)
    {
        await Sets.CreateSetAsync(Session, CleanupSetKind.Keep, Child, Token);
        await Sets.CreateSetAsync(Session, CleanupSetKind.Staging, Parent, Token);
        await SqlAsync($"""
            INSERT INTO [_ch_keep_{Child}] SELECT Id FROM [{Child}] WHERE Number <> -1;
            INSERT INTO [_ch_del_{Parent}] SELECT Id FROM [{Parent}] WHERE Number = 1 {(stageReplacement ? "OR Number = 2" : string.Empty)};
            """);
    }

    public async Task<string> ForeignKeyNameAsync()
    {
        return (string)(await ScalarAsync($"SELECT TOP (1) name FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('{Child}')"))!;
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
        return new CleanupPlanStep(order, table, CleanupTableClass.Business, action, CleanupStrategy.BatchedDelete,
            action == CleanupAction.DeleteLinkedRows ? "ParentId" : null,
            action == CleanupAction.DeleteLinkedRows ? Parent : null,
            20003, 1, 0, staged, null, null, null, "synthetic cleanup characterization");
    }

    public CleanupProfile Profile(IReadOnlyDictionary<string, IReadOnlyList<string>>? keep = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? dropData = null)
    {
        return new CleanupProfile("characterization", [Parent], keep ?? new Dictionary<string, IReadOnlyList<string>>(),
            dropData ?? new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, CleanupTableOverride>(), false, false, false, 0, 0, 0);
    }

    public async Task<SchemaIntrospectionResult> IntrospectionAsync(bool nullable = true)
    {
        var listed = await ScalarAsync(@"SELECT STRING_AGG(CONCAT(t.name, '|', OBJECT_NAME(t.parent_id), '|', CAST(t.is_disabled AS int), '|', OBJECTPROPERTY(t.object_id, 'ExecIsDeleteTrigger')), ';')
FROM sys.triggers t WHERE t.parent_class = 1");
        var triggers = new List<CleanupTriggerInfo>();
        foreach (var entry in (listed as string ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split('|');
            if (parts.Length == 4)
            {
                triggers.Add(new CleanupTriggerInfo(parts[0], parts[1], false, false, false, parts[3] == "1", parts[2] == "1", string.Empty));
            }
        }

        return Introspection(nullable, triggers);
    }

    public SchemaIntrospectionResult Introspection(bool nullable = true, IReadOnlyList<CleanupTriggerInfo>? triggers = null)
    {
        return new SchemaIntrospectionResult(Session.Database, "", DateTimeOffset.UtcNow, "", CreatioProductInfo.Unknown, null,
            new[] { Parent, Child }.Select(t => new CleanupTableInfo(t, 20003, 1, true, false, true, true, true, true, DateTime.UnixEpoch, true)).ToArray(),
            [], [new CleanupForeignKeyInfo("_ch_it_fk", Child, "ParentId", Parent, "Id", "NO_ACTION", false, false, nullable, false)],
            triggers ?? [], [], [], [], new OrphanSweepEstimate(0, 0, 0, 0), new SysImageBreakdown(0, 0, 0, 0), []);
    }

    public int BatchSize { get; set; } = 20000;

    public ICleanupExecutor Executor()
    {
        var settings = new Mock<IAppSettingsManager>();
        settings.Setup(x => x.Load()).Returns(new AppSettings { OrphanProbeLanes = 1, CleanupBatchSize = BatchSize });
        return new CleanupExecutor(settings.Object, Journal, Schema, new MsSqlCleanupSessionFactory(), Sets,
            new CleanupSyntheticDataRepository { OwnCompany = OwnCompany }, new MsSqlCleanupDbErrors());
    }

    public async Task<CleanupRunResult> ExecuteAsync(CleanupPlan plan, CleanupProfile? profile = null, bool nullable = true)
    {
        return await Executor().ExecuteAsync(ConnectionString, await IntrospectionAsync(nullable), plan, profile ?? Profile(), false, false, false, Token);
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
                var names = new List<string>();
                foreach (string prefix in new[] { "_ch_del_", "_ch_frn_", "_ch_pnd_", "_ch_keep_", "_ch_kfr_", "_ch_kpn_", "_ch_rgc_" })
                {
                    names.Add(prefix + Parent);
                    names.Add(prefix + Child);
                }

                names.AddRange([Child, Parent, Audit, "_ch_cleanup_run_log", "_ch_cleanup_step", "_ch_cleanup_materialized", "_ch_cleanup_dropped_key", "_ch_cleanup_schema_change", "_ch_cleanup_run", Phases]);
                await using var command = new SqlCommand(string.Join(Environment.NewLine, names.Select(n => $"DROP TABLE IF EXISTS [{n}];")), Session.Connection)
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

