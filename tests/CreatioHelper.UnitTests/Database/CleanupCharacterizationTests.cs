using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupCharacterizationTests
{
    [SkippableTheory]
    [InlineData(false, 7)]
    [InlineData(false, 20003)]
    [InlineData(true, 7)]
    [InlineData(true, 20003)]
    public async Task ReleaseKeptLinkChangesOnlyEligibleRowsAndReturnsActualBatchCounts(bool nullable, int count)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(nullable);
        await db.SeedChildrenAsync(count);
        await db.PrepareReleaseSetsAsync(!nullable);
        await db.CreateUpdateAuditAsync();
        string? replacement = nullable ? null : ((Guid)(await db.ScalarAsync($"SELECT Id FROM [{db.Parent}] WHERE Number = 2"))!).ToString();

        long total = 0;
        var batches = new List<long>();
        for (int attempt = 0; attempt < 4; attempt++)
        {
            long changed = await db.Sets.ReleaseKeptLinkAsync(db.Session, db.Child, "ParentId", db.Parent, replacement, 20000, db.Token);
            batches.Add(changed);
            total += changed;
            if (changed == 0)
            {
                break;
            }
        }

        Assert.Equal(count, total);
        Assert.Equal(count > 20000 ? new long[] { 20000, 3, 0 } : new long[] { count, 0 }, batches);
        string predicate = nullable ? "c.ParentId IS NULL" : $"c.ParentId = '{replacement}'";
        Assert.Equal(count, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] c WHERE Number > 0 AND {predicate}"));
        Assert.Equal(count, await db.NumberAsync($"SELECT SUM(Changed) FROM [{db.Audit}]"));
        Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] c JOIN [{db.Parent}] p ON p.Id = c.ParentId WHERE c.Number = -p.Number"));
    }

    [SkippableFact]
    public async Task SessionIdMatchesTheLiveConnectionAndNoRollbackIsReportedWhileItWorksNormally()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();

        int sessionId = await db.Schema.ReadSessionIdAsync(db.Session, db.Token);

        Assert.Equal(await db.NumberAsync("SELECT @@SPID"), sessionId);
        Assert.Null(await db.Schema.ReadRollbackProgressAsync(db.Session, sessionId, db.Token));
        Assert.Null(await db.Schema.ReadRollbackProgressAsync(db.Session, 0, db.Token));
    }

    [SkippableFact]
    public async Task ExecutorReleasesEveryDateKeptLinkAcrossBatchesBeforeDeletingParents()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(20003);
        await db.CreateUpdateAuditAsync();
        await db.CreatePhaseAuditAsync();
        var filter = new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2024, 1, 1));
        var child = db.Step(1, db.Child, CleanupAction.DeleteLinkedRows) with { RowFilter = filter, HasCreatedOnColumn = true };
        var parent = db.Step(2, db.Parent) with { RowFilter = filter, HasCreatedOnColumn = true };

        var result = await db.ExecuteAsync(await db.PlanAsync(child, parent));

        Assert.Equal("done", result.Status);
        Assert.Equal(2, result.RowsAffected);
        Assert.Equal(20003, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE Number > 0 AND ParentId IS NULL"));
        Assert.Equal(20005, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}] WHERE Number = 1"));
        Assert.Equal(2, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
        Assert.Equal(20003, await db.NumberAsync($"SELECT SUM(Changed) FROM [{db.Audit}]"));
        Assert.Equal(2, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Audit}] WHERE Changed > 0"));
        Assert.Contains(result.Notes, note => note.StartsWith($"{20003:N0} link(s) of held back rows were released", StringComparison.Ordinal));
        Assert.Equal(2, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Phases}] WHERE Phase LIKE 'releasing links of kept rows before deleting {db.Parent}: {db.Child}.ParentId, %'"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Phases}] WHERE Phase LIKE 'releasing%' AND Ordinal < (SELECT MIN(Ordinal) FROM [{db.Phases}] WHERE Phase = '')"));
    }

    [SkippableFact]
    public async Task CreatingAWorkingSetEmptiesAnExistingOneWithoutLoggingEveryRow()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(20003);
        await db.Sets.CreateSetAsync(db.Session, CleanupSetKind.Keep, db.Child, db.Token);
        await db.SqlAsync($"INSERT INTO [_ch_keep_{db.Child}] SELECT Id FROM [{db.Child}]");
        Assert.Equal(20006, await db.NumberAsync($"SELECT COUNT(*) FROM [_ch_keep_{db.Child}]"));
        long before = await db.NumberAsync("SELECT COUNT_BIG(*) FROM sys.fn_dblog(NULL, NULL)");

        await db.Sets.CreateSetAsync(db.Session, CleanupSetKind.Keep, db.Child, db.Token);

        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [_ch_keep_{db.Child}]"));
        Assert.True(await db.NumberAsync("SELECT COUNT_BIG(*) FROM sys.fn_dblog(NULL, NULL)") - before < 20006,
            "emptying a working set wrote a log record for every row it held");
    }

    [SkippableFact]
    public async Task TurningOffTheOrphanCountSaysSoInsteadOfClaimingTheCheckPassed()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        var plan = await db.PlanAsync(db.Step(1, db.Child, CleanupAction.DeleteLinkedRows), db.Step(2, db.Parent));

        var counted = await db.ExecuteAsync(plan);

        var orphanCheck = counted.Invariants.Single(i => i.Name.StartsWith("I3", StringComparison.Ordinal));
        Assert.Contains("orphan rows do not grow", orphanCheck.Expectation, StringComparison.Ordinal);
        Assert.DoesNotContain(counted.Notes, note => note.Contains("does not count the rows left pointing at nothing", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task ARunWithTheOrphanCountOffReportsItAsNotCheckedAndDeletesTheSameRows()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        var plan = await db.PlanAsync(db.Step(1, db.Child, CleanupAction.DeleteLinkedRows), db.Step(2, db.Parent));

        var result = await db.ExecuteAsync(plan, db.Profile() with { CountOrphansAroundTheRun = false });

        Assert.Equal("done", result.Status);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        var orphanCheck = result.Invariants.Single(i => i.Name.StartsWith("I3", StringComparison.Ordinal));
        Assert.Contains("not checked", orphanCheck.Expectation, StringComparison.Ordinal);
        Assert.Equal("not counted", orphanCheck.Observed);
        Assert.Contains(result.Notes, note => note.Contains("does not count the rows left pointing at nothing", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task ATableNothingPointsAtIsEmptiedInOneOperationInsteadOfBatches()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(20003);
        await db.SqlAsync($"ALTER TABLE [{db.Child}] DROP CONSTRAINT [{await db.ForeignKeyNameAsync()}]");
        await db.CreateUpdateAuditAsync();
        var plan = await db.PlanAsync(db.Step(1, db.Child) with { Strategy = CleanupStrategy.Truncate });

        var result = await db.ExecuteAsync(plan, nullable: false);

        Assert.Equal("done", result.Status);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(20006, result.RowsAffected);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Audit}]"));
        Assert.Equal("emptied in one operation", (string?)await db.ScalarAsync(
            $"SELECT TOP (1) Message FROM _ch_cleanup_step WHERE TableName = '{db.Child}' AND Message IS NOT NULL"));
    }

    [SkippableFact]
    public async Task ATableSomethingPointsAtIsStillEmptiedInBatches()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        var plan = await db.PlanAsync(db.Step(1, db.Parent) with { Strategy = CleanupStrategy.Truncate });

        var result = await db.ExecuteAsync(plan);

        Assert.Equal("done", result.Status);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
        Assert.Null(await db.ScalarAsync(
            $"SELECT TOP (1) Message FROM _ch_cleanup_step WHERE TableName = '{db.Parent}' AND Message = 'emptied in one operation'"));
    }

    [SkippableFact]
    public async Task ExecutorKeepsTheNewestRowsItWasAskedForAndDeletesTheRest()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        await db.SqlAsync($"""
            UPDATE [{db.Child}] SET CreatedOn = DATEADD(day, Number, '20200101') WHERE Number > 0;
            UPDATE [{db.Child}] SET CreatedOn = '20190101' WHERE Number < 0;
            """);
        var child = db.Step(1, db.Child, CleanupAction.DeleteLinkedRows)
            with { RowFilter = new CleanupRowFilter(CleanupDateOperator.None, null, null, false, 3), HasCreatedOnColumn = true };
        var parent = db.Step(2, db.Parent);

        var result = await db.ExecuteAsync(await db.PlanAsync(child, parent));

        Assert.Equal("done", result.Status);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
        Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal("5,6,7", (string?)await db.ScalarAsync($"SELECT STRING_AGG(CONVERT(nvarchar(10), Number), ',') WITHIN GROUP (ORDER BY Number) FROM [{db.Child}]"));
        Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE ParentId IS NULL"));
        Assert.Contains(result.Notes, note => note.Contains("they keep their place but not their data", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task ExecutorCarriesOnInsideThePreparationAndDoesNotMarkTheSameTableTwice()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        await db.CreatePhaseAuditAsync();
        await db.Sets.CreateSetAsync(db.Session, CleanupSetKind.Pending, db.Child, db.Token);
        await db.SqlAsync($"INSERT INTO [{db.Audit}] (Changed, RunStatus) VALUES (0, 'trip');");
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [_ch_pnd_{db.Child}] AFTER INSERT AS
            BEGIN
                IF EXISTS (SELECT 1 FROM [{db.Audit}] WHERE RunStatus = 'trip')
                BEGIN
                    THROW 51000, 'preparation stopped on purpose', 1;
                END
            END
            """);
        var plan = await db.PlanAsync(db.Step(1, db.Child, CleanupAction.DeleteLinkedRows), db.Step(2, db.Parent));

        await Assert.ThrowsAnyAsync<Exception>(() => db.ExecuteAsync(plan));

        Assert.Equal(2, await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_materialized WHERE Stage = 'delete'"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Phases}] WHERE Phase LIKE 'marking rows to delete: {db.Parent},%'"));
        Guid stopped = (Guid)(await db.ScalarAsync("SELECT Id FROM _ch_cleanup_run WHERE FinishedOn IS NULL"))!;

        await db.SqlAsync($"UPDATE [{db.Audit}] SET RunStatus = 'pass'; DELETE FROM [{db.Phases}];");
        var result = await db.ExecuteAsync(plan);

        Assert.Equal("done", result.Status);
        Assert.Equal(stopped, result.RunId);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Phases}] WHERE Phase LIKE 'marking rows to delete:%'"));
        Assert.Equal(2, await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_materialized WHERE Stage = 'delete'"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Contains(result.Notes, note => note.Contains($"carries on inside the preparation of run {stopped}", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task AResumedRunDeletesTheRowsTheStoppedOneHadMarkedButNotYetMoved()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        await db.Sets.CreateSetAsync(db.Session, CleanupSetKind.Pending, db.Child, db.Token);
        await db.SqlAsync($"INSERT INTO [{db.Audit}] (Changed, RunStatus) VALUES (0, 'trip');");
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [_ch_pnd_{db.Child}] AFTER INSERT AS
            BEGIN
                IF EXISTS (SELECT 1 FROM [{db.Audit}] WHERE RunStatus = 'trip')
                BEGIN
                    THROW 51000, 'preparation stopped on purpose', 1;
                END
            END
            """);
        var budget = new CleanupRowFilter(CleanupDateOperator.None, null, 1);
        var plan = await db.PlanAsync(
            db.Step(1, db.Child, CleanupAction.DeleteLinkedRows),
            db.Step(2, db.Parent) with { RowFilter = budget, HasCreatedOnColumn = true });

        await Assert.ThrowsAnyAsync<Exception>(() => db.ExecuteAsync(plan));

        await db.SqlAsync($"""
            UPDATE [{db.Audit}] SET RunStatus = 'pass';
            INSERT INTO [_ch_pnd_{db.Parent}] (Id) SELECT Id FROM [{db.Parent}] WHERE Number = 2
            AND NOT EXISTS (SELECT 1 FROM [_ch_pnd_{db.Parent}] q WHERE q.Id = [{db.Parent}].Id)
            AND NOT EXISTS (SELECT 1 FROM [_ch_del_{db.Parent}] d WHERE d.Id = [{db.Parent}].Id);
            """);
        var result = await db.ExecuteAsync(plan);

        Assert.Equal("done", result.Status);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}] WHERE Number = 2"));
    }

    [SkippableFact]
    public async Task ExecutorRefusesWhenTheRecordEveryReleasedLinkMovesToIsDeletedByTheSamePlan()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "Account");
        await db.SeedChildrenAsync(7);
        db.OwnCompany = (Guid)(await db.ScalarAsync($"SELECT Id FROM [{db.Parent}] WHERE Number = 1"))!;
        var filter = new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2024, 1, 1));
        var child = db.Step(1, db.Child, CleanupAction.DeleteLinkedRows) with { RowFilter = filter, HasCreatedOnColumn = true };
        var parent = db.Step(2, db.Parent) with { RowFilter = filter, HasCreatedOnColumn = true };

        var result = await db.ExecuteAsync(await db.PlanAsync(child, parent));

        Assert.Equal("keep-conflict", result.Status);
        Assert.Equal(0, result.RowsAffected);
        Assert.Equal(7 + 3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
        Assert.Contains(result.Notes, note => note.Contains(db.OwnCompany.Value.ToString(), StringComparison.OrdinalIgnoreCase)
            && note.Contains("is itself marked for deletion by this plan", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task ExecutorRunsWhenTheRepointTargetIsMarkedButKeptWithItsDataDropped()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "Account");
        await db.SeedChildrenAsync(7);
        db.OwnCompany = (Guid)(await db.ScalarAsync($"SELECT Id FROM [{db.Parent}] WHERE Number = 1"))!;
        var dropData = new Dictionary<string, IReadOnlyList<string>> { [db.Parent] = new[] { db.OwnCompany.Value.ToString() } };
        var filter = new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2024, 1, 1));
        var child = db.Step(1, db.Child, CleanupAction.DeleteLinkedRows) with { RowFilter = filter, HasCreatedOnColumn = true };
        var parent = db.Step(2, db.Parent) with { RowFilter = filter, HasCreatedOnColumn = true };

        var result = await db.ExecuteAsync(await db.PlanAsync(child, parent), db.Profile(dropData: dropData));

        Assert.Equal("done", result.Status);
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}] WHERE Id = '{db.OwnCompany}'"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE Number = -1"));
        Assert.DoesNotContain(result.Notes, note => note.Contains("is itself marked for deletion by this plan", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task ExecutorRefusesWhenTheDateConditionHoldsBackNearlyTheWholeTable()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(60000);
        var filter = new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2024, 1, 1));
        var child = db.Step(1, db.Child, CleanupAction.DeleteLinkedRows) with { RowFilter = filter, HasCreatedOnColumn = true };
        var parent = db.Step(2, db.Parent) with { RowFilter = filter, HasCreatedOnColumn = true };

        var result = await db.ExecuteAsync(await db.PlanAsync(child, parent));

        Assert.Equal("keep-conflict", result.Status);
        Assert.Equal(60000 + 3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(60000, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE ParentId IS NOT NULL AND Number > 0"));
        Assert.Contains(result.Notes, note => note.Contains($"the date condition on {db.Child} holds back ", StringComparison.Ordinal) && note.Contains("row(s) and marks only", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task ExecutorRefusesToDeleteARecordTheKeepListNamesInsteadOfGivingItUp()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(nullable: false);
        await db.SeedChildrenAsync(7);
        string kept = ((Guid)(await db.ScalarAsync($"SELECT TOP (1) Id FROM [{db.Child}] WHERE Number = 1"))!).ToString();
        var keep = new Dictionary<string, IReadOnlyList<string>> { [db.Child] = new[] { kept } };
        var child = db.Step(1, db.Child, CleanupAction.DeleteLinkedRows);
        var parent = db.Step(2, db.Parent);

        var plan = await db.PlanAsync(child, parent);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.ExecuteAsync(plan, db.Profile(keep), nullable: false));

        Assert.Contains("1 record(s) of " + db.Child + " that are on the keep list", error.Message, StringComparison.Ordinal);
        Assert.Contains("the opposite of what the keep list says", error.Message, StringComparison.Ordinal);
        Assert.Equal(7 + 3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
    }

    [SkippableFact]
    public async Task DeleteBatchHonorsBothTheKeepSetAndExplicitProtectedIds()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        await db.Sets.CreateSetAsync(db.Session, CleanupSetKind.Keep, db.Child, db.Token);
        await db.SqlAsync($"INSERT INTO [_ch_keep_{db.Child}] SELECT Id FROM [{db.Child}] WHERE Number = 1");
        string protectedId = ((Guid)(await db.ScalarAsync($"SELECT Id FROM [{db.Child}] WHERE Number = 2"))!).ToString();
        var scope = new CleanupKeepScope([protectedId], null);
        var batches = new List<long>();
        for (int attempt = 0; attempt < 5; attempt++)
        {
            await using var transaction = await db.Session.BeginTransactionAsync(db.Token);
            long changed = await db.Data.DeleteBatchAsync(db.Session, transaction, db.Child, scope, true, 3, db.Token);
            await transaction.CommitAsync(db.Token);
            batches.Add(changed);
            if (changed == 0)
            {
                break;
            }
        }

        Assert.Equal(new long[] { 3, 3, 2, 0 }, batches);
        Assert.Equal(2, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(2, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE Number IN (1,2)"));
    }

    [SkippableFact]
    public async Task DeleteBatchMatchingFilterRemovesAllMatchesAndLeavesOtherRows()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        var batches = new List<long>();
        for (int attempt = 0; attempt < 5; attempt++)
        {
            long changed = await db.Data.DeleteBatchMatchingFilterAsync(db.Session, db.Child, "WHERE t.Number > 0", 3, db.Token);
            batches.Add(changed);
            if (changed == 0)
            {
                break;
            }
        }

        Assert.Equal(new long[] { 3, 3, 1, 0 }, batches);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE Number > 0"));
        Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE Number < 0"));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutorKeepsProtectedRowsAndClosesTheSuccessfulRun(bool staged)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        string keptId = ((Guid)(await db.ScalarAsync($"SELECT Id FROM [{db.Child}] WHERE Number = 1"))!).ToString();
        var profile = db.Profile(new Dictionary<string, IReadOnlyList<string>> { [db.Child] = new[] { keptId } });
        if (!staged)
        {
            await db.Sets.CreateSetAsync(db.Session, CleanupSetKind.Keep, db.Child, db.Token);
            await db.SqlAsync($"INSERT INTO [_ch_keep_{db.Child}] (Id) VALUES ('{keptId}')");
        }

        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{db.Child}] AFTER DELETE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT INTO [{db.Audit}] (Changed, RunStatus)
                SELECT COUNT(*), (SELECT TOP (1) Status FROM _ch_cleanup_run ORDER BY StartedOn DESC) FROM deleted;
            END
            """);

        var result = await db.ExecuteAsync(await db.PlanAsync(db.Step(1, db.Child, staged: staged)), profile);

        Assert.Equal("done", result.Status);
        Assert.Equal(9, result.RowsAffected);
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(keptId, ((Guid)(await db.ScalarAsync($"SELECT Id FROM [{db.Child}]"))!).ToString());
        Assert.Equal(9, await db.NumberAsync($"SELECT SUM(Changed) FROM [{db.Audit}] WHERE RunStatus = 'running'"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_run WHERE Id = '{result.RunId}' AND Status = 'done' AND FinishedOn IS NOT NULL AND StepCount = 1 AND RowsAffected = 9"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_step WHERE RunId = '{result.RunId}' AND Status = 'done' AND AffectedRows = 9 AND StartedOn IS NOT NULL AND FinishedOn IS NOT NULL"));
    }

    [SkippableFact]
    public async Task JournalPersistsRunningPhaseAndStepCountersThenClosesDone()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var run = Guid.NewGuid();
        var plan = await db.PlanAsync(db.Step(1, db.Child), db.Step(2, db.Parent));
        await db.Journal.InsertRunAsync(db.Session, run, plan, db.Profile(), false, db.Token);
        await db.Journal.InsertStepsAsync(db.Session, run, plan, db.Token);
        await db.Journal.SetPhaseAsync(db.Session, run, "characterization phase", db.Token);
        await db.Journal.MarkStepAsync(db.Session, null, run, 1, "done", 7, 5, null, db.Token);
        await db.Journal.MarkStepAsync(db.Session, null, run, 2, "running", 3, 2, null, db.Token);

        var progress = await db.Journal.ReadProgressAsync(db.Session, 0, db.Token);

        Assert.True(progress.RunInProgress);
        Assert.Equal(run, progress.RunId);
        Assert.Equal("characterization phase", progress.Phase);
        Assert.Equal(1, progress.StepsFinished);
        Assert.Equal(2, progress.StepsTotal);
        Assert.Equal(7, progress.RowsAffected);
        Assert.Equal(2, progress.RecentSteps.Count);
        await db.Journal.CloseRunAsync(db.Session, run, "done", db.Token);
        Assert.False((await db.Journal.ReadProgressAsync(db.Session, 0, db.Token)).RunInProgress);
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_run WHERE Id = '{run}' AND Status = 'done' AND FinishedOn IS NOT NULL"));
    }

    [SkippableFact]
    public async Task ExecutorClosesAFailingDeleteAsFailedAndPreservesRows()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{db.Child}] AFTER DELETE AS
            BEGIN
                THROW 51000, 'Synthetic cleanup failure', 1;
            END
            """);

        var result = await db.ExecuteAsync(await db.PlanAsync(db.Step(1, db.Child)));

        Assert.Equal("failed", result.Status);
        Assert.Equal(10, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_run WHERE Id = '{result.RunId}' AND Status = 'failed' AND FinishedOn IS NOT NULL"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_step WHERE RunId = '{result.RunId}' AND Status = 'failed' AND AffectedRows = 0 AND Message LIKE '%Synthetic cleanup failure%' AND FinishedOn IS NOT NULL"));
    }

    [SkippableFact]
    public async Task CancellationRevertsAJournaledIndexRestore()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        await db.SqlAsync($"CREATE INDEX [{db.Index}] ON [{db.Child}] (ParentId); ALTER INDEX [{db.Index}] ON [{db.Child}] DISABLE;");
        var run = Guid.NewGuid();
        await db.Journal.InsertRunAsync(db.Session, run, await db.PlanAsync(db.Step(1, db.Child)), db.Profile(), false, db.Token);

        await db.Schema.EnableIndexAsync(db.Session, db.Child, db.Index, db.Token);
        await db.Journal.RecordSchemaChangeAsync(db.Session, run, db.Child + "." + db.Index, "index-restored",
            $"ALTER INDEX [{db.Index}] ON [{db.Child}] DISABLE;", db.Token);

        Assert.Equal(0, await db.NumberAsync($"SELECT is_disabled FROM sys.indexes WHERE object_id = OBJECT_ID('{db.Child}') AND name = '{db.Index}'"));
        Assert.Equal(1, await db.Journal.CountPendingSchemaChangesAsync(db.Session, run, db.Token));
        await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token);
        Assert.Equal(10, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(1, await db.NumberAsync($"SELECT is_disabled FROM sys.indexes WHERE object_id = OBJECT_ID('{db.Child}') AND name = '{db.Index}'"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_schema_change WHERE RunId = '{run}' AND ChangeKind = 'index-restored' AND AppliedOn IS NOT NULL AND RevertedOn IS NOT NULL"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_run WHERE Id = '{run}' AND Status = 'cancelled' AND FinishedOn IS NOT NULL"));
    }
    [SkippableFact]
    public async Task ExecutorHoldsAContentTriggerThenEnablesItAndRecordsTheRevert()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{db.Child}] AFTER DELETE AS
            BEGIN
                THROW 51000, 'Content trigger must be held', 1;
            END
            """);
        var collect = db.Step(2, db.Parent, CleanupAction.ReverseGarbageCollect) with
        {
            Column = "ParentId", ParentTable = db.Child, Trigger = db.Trigger
        };

        var result = await db.ExecuteAsync(await db.PlanAsync(db.Step(1, db.Child), collect));

        Assert.Equal("done", result.Status);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(0, await db.NumberAsync($"SELECT is_disabled FROM sys.triggers WHERE name = '{db.Trigger}'"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_schema_change WHERE RunId = '{result.RunId}' AND ChangeKind = 'trigger-held' AND AppliedOn IS NOT NULL AND RevertedOn IS NOT NULL"));
    }

    [SkippableFact]
    public async Task ClosedRunChangesRemainOnReadAndAreRevertedByTheNextCancellation()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.CreateUpdateAuditAsync();
        await db.SqlAsync($"CREATE INDEX [{db.Index}] ON [{db.Child}] (ParentId); ALTER TABLE [{db.Child}] DISABLE TRIGGER [{db.Trigger}];");
        var run = Guid.NewGuid();
        var plan = await db.PlanAsync(db.Step(1, db.Child));
        await db.Journal.InsertRunAsync(db.Session, run, plan, db.Profile(), false, db.Token);
        await db.Journal.InsertStepsAsync(db.Session, run, plan, db.Token);
        await db.Journal.RecordSchemaChangeAsync(db.Session, run, db.Child + "." + db.Index, "index-restored",
            $"ALTER INDEX [{db.Index}] ON [{db.Child}] DISABLE;", db.Token);
        await db.Journal.RecordSchemaChangeAsync(db.Session, run, db.Child + "." + db.Trigger, "trigger-held",
            $"ALTER TABLE [{db.Child}] ENABLE TRIGGER [{db.Trigger}];", db.Token);
        await db.Journal.CloseRunAsync(db.Session, run, "failed", db.Token);

        Assert.NotNull(await db.Executor().ReadLastPlanAsync(db.ConnectionString, db.Token));
        Assert.Equal(2, await db.Journal.CountPendingSchemaChangesAsync(db.Session, run, db.Token));
        await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token);

        Assert.Equal(0, await db.Journal.CountPendingSchemaChangesAsync(db.Session, run, db.Token));
        Assert.Equal(1, await db.NumberAsync($"SELECT is_disabled FROM sys.indexes WHERE object_id = OBJECT_ID('{db.Child}') AND name = '{db.Index}'"));
        Assert.Equal(0, await db.NumberAsync($"SELECT is_disabled FROM sys.triggers WHERE name = '{db.Trigger}'"));
        Assert.Equal(2, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_schema_change WHERE RunId = '{run}' AND RevertedOn IS NOT NULL"));
    }
}

