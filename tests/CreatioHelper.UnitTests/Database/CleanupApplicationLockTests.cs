using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupApplicationLockTests
{
    [SkippableFact]
    public async Task AStoppedRunContinuesImmediatelyWithAFreshHeartbeat()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var plan = await db.PlanAsync(db.Step(1, db.Child));
        var breaking = db.Executor(journal: CleanupBreakingCall<ICleanupJournalRepository>.Over(db.Journal, nameof(ICleanupJournalRepository.CloseRunAsync), 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.ExecuteAsync(plan, executor: breaking));
        var run = (await db.Journal.ReadUnfinishedRunAsync(db.Session, db.Token))!.Value;
        await db.Journal.SetPhaseAsync(db.Session, run, "interrupted", db.Token);

        var result = await db.ExecuteAsync(plan);

        Assert.Equal(run, result.RunId);
        Assert.Equal(CleanupRunStatus.Done, result.Status);
        Assert.Null(await db.Journal.ReadUnfinishedRunAsync(db.Session, db.Token));
    }

    [SkippableFact]
    public async Task AFailedKeyRestorationLeavesTheRunOpenButNotAlive()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var plan = await db.PlanAsync(db.Step(1, db.Child));
        var run = Guid.NewGuid();
        await db.Journal.InsertRunAsync(db.Session, run, plan, db.Profile(), false, db.Token);
        await db.Journal.InsertStepsAsync(db.Session, run, plan, db.Token);
        string key = (string)(await db.ScalarAsync($"SELECT name FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('{db.Child}')"))!;
        await db.Journal.RecordSchemaChangeAsync(db.Session, run, db.Child + "." + key, CleanupSchemaChangeKind.KeyDropped,
            $"ALTER TABLE [{db.Child}] WITH CHECK ADD CONSTRAINT [{key}] FOREIGN KEY (ParentId) REFERENCES [{db.Parent}](Id);", db.Token);
        await db.SqlAsync($"ALTER TABLE [{db.Child}] DROP CONSTRAINT [{key}]; INSERT INTO [{db.Child}] (Id, Number, ParentId) VALUES (NEWID(), 999, NEWID());");

        string refusal = await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token);

        Assert.Contains(key, refusal, StringComparison.Ordinal);
        Assert.Contains("Run cleanup", refusal, StringComparison.Ordinal);
        Assert.Contains("conflicting references", refusal, StringComparison.Ordinal);
        Assert.Equal(run, await db.Journal.ReadUnfinishedRunAsync(db.Session, db.Token));
        Assert.Equal(1, await db.Journal.CountPendingSchemaChangesAsync(db.Session, run, db.Token));
        Assert.False(await db.Journal.IsRunAliveAsync(db.Session, run, db.Token));
        Assert.False((await db.Journal.ReadProgressAsync(db.Session, 0, db.Token)).RunIsAlive);
        await db.SqlAsync($"DELETE FROM [{db.Child}] WHERE Number = 999;");
        Assert.Contains("closed as cancelled", await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token), StringComparison.Ordinal);
        Assert.False(await db.Journal.IsRunAliveAsync(db.Session, run, db.Token));
    }

    [SkippableFact]
    public async Task ActivityFollowsTheLockRegardlessOfHeartbeatAge()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var plan = await db.PlanAsync(db.Step(1, db.Child));
        var run = Guid.NewGuid();
        await db.Journal.InsertRunAsync(db.Session, run, plan, db.Profile(), false, db.Token);
        await db.Journal.InsertStepsAsync(db.Session, run, plan, db.Token);
        await db.Journal.SetPhaseAsync(db.Session, run, "putting the schema back", db.Token);
        Assert.False(await db.Journal.IsRunAliveAsync(db.Session, run, db.Token));
        Assert.False((await db.Journal.ReadProgressAsync(db.Session, 0, db.Token)).RunIsAlive);

        await using var owner = await MsSqlCleanupSession.OpenAsync(db.ConnectionString, db.Token);
        await using (var ownership = await CleanupDatabaseLock.TakeAsync(owner, TimeSpan.Zero, db.Token))
        {
            Assert.True(ownership.Held);
            await db.SqlAsync($"UPDATE _ch_cleanup_run SET HeartbeatOn = DATEADD(hour, -1, SYSDATETIME()) WHERE Id = '{run}'");
            Assert.True(await db.Journal.IsRunAliveAsync(db.Session, run, db.Token));
            Assert.True((await db.Journal.ReadProgressAsync(db.Session, 0, db.Token)).RunIsAlive);
            var refused = await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token);
            Assert.Contains("holds the cleanup lock", refused, StringComparison.Ordinal);
        }
        Assert.False(await db.Journal.IsRunAliveAsync(db.Session, run, db.Token));
        Assert.False((await db.Journal.ReadProgressAsync(db.Session, 0, db.Token)).RunIsAlive);
    }
}
