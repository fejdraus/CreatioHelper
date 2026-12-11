using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;

namespace CreatioHelper.Tests.Live;

[Collection("live mssql")]
public class CleanupJournalLiveTests
{
    private const string Variable = "CREATIOHELPER_LIVE_MSSQL";

    private static string Probe => Environment.GetEnvironmentVariable(Variable) ?? string.Empty;

    private static void SkipWithoutADatabase()
    {
        Skip.If(string.IsNullOrWhiteSpace(Probe), $"Set {Variable} to a throwaway MS SQL database to run the live cleanup journal checks.");
    }

    private const string ThrowawayPrefix = "ch_probe_";

    private static async Task RefuseAnythingButAThrowawayAsync()
    {
        SkipWithoutADatabase();

        string database = new SqlConnectionStringBuilder(MsSqlConnectionStrings.Normalize(Probe)).InitialCatalog;
        if (!database.StartsWith(ThrowawayPrefix, StringComparison.Ordinal))
        {
            Assert.Fail($"{Variable} points at a database whose name does not begin with {ThrowawayPrefix}. These checks empty the cleanup journal and drop its tables, so they refuse any other name: create one, point the variable at it, and drop it afterwards. The name is the gate because sys.tables shows only what the login may see, so an empty-looking database can still hold data.");
        }

        int foreign = await CountAsync("SELECT COUNT(*) FROM sys.tables WHERE name NOT LIKE '[_]ch[_]cleanup[_]%'");
        if (foreign > 0)
        {
            Assert.Fail($"{Variable} points at a database that holds {foreign} table(s) of its own. Point the variable at a database created for this run alone.");
        }

        await RunSqlAsync(@"
DECLARE @sql nvarchar(max) = N'';
SELECT @sql = @sql + N'DROP TABLE ' + QUOTENAME(name) + N';'
FROM sys.tables WHERE name LIKE '[_]ch[_]cleanup[_]%';
EXEC sp_executesql @sql;");
    }

    [SkippableFact]
    public async Task TheTriggerNameSurvivesTheJournal()
    {
        await RefuseAnythingButAThrowawayAsync();
        var journal = new MsSqlCleanupJournalRepository();
        var factory = new MsSqlCleanupSessionFactory();
        await using var session = await factory.OpenAsync(Probe, CancellationToken.None);
        await journal.EnsureJournalAsync(session, CancellationToken.None);
        await journal.EnsureResumeColumnsAsync(session, CancellationToken.None);
        await journal.EnsureProgressColumnsAsync(session, CancellationToken.None);

        var runId = Guid.NewGuid();
        int stored = await journal.StorePlanOnlyAsync(session, runId, PlanWithATrigger(), Profile(), CancellationToken.None);
        Assert.Equal(1, stored);

        var state = await journal.ReadPlanOfRunAsync(session, runId, CancellationToken.None);

        Assert.NotNull(state);
        Assert.Equal("TR_SysImage_Delete", state!.Plan.Steps[0].Trigger);
    }

    [SkippableFact]
    public async Task TheLockKeepsASecondOwnerOut()
    {
        await RefuseAnythingButAThrowawayAsync();
        await using var first = new SqlConnection(MsSqlConnectionStrings.Normalize(Probe));
        await first.OpenAsync();
        await using var second = new SqlConnection(MsSqlConnectionStrings.Normalize(Probe));
        await second.OpenAsync();

        await using (var mine = await CleanupDatabaseLock.TakeAsync(MsSqlCleanupSession.Wrap(first, first.ConnectionString), TimeSpan.FromSeconds(1), CancellationToken.None))
        {
            Assert.True(mine.Held);
            await using var theirs = await CleanupDatabaseLock.TakeAsync(MsSqlCleanupSession.Wrap(second, second.ConnectionString), TimeSpan.FromSeconds(1), CancellationToken.None);
            Assert.False(theirs.Held);
        }

        await using var afterRelease = await CleanupDatabaseLock.TakeAsync(MsSqlCleanupSession.Wrap(second, second.ConnectionString), TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.True(afterRelease.Held);
    }

    [SkippableFact]
    public async Task AFailedSaveLeavesTheStoredPlanWhereItWas()
    {
        await RefuseAnythingButAThrowawayAsync();
        var journal = new MsSqlCleanupJournalRepository();
        var factory = new MsSqlCleanupSessionFactory();
        await using var session = await factory.OpenAsync(Probe, CancellationToken.None);
        await journal.EnsureJournalAsync(session, CancellationToken.None);
        await journal.EnsureResumeColumnsAsync(session, CancellationToken.None);
        await journal.EnsureProgressColumnsAsync(session, CancellationToken.None);

        var good = Guid.NewGuid();
        await journal.StorePlanOnlyAsync(session, good, PlanWithATrigger(), Profile(), CancellationToken.None);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            journal.StorePlanOnlyAsync(session, Guid.NewGuid(), PlanTooWideForTheTable(), Profile(), CancellationToken.None));

        var kept = await journal.ReadPlanOfRunAsync(session, good, CancellationToken.None);

        Assert.NotNull(kept);
        Assert.Equal("TR_SysImage_Delete", kept!.Plan.Steps[0].Trigger);
    }

    [SkippableFact]
    public async Task RemovalRefusesWhileARevertScriptIsStillWaiting()
    {
        await RefuseAnythingButAThrowawayAsync();
        var journal = new MsSqlCleanupJournalRepository();
        var factory = new MsSqlCleanupSessionFactory();
        await using (var session = await factory.OpenAsync(Probe, CancellationToken.None))
        {
            await journal.EnsureJournalAsync(session, CancellationToken.None);
        }

        await RunSqlAsync(@"
DELETE FROM _ch_cleanup_schema_change;
INSERT INTO _ch_cleanup_schema_change (Id, RunId, ObjectName, ChangeKind, AppliedOn, RevertedOn, RevertScript)
VALUES (NEWID(), NEWID(), 'IX_Contact_Name', 'index', SYSDATETIME(), NULL, 'CREATE INDEX IX_Contact_Name ON Contact (Name);');
DROP TABLE _ch_cleanup_run;");

        var outcome = await new MsSqlCleanupExecutor().RemoveOwnTablesAsync(Probe, CancellationToken.None);

        Assert.False(outcome.Removed, outcome.Note);
        Assert.Contains("waiting to be put back", outcome.Note);
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM sys.tables WHERE name = '_ch_cleanup_schema_change'"));
    }

    [SkippableFact]
    public async Task LoadingAPlanPrefersTheRunThatIsStillOpen()
    {
        await RefuseAnythingButAThrowawayAsync();
        var journal = new MsSqlCleanupJournalRepository();
        var factory = new MsSqlCleanupSessionFactory();
        var interrupted = Guid.NewGuid();
        await using (var session = await factory.OpenAsync(Probe, CancellationToken.None))
        {
            await journal.EnsureJournalAsync(session, CancellationToken.None);
            await journal.EnsureResumeColumnsAsync(session, CancellationToken.None);
            await journal.EnsureProgressColumnsAsync(session, CancellationToken.None);
            await journal.StorePlanOnlyAsync(session, interrupted, PlanOf("SysImage", "TR_SysImage_Delete"), Profile(), CancellationToken.None);
        }

        await RunSqlAsync($@"
UPDATE _ch_cleanup_run
SET Status = 'running', FinishedOn = NULL, StartedOn = DATEADD(minute, -10, SYSDATETIME())
WHERE Id = '{interrupted}';");

        await using (var session = await factory.OpenAsync(Probe, CancellationToken.None))
        {
            await journal.StorePlanOnlyAsync(session, Guid.NewGuid(), PlanOf("Contact", "TR_Contact_Delete"), Profile(), CancellationToken.None);
        }

        var loaded = await new MsSqlCleanupExecutor().ReadLastPlanAsync(Probe, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(interrupted, loaded!.RunId);
        Assert.True(loaded.StillOpen, "the run with no FinishedOn is the one the cleanup will continue, so it is the one Load plan must show");
        Assert.Equal("SysImage", loaded.Plan.Steps[0].Table);
    }

    private static async Task RunSqlAsync(string sql)
    {
        await using var connection = new SqlConnection(MsSqlConnectionStrings.Normalize(Probe));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> CountAsync(string sql)
    {
        await using var connection = new SqlConnection(MsSqlConnectionStrings.Normalize(Probe));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }
    private static CleanupPlan PlanWithATrigger()
    {
        return PlanOf("SysImage", "TR_SysImage_Delete");
    }

    private static CleanupPlan PlanTooWideForTheTable()
    {
        return PlanOf(new string('x', 200), "TR_Whatever");
    }

    private static CleanupPlan PlanOf(string table, string trigger)
    {
        return new CleanupPlan(
            "probe",
            "live",
            DateTimeOffset.Now,
            "fingerprint",
            new List<string> { "Contact" },
            new List<string>(),
            new List<CleanupPlanStep>
            {
                new(1, table, CleanupTableClass.Business, CleanupAction.ReverseGarbageCollect, CleanupStrategy.SingleStatement,
                    "ImageId", "SysImage", 10, 1, 0, false, null, null, null, "live probe", trigger)
            },
            new List<CleanupTriggerDecision>(),
            new List<string>(),
            new List<string>());
    }

    private static CleanupProfile Profile()
    {
        return new CleanupProfile(
            "live",
            new List<string> { "Contact" },
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, CleanupTableOverride>(),
            false,
            false,
            false,
            0,
            0,
            0);
    }
}

