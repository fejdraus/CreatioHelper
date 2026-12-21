using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupAfterRunTests
{
    [SkippableTheory]
    [InlineData(CleanupAfterRun.Nothing, "")]
    [InlineData(CleanupAfterRun.RebuildIndexes, "rebuild")]
    [InlineData(CleanupAfterRun.ShrinkThenRebuild, "broker,shrink,rebuild")]
    [InlineData(CleanupAfterRun.ShrinkRebuildShrink, "broker,shrink,rebuild,shrink")]
    public async Task AFinishedRunRunsTheChosenStepsInOrder(CleanupAfterRun afterRun, string expected)
    {
        await using var db = await MatrixDatabase.OpenAsync();
        var (introspection, plan, profile) = await FillAsync(db);
        var recorder = new RecordingMaintenance();

        var result = await MatrixDatabase.Executor(maintenance: recorder).ExecuteAsync(db.ConnectionString, introspection, plan, profile with { AfterRun = afterRun }, false, false, false, CancellationToken.None);

        Assert.Equal(CleanupRunStatus.Done, result.Status);
        Assert.All(result.Invariants, invariant => Assert.True(invariant.Passed, invariant.Name + ": " + invariant.Observed));
        Assert.Equal(expected, string.Join(",", recorder.Steps));
        Assert.All(recorder.JournalAtShrink, Assert.False);
        Assert.All(recorder.FootprintTimeouts, timeout => Assert.Equal(0, timeout));
        Assert.Equal(CleanupMaintenanceChoices.Shrinks(afterRun) ? 0 : 1, await db.NumberAsync("SELECT COUNT(*) FROM sys.tables WHERE name = '_ch_cleanup_run'"));
    }

    [SkippableFact]
    public async Task AFailedRunRunsNoStepAfterTheCleanup()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{db.Child}] AFTER DELETE AS
            BEGIN
                THROW 51000, 'Synthetic cleanup failure', 1;
            END
            """);
        var recorder = new RecordingMaintenance();

        var result = await db.ExecuteAsync(await db.PlanAsync(db.Step(1, db.Child)), db.Profile() with { AfterRun = CleanupAfterRun.ShrinkRebuildShrink }, executor: db.Executor(maintenance: recorder));

        Assert.Equal(CleanupRunStatus.Failed, result.Status);
        Assert.Empty(recorder.Steps);
        Assert.Contains(result.Notes, note => note.Contains("did not run", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task ARunStoppedHalfwayIsClosedWhenTheLogIsNotSimple()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var plan = await db.PlanAsync(db.Step(1, db.Child));
        var breaking = db.Executor(journal: CleanupBreakingCall<ICleanupJournalRepository>.Over(db.Journal, nameof(ICleanupJournalRepository.CloseRunAsync), 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.ExecuteAsync(plan, executor: breaking));
        var run = (await db.Journal.ReadUnfinishedRunAsync(db.Session, db.Token))!.Value;
        try
        {
            await db.SqlAsync("ALTER DATABASE CURRENT SET RECOVERY FULL");

            var result = await db.ExecuteAsync(plan);

            Assert.Equal(CleanupRunStatus.LogNotSimple, result.Status);
            Assert.Equal(run, result.RunId);
            Assert.Null(await db.Journal.ReadUnfinishedRunAsync(db.Session, db.Token));
            Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_run WHERE Id = '{run}' AND Status = '{CleanupRunStatus.LogNotSimple}' AND FinishedOn IS NOT NULL"));
        }
        finally
        {
            await db.SqlAsync("ALTER DATABASE CURRENT SET RECOVERY SIMPLE");
        }
    }

    [SkippableFact]
    public async Task TheStepsAloneWaitForACleanupThatOwnsTheDatabase()
    {
        await using var db = await MatrixDatabase.OpenAsync();
        await using var holder = await new MsSqlCleanupSessionFactory().OpenAsync(db.ConnectionString, CancellationToken.None);
        await using var held = await new MsSqlCleanupSchemaRepository().TakeRunLockAsync(holder, TimeSpan.FromSeconds(1), null, CancellationToken.None);
        Assert.True(held.Held);
        var recorder = new RecordingMaintenance();

        var result = await MatrixDatabase.Executor(maintenance: recorder).MaintainAsync(db.ConnectionString, CleanupAfterRun.RebuildIndexes, CleanupBrokerChoice.Leave, _ => { }, CancellationToken.None);

        Assert.Equal(CleanupRunStatus.DatabaseBusy, result.Status);
        Assert.Empty(recorder.Steps);
    }

    [SkippableFact]
    public async Task ADryRunRunsNoStepAfterTheCleanup()
    {
        await using var db = await MatrixDatabase.OpenAsync();
        var (introspection, plan, profile) = await FillAsync(db);
        var recorder = new RecordingMaintenance();

        var result = await MatrixDatabase.Executor(maintenance: recorder).ExecuteAsync(db.ConnectionString, introspection, plan, profile with { AfterRun = CleanupAfterRun.ShrinkRebuildShrink, Broker = CleanupBrokerChoice.Reset }, true, false, false, CancellationToken.None);

        Assert.Equal(CleanupRunStatus.DryRun, result.Status);
        Assert.Empty(recorder.Steps);
    }

    [SkippableFact]
    public async Task ARefusedRunRunsNoStepAfterTheCleanup()
    {
        await using var db = await MatrixDatabase.OpenAsync();
        var (introspection, plan, profile) = await FillAsync(db);
        var recorder = new RecordingMaintenance();
        try
        {
            await db.SqlAsync("ALTER DATABASE CURRENT SET RECOVERY FULL");

            var result = await MatrixDatabase.Executor(maintenance: recorder).ExecuteAsync(db.ConnectionString, introspection, plan, profile with { AfterRun = CleanupAfterRun.ShrinkRebuildShrink }, false, false, false, CancellationToken.None);

            Assert.Equal(CleanupRunStatus.LogNotSimple, result.Status);
            Assert.Empty(recorder.Steps);
        }
        finally
        {
            await db.SqlAsync("ALTER DATABASE CURRENT SET RECOVERY SIMPLE");
        }
    }

    [SkippableFact]
    public async Task TheStepsAloneAreRefusedInFullRecovery()
    {
        await using var db = await MatrixDatabase.OpenAsync();
        var recorder = new RecordingMaintenance();
        try
        {
            await db.SqlAsync("ALTER DATABASE CURRENT SET RECOVERY FULL");

            var result = await MatrixDatabase.Executor(maintenance: recorder).MaintainAsync(db.ConnectionString, CleanupAfterRun.ShrinkRebuildShrink, CleanupBrokerChoice.Leave, _ => { }, CancellationToken.None);

            Assert.Equal(CleanupRunStatus.LogNotSimple, result.Status);
            Assert.Empty(recorder.Steps);
        }
        finally
        {
            await db.SqlAsync("ALTER DATABASE CURRENT SET RECOVERY SIMPLE");
        }
    }

    [SkippableFact]
    public async Task TheStepsAloneReportAPercentThatGrowsToTheEnd()
    {
        await using var db = await MatrixDatabase.OpenAsync();
        var recorder = new RecordingMaintenance();
        var percents = new List<double>();

        var result = await MatrixDatabase.Executor(maintenance: recorder).MaintainAsync(db.ConnectionString, CleanupAfterRun.ShrinkRebuildShrink, CleanupBrokerChoice.Leave, _ => { }, CancellationToken.None, percents.Add);

        Assert.Equal(CleanupRunStatus.Done, result.Status);
        Assert.Contains(percents, value => value is > 25 and < 50);
        Assert.Equal(percents.OrderBy(value => value), percents);
        Assert.Equal(100, percents[^1]);
    }

    [SkippableFact]
    public async Task ARunStoredWithoutTheOrphanCountStillCountsThem()
    {
        await using var db = await MatrixDatabase.OpenAsync();
        var (introspection, plan, profile) = await FillAsync(db);
        string json = System.Text.Json.JsonSerializer.Serialize(profile, CreatioHelper.Domain.Serialization.CleanupJournalJsonContext.Default.CleanupProfile);
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        node["CountOrphansAroundTheRun"] = false;
        var stored = System.Text.Json.JsonSerializer.Deserialize(node.ToJsonString(), CreatioHelper.Domain.Serialization.CleanupJournalJsonContext.Default.CleanupProfile)!;

        var result = await MatrixDatabase.Executor().ExecuteAsync(db.ConnectionString, introspection, plan, stored, false, false, false, CancellationToken.None);

        var orphans = Assert.Single(result.Invariants, invariant => invariant.Name.StartsWith("I3", StringComparison.Ordinal));
        Assert.EndsWith("after the run", orphans.Observed, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task TheRebuildTakesLargeFragmentedIndexesAndGoesOnPastOneThatFails()
    {
        await using var db = await MatrixDatabase.OpenAsync();
        try
        {
            await db.SqlAsync(FragmentedTable("ChRebuildSmall", 100));
            await db.SqlAsync(FragmentedTable("ChRebuildLocked", 12000));
            await db.SqlAsync(FragmentedTable("ChRebuildLarge", 20000));
            await using var holder = new SqlConnection(db.ConnectionString);
            await holder.OpenAsync();
            SqlTransaction? hold = null;
            var lines = new List<string>();
            await using var session = await new MsSqlCleanupSessionFactory().OpenAsync(db.ConnectionString, CancellationToken.None);
            var rebuild = await new MsSqlCleanupMaintenanceRepository().RebuildFragmentedIndexesAsync(session, line =>
            {
                lines.Add(line);
                if (line.Contains("to rebuild", StringComparison.Ordinal))
                {
                    hold = holder.BeginTransaction();
                    using var take = new SqlCommand("SELECT COUNT(*) FROM dbo.ChRebuildLocked WITH (TABLOCKX, HOLDLOCK)", holder, hold);
                    take.ExecuteScalar();
                }
                else if (line.Contains("ChRebuildLocked", StringComparison.Ordinal) && line.Contains("not rebuilt", StringComparison.Ordinal))
                {
                    hold?.Rollback();
                }
            }, cancellationToken: CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(5));

            Assert.Equal(1, rebuild.Rebuilt);
            Assert.Contains(rebuild.Failures, failure => failure.Contains("ChRebuildLocked", StringComparison.Ordinal));
            Assert.Contains(lines, line => line.Contains("ChRebuildLarge", StringComparison.Ordinal) && !line.Contains("not rebuilt", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, line => line.Contains("ChRebuildSmall", StringComparison.Ordinal));
        }
        finally
        {
            await db.SqlAsync("DROP TABLE IF EXISTS dbo.ChRebuildSmall; DROP TABLE IF EXISTS dbo.ChRebuildLocked; DROP TABLE IF EXISTS dbo.ChRebuildLarge;");
        }
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AResetRemovesEveryConversationAndKeepsTheBrokerAsItWas(bool enabled)
    {
        await using var db = await MatrixDatabase.OpenAsync();
        try
        {
            await MakeConversationsAsync(db, dead: 50, live: 3);
            if (!enabled)
            {
                await db.SqlAsync("ALTER DATABASE CURRENT SET DISABLE_BROKER WITH ROLLBACK IMMEDIATE");
            }

            await using var session = await new MsSqlCleanupSessionFactory().OpenAsync(db.ConnectionString, CancellationToken.None);
            await new MsSqlCleanupMaintenanceRepository().ResetBrokerAsync(session, CancellationToken.None);

            Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.conversation_endpoints"));
            Assert.Equal(enabled ? 1 : 0, await db.NumberAsync("SELECT CAST(is_broker_enabled AS int) FROM sys.databases WHERE database_id = DB_ID()"));
            var footprint = await new MsSqlCleanupMaintenanceRepository().ReadBrokerFootprintAsync(session, 30, CancellationToken.None);
            Assert.Equal(["sysconvgroup", "sysdercv", "sysdesend", "sysxmitqueue"], footprint.Tables.Select(table => table.Name).ToArray());
        }
        finally
        {
            await DropConversationsAsync(db);
        }
    }

    [SkippableFact]
    public async Task ClosingDeadConversationsLeavesTheLiveOnes()
    {
        await using var db = await MatrixDatabase.OpenAsync();
        try
        {
            await MakeConversationsAsync(db, dead: 7000, live: 3);
            long liveBefore = await db.NumberAsync("SELECT COUNT(*) FROM sys.conversation_endpoints WHERE state NOT IN ('CD', 'DI', 'DO', 'ER')");
            Assert.True(liveBefore > 0);

            await using var session = await new MsSqlCleanupSessionFactory().OpenAsync(db.ConnectionString, CancellationToken.None);
            var counts = await new MsSqlCleanupMaintenanceRepository().CountConversationsByStateAsync(session, CancellationToken.None);
            Assert.Equal(7000, counts.Where(count => count.Dead).Sum(count => count.Count));
            Assert.Equal(liveBefore, counts.Where(count => !count.Dead).Sum(count => count.Count));
            Assert.All(counts, count => Assert.False(count.State.Length <= 2, count.State));
            long closed = await new MsSqlCleanupMaintenanceRepository().CloseDeadConversationsAsync(session, _ => { }, CancellationToken.None);

            Assert.Equal(7000, closed);
            Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.conversation_endpoints WHERE state IN ('CD', 'DI', 'DO', 'ER')"));
            Assert.Equal(liveBefore, await db.NumberAsync("SELECT COUNT(*) FROM sys.conversation_endpoints WHERE state NOT IN ('CD', 'DI', 'DO', 'ER')"));
        }
        finally
        {
            await DropConversationsAsync(db);
        }
    }

    private static string FragmentedTable(string name, int rows)
    {
        return $"""
            DROP TABLE IF EXISTS dbo.{name};
            CREATE TABLE dbo.{name} (Id uniqueidentifier NOT NULL CONSTRAINT PK{name} PRIMARY KEY CLUSTERED, Body char(900) NOT NULL);
            DECLARE @batch int = 0;
            WHILE @batch < {rows / 100}
            BEGIN
                INSERT INTO dbo.{name} (Id, Body) SELECT TOP (100) NEWID(), 'x' FROM sys.all_objects;
                SET @batch += 1;
            END;
            """;
    }

    private static async Task MakeConversationsAsync(MatrixDatabase db, int dead, int live)
    {
        await DropConversationsAsync(db);
        await db.SqlAsync("ALTER DATABASE CURRENT SET ENABLE_BROKER WITH ROLLBACK IMMEDIATE");
        await db.SqlAsync("""
            CREATE QUEUE dbo.ChSenderQueue;
            CREATE QUEUE dbo.ChTargetQueue;
            CREATE SERVICE ChSenderService ON QUEUE dbo.ChSenderQueue ([DEFAULT]);
            CREATE SERVICE ChTargetService ON QUEUE dbo.ChTargetQueue ([DEFAULT]);
            """);
        await db.SqlAsync($"""
            DECLARE @i int = 0, @h uniqueidentifier;
            WHILE @i < {dead}
            BEGIN
                BEGIN DIALOG CONVERSATION @h FROM SERVICE ChSenderService TO SERVICE 'ChTargetService' WITH ENCRYPTION = OFF;
                SEND ON CONVERSATION @h (0x01);
                END CONVERSATION @h;
                SET @i += 1;
            END;
            SET @i = 0;
            WHILE @i < {live}
            BEGIN
                BEGIN DIALOG CONVERSATION @h FROM SERVICE ChSenderService TO SERVICE 'ChTargetService' WITH ENCRYPTION = OFF;
                SEND ON CONVERSATION @h (0x01);
                SET @i += 1;
            END;
            """);
    }

    private static async Task DropConversationsAsync(MatrixDatabase db)
    {
        await db.SqlAsync("""
            DECLARE @h uniqueidentifier;
            WHILE EXISTS (SELECT 1 FROM sys.conversation_endpoints)
            BEGIN
                SELECT TOP (1) @h = conversation_handle FROM sys.conversation_endpoints;
                END CONVERSATION @h WITH CLEANUP;
            END;
            IF EXISTS (SELECT 1 FROM sys.services WHERE name = 'ChSenderService') DROP SERVICE ChSenderService;
            IF EXISTS (SELECT 1 FROM sys.services WHERE name = 'ChTargetService') DROP SERVICE ChTargetService;
            IF OBJECT_ID('dbo.ChSenderQueue') IS NOT NULL DROP QUEUE dbo.ChSenderQueue;
            IF OBJECT_ID('dbo.ChTargetQueue') IS NOT NULL DROP QUEUE dbo.ChTargetQueue;
            """);
    }

    private static async Task<(SchemaIntrospectionResult, CleanupPlan, CleanupProfile)> FillAsync(MatrixDatabase db)
    {
        var settings = CleanupMatrixSettings.Sets[0];
        var rows = MatrixSchema.Rows(settings.Beside);
        await db.FillAsync(rows);
        var profile = settings.Profile(rows);
        var (introspection, plan) = await db.PlanAsync(profile);
        return (introspection, plan, profile);
    }

    private sealed class RecordingMaintenance : ICleanupMaintenanceRepository
    {
        private readonly MsSqlCleanupMaintenanceRepository _inner = new();

        public List<string> Steps { get; } = [];

        public List<bool> JournalAtShrink { get; } = [];

        public List<int> FootprintTimeouts { get; } = [];

        public Task<IReadOnlyList<CleanupDatabaseFile>> ReadFilesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
        {
            return _inner.ReadFilesAsync(session, cancellationToken);
        }

        public async Task<IReadOnlyList<string>> ShrinkFilesAsync(ICleanupDbSession session, Action<string> report, Action<int, int>? fileStarted = null, CancellationToken cancellationToken = default)
        {
            Steps.Add("shrink");
            JournalAtShrink.Add(await new MsSqlCleanupJournalRepository().JournalExistsAsync(session, cancellationToken));
            fileStarted?.Invoke(0, 2);
            fileStarted?.Invoke(1, 2);
            return [];
        }

        public Task<CleanupIndexRebuild> RebuildFragmentedIndexesAsync(ICleanupDbSession session, Action<string> report, Action<double>? done = null, CancellationToken cancellationToken = default)
        {
            Steps.Add("rebuild");
            done?.Invoke(0.5);
            done?.Invoke(1);
            return Task.FromResult(new CleanupIndexRebuild(0, 0, []));
        }

        public Task<CleanupBrokerFootprint> ReadBrokerFootprintAsync(ICleanupDbSession session, int commandTimeout, CancellationToken cancellationToken = default)
        {
            Steps.Add("broker");
            FootprintTimeouts.Add(commandTimeout);
            return _inner.ReadBrokerFootprintAsync(session, commandTimeout, cancellationToken);
        }

        public Task<IReadOnlyList<CleanupConversationCount>> CountConversationsByStateAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
        {
            return _inner.CountConversationsByStateAsync(session, cancellationToken);
        }

        public Task ResetBrokerAsync(ICleanupDbSession session, CancellationToken cancellationToken = default)
        {
            Steps.Add("reset");
            return Task.CompletedTask;
        }

        public Task<long> CloseDeadConversationsAsync(ICleanupDbSession session, Action<long> progress, CancellationToken cancellationToken = default)
        {
            Steps.Add("close-dead");
            return Task.FromResult(0L);
        }
    }
}
