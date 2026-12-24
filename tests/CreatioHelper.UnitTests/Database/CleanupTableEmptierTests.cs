using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Application.Interfaces.Cleanup;
using Microsoft.Data.SqlClient;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupTableEmptierTests
{
    private const string Truncated = "emptied in one operation";
    private const string Carried = "emptied by carrying the surviving rows out and back";
    private const string Batched = "deleted in batches";

    [SkippableFact]
    public async Task RollsBackInsertSuspension()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"CREATE TRIGGER [{db.Trigger}] ON [{db.Parent}] AFTER INSERT AS INSERT INTO [{db.Audit}] (Changed) SELECT COUNT(*) FROM inserted");
        var data = CleanupBreakingCall<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), nameof(ICleanupDataRepository.PutRowsBackAsync), 1);
        var plan = await db.PlanAsync(db.Step(1, db.Parent));
        var profile = db.Profile(await IdsAsync(db, db.Parent, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.ExecuteAsync(plan, profile, executor: db.Executor(data: data)));
        Assert.Equal("1,2,3", await NumbersAsync(db, db.Parent));
        Assert.Equal(0, await db.NumberAsync($"SELECT is_disabled FROM sys.triggers WHERE name='{db.Trigger}'"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Audit}]"));
    }

    [SkippableFact]
    public async Task UnsupportedSqlStopsRun()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var error = await Assert.ThrowsAsync<SqlException>(() => db.SqlAsync("SELECT CH_CLEANUP_UNSUPPORTED_FUNCTION(1)"));
        int batches = 0;
        var data = CleanupWatchedCalls<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), (call, _) =>
        {
            if (call == nameof(ICleanupDataRepository.CopyStayingRowsAsync))
            {
                throw error;
            }
            if (call is nameof(ICleanupDataRepository.DeleteGoingRowsAsync) or nameof(ICleanupDataRepository.DeleteNextGoingRowsAsync))
            {
                batches++;
            }
        });
        var result = await db.ExecuteAsync(await db.PlanAsync(db.Step(1, db.Parent)),
            db.Profile(await IdsAsync(db, db.Parent, 1)), executor: db.Executor(data: data));
        Assert.Equal("failed", result.Status);
        Assert.Equal(0, batches);
        Assert.Equal("1,2,3", await NumbersAsync(db, db.Parent));
        Assert.Contains("CH_CLEANUP_UNSUPPORTED_FUNCTION", await MessageAsync(db, 1), StringComparison.Ordinal);
    }

    [SkippableTheory]
    [InlineData("AFTER")]
    [InlineData("INSTEAD OF")]
    public async Task RestoresInsertTrigger(string timing)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"CREATE TRIGGER [{db.Trigger}] ON [{db.Parent}] {timing} INSERT AS INSERT INTO [{db.Audit}] (Changed) SELECT COUNT(*) FROM inserted");
        var result = await EmptyParentsAsync(db, 1);
        AssertDone(result);
        Assert.Equal("1", await NumbersAsync(db, db.Parent));
        Assert.StartsWith(Carried, await MessageAsync(db, 1), StringComparison.Ordinal);
        Assert.Equal(0, await db.NumberAsync($"SELECT is_disabled FROM sys.triggers WHERE name = '{db.Trigger}'"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Audit}]"));
    }

    [SkippableFact]
    public async Task CopiesQuotedColumns()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"ALTER TABLE [{db.Parent}] ADD [odd]] name] nvarchar(50) NULL");
        await db.SqlAsync($"UPDATE [{db.Parent}] SET [odd]] name] = N'kept value' WHERE Number = 1");
        var result = await EmptyParentsAsync(db, 1);
        AssertDone(result);
        Assert.StartsWith(Carried, await MessageAsync(db, 1), StringComparison.Ordinal);
        Assert.Equal("kept value", await db.ScalarAsync($"SELECT [odd]] name] FROM [{db.Parent}] WHERE Number = 1"));
        Assert.Equal(1, await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_step WHERE StepNumber = 1 AND Strategy = 'Carry'"));
        Assert.True(await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_run_log WHERE Line LIKE '%preflight%Carry:%'") > 0);
    }

    [SkippableTheory]
    [InlineData(0, Truncated)]
    [InlineData(1, Carried)]
    [InlineData(2, Carried)]
    [InlineData(3, Batched)]
    public async Task TheShareOfRowsThatStayDecidesThePath(int staying, string path)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await AddParentAsync(db, 4);

        var result = await EmptyParentsAsync(db, staying);

        AssertDone(result);
        Assert.Equal(string.Join(",", Enumerable.Range(1, staying)), await NumbersAsync(db, db.Parent));
        Assert.StartsWith(path, await MessageAsync(db, 1), StringComparison.Ordinal);
        Assert.Equal(4 - staying, result.RowsAffected);
        Assert.Contains(result.Notes, note => note.StartsWith("how the tables were emptied: ", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task ATableAnIndexedViewReadsGoesInBatches()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string view = db.Extra("view");
        await db.SqlAsync($"CREATE VIEW dbo.[{view}] WITH SCHEMABINDING AS SELECT Id, Number FROM dbo.[{db.Parent}]");
        try
        {
            await db.SqlAsync($"CREATE UNIQUE CLUSTERED INDEX [{db.Index}] ON dbo.[{view}] (Id)");

            var result = await EmptyParentsAsync(db, 0);

            AssertDone(result);
            Assert.Equal("", await NumbersAsync(db, db.Parent));
            Assert.Contains("an indexed view reads the table", await MessageAsync(db, 1), StringComparison.Ordinal);
        }
        finally
        {
            await db.SqlAsync($"DROP VIEW dbo.[{view}]");
        }
    }

    [SkippableFact]
    public async Task ATableThatKeepsItsHistoryGoesInBatches()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string history = db.Extra("history");
        await db.SqlAsync($"""
            ALTER TABLE [{db.Parent}] ADD
                FromOn datetime2 GENERATED ALWAYS AS ROW START HIDDEN NOT NULL DEFAULT SYSUTCDATETIME(),
                ToOn datetime2 GENERATED ALWAYS AS ROW END HIDDEN NOT NULL DEFAULT CONVERT(datetime2, '9999-12-31 23:59:59.9999999'),
                PERIOD FOR SYSTEM_TIME (FromOn, ToOn);
            """);
        await db.SqlAsync($"ALTER TABLE [{db.Parent}] SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.[{history}]))");
        try
        {
            var result = await EmptyParentsAsync(db, 0);

            AssertDone(result);
            Assert.Equal("", await NumbersAsync(db, db.Parent));
            Assert.Contains("the table keeps its history", await MessageAsync(db, 1), StringComparison.Ordinal);
            Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{history}]"));
        }
        finally
        {
            await db.SqlAsync($"ALTER TABLE [{db.Parent}] SET (SYSTEM_VERSIONING = OFF)");
        }
    }

    [SkippableFact]
    public async Task ADeleteTriggerSeesEveryRowThatGoes()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedParentsAsync(250);
        db.BatchSize = 100;
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{db.Parent}] AFTER DELETE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT INTO [{db.Audit}] (Changed) SELECT COUNT(*) FROM deleted;
            END
            """);

        var result = await EmptyParentsAsync(db, 1);

        AssertDone(result);
        Assert.Equal("1", await NumbersAsync(db, db.Parent));
        Assert.Equal(252, result.RowsAffected);
        Assert.Equal(252, await db.NumberAsync($"SELECT SUM(Changed) FROM [{db.Audit}]"));
        Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Audit}] WHERE Changed > 0"));
        Assert.Contains("a live delete trigger", await MessageAsync(db, 1), StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task ATriggerThatDeletesInsteadAlsoTakesRowsOfAnotherTableAndTheRunNamesIt()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedParentsAsync(250);
        db.BatchSize = 100;
        string owner = await AddOwnerAsync(db);
        await db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, ParentId, OwnerId) SELECT NEWID(), Number, Id, IIF(Number = 2, (SELECT Id FROM [{owner}] WHERE Number = 1), NULL) FROM [{db.Parent}] WHERE Number <= 3");
        await db.SqlAsync($"ALTER TABLE [{db.Child}] DROP CONSTRAINT [{await db.ForeignKeyNameAsync()}]");
        await AddInsteadOfTriggerAsync(db, string.Empty);

        var result = await db.ExecuteAsync(
            await db.PlanAsync(Link(db, 1, db.Child, "OwnerId", owner), db.Step(2, owner), db.Step(3, db.Parent)),
            db.Profile(await IdsAsync(db, db.Parent, 1)));

        AssertDone(result);
        Assert.Equal("1", await NumbersAsync(db, db.Parent));
        Assert.Equal("1", await NumbersAsync(db, db.Child));
        Assert.Equal(252, result.Steps.Single(step => step.Table == db.Parent).AffectedRows);
        Assert.Contains(result.Notes, note => note.Contains($"{db.Child} holds 1 row(s) and 2 were to stay", StringComparison.Ordinal) && note.Contains(db.Trigger, StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task ATriggerThatLeavesARowEndsTheLoopAndFailsTheRun()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedParentsAsync(250);
        db.BatchSize = 100;
        await AddInsteadOfTriggerAsync(db, "AND Number <> 2");

        var result = await EmptyParentsAsync(db, 1);

        Assert.Equal("failed", result.Status);
        Assert.Contains(result.Notes, note => note.StartsWith($"WARNING: rows that should have gone are left in 1 table(s): {db.Parent}: 1 row(s)", StringComparison.Ordinal));
        Assert.Equal("1,2", await NumbersAsync(db, db.Parent));
        Assert.Equal(251, result.RowsAffected);
        var check = result.Invariants.Single(invariant => invariant.Name.StartsWith("I4", StringComparison.Ordinal));
        Assert.False(check.Passed);
        Assert.Contains($"{db.Parent} holds 2 row(s) and 1 were to stay", check.Observed, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task InATableCycleTheKeyOfTheTableEmptiedLaterIsDroppedAndComesBackTrusted()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(nullable: false);
        string key = await db.ForeignKeyNameAsync();
        await db.SqlAsync($"""
            INSERT INTO [{db.Parent}] (Id, Number) VALUES (NEWID(), 4), (NEWID(), 5);
            ALTER TABLE [{db.Parent}] ADD ChildId uniqueidentifier NULL REFERENCES [{db.Child}](Id);
            INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}];
            """);
        await db.SqlAsync($"UPDATE p SET ChildId = c.Id FROM [{db.Parent}] p JOIN [{db.Child}] c ON c.Number = 6 - p.Number WHERE p.Number IN (1, 5)");
        long before = await db.NumberAsync($"SELECT object_id FROM sys.foreign_keys WHERE name = '{key}'");

        var result = await db.ExecuteAsync(
            await db.PlanAsync(
                Link(db, 1, db.Parent, "ChildId", db.Child, CleanupAction.SetNull),
                Link(db, 2, db.Parent, "ChildId", db.Child),
                db.Step(3, db.Parent) with { FilterColumn = "Number", FilterValue = "1" },
                Link(db, 4, db.Child, "ParentId", db.Parent)),
            nullable: false);

        AssertDone(result);
        Assert.Equal("2,3,4", await NumbersAsync(db, db.Parent));
        Assert.Equal("2,3,4", await NumbersAsync(db, db.Child));
        Assert.StartsWith(Batched, await MessageAsync(db, 2), StringComparison.Ordinal);
        Assert.Equal("the rows of this step went with step 2, which empties the table once for every reason", await MessageAsync(db, 3));
        Assert.Equal(3, await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_step WHERE Status = 'done' AND StepNumber > 1"));
        Assert.NotEqual(before, await db.NumberAsync($"SELECT object_id FROM sys.foreign_keys WHERE name = '{key}'"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM sys.foreign_keys WHERE name = '{key}' AND (is_not_trusted = 1 OR is_disabled = 1)"));
    }

    [SkippableFact]
    public async Task RowsOfOneHierarchyGoInSeveralBatchesWithoutTheirLinksBeingEmptied()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        await db.SeedParentsAsync(250);
        string key = db.Extra("selfkey");
        await db.SqlAsync($"""
            ALTER TABLE [{db.Parent}] ADD UpperId uniqueidentifier NULL CONSTRAINT [{key}] REFERENCES [{db.Parent}](Id);
            """);
        await db.SqlAsync($"""
            UPDATE p SET UpperId = u.Id FROM [{db.Parent}] p JOIN [{db.Parent}] u ON u.Number = p.Number - 1;
            UPDATE [{db.Parent}] SET UpperId = (SELECT Id FROM [{db.Parent}] WHERE Number = 1002) WHERE Number IN (1, 1001);
            """);
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{db.Parent}] AFTER UPDATE, DELETE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT INTO [{db.Audit}] (Changed, RunStatus) SELECT COUNT(*), IIF(EXISTS (SELECT 1 FROM inserted), 'updated', 'deleted') FROM deleted;
            END
            """);

        var result = await db.ExecuteAsync(
            await db.PlanAsync(Link(db, 1, db.Parent, "UpperId", db.Parent, CleanupAction.SetNull), db.Step(2, db.Parent)),
            db.Profile(await IdsAsync(db, db.Parent, 1)));

        AssertDone(result);
        Assert.Equal("1", await NumbersAsync(db, db.Parent));
        Assert.Equal(1, await db.NumberAsync($"SELECT SUM(Changed) FROM [{db.Audit}] WHERE RunStatus = 'updated'"));
        Assert.Equal(252, await db.NumberAsync($"SELECT SUM(Changed) FROM [{db.Audit}] WHERE RunStatus = 'deleted'"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM sys.foreign_keys WHERE name = '{key}' AND is_not_trusted = 1"));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParentsOfARowThatStaysInAProtectedHierarchyStayAndLetGoOfDeletedRecords(bool selfKeyIsDisabled)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string key = db.Extra("selfkey");
        await db.SqlAsync($"""
            ALTER TABLE [{db.Child}] ADD UpperId uniqueidentifier NULL CONSTRAINT [{key}] REFERENCES [{db.Child}](Id);
            """);
        await db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), n, (SELECT Id FROM [{db.Parent}] WHERE Number = IIF(n = 4, 3, 1)) FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9)) v(n)");
        await db.SqlAsync($"UPDATE c SET UpperId = u.Id FROM [{db.Child}] c JOIN [{db.Child}] u ON u.Number = c.Number - 1 WHERE c.Number <> 5");
        if (selfKeyIsDisabled)
        {
            await db.SqlAsync($"ALTER TABLE [{db.Child}] NOCHECK CONSTRAINT [{key}]");
        }

        var result = await db.ExecuteAsync(
            await db.PlanAsync(
                Link(db, 1, db.Child, "ParentId", db.Parent, CleanupAction.SetNull),
                Link(db, 2, db.Child, "ParentId", db.Parent) with { SelfReferenceColumn = "UpperId" },
                db.Step(3, db.Parent)),
            db.Profile(await IdsAsync(db, db.Parent, 3)));

        AssertDone(result);
        Assert.Equal("3", await NumbersAsync(db, db.Parent));
        Assert.Equal("1,2,3,4", await NumbersAsync(db, db.Child));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE ParentId IS NOT NULL"));
        Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE UpperId IS NOT NULL"));
        Assert.Contains(result.Notes, note => note.StartsWith($"{db.Child}: 3 row(s) that should go are parents of rows that stay", StringComparison.Ordinal));
    }

    [SkippableTheory]
    [InlineData(1, Carried)]
    [InlineData(3, Batched)]
    public async Task ATableWithoutAnIdGoesTheSameWays(int staying, string path)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string plain = db.Extra("plain");
        await db.SqlAsync($"""
            CREATE TABLE [{plain}] (Number int NOT NULL, ParentId uniqueidentifier NULL REFERENCES [{db.Parent}](Id));
            INSERT INTO [{plain}] (Number, ParentId) SELECT n, IIF(n <= {staying}, NULL, (SELECT Id FROM [{db.Parent}] WHERE Number = 1)) FROM (VALUES (1), (2), (3), (4)) v(n);
            """);

        var result = await db.ExecuteAsync(await db.PlanAsync(Link(db, 1, plain, "ParentId", db.Parent) with { UsesStaging = false }, db.Step(2, db.Parent)));

        AssertDone(result);
        Assert.Equal(string.Join(",", Enumerable.Range(1, staying)), await NumbersAsync(db, plain));
        Assert.StartsWith(path, await MessageAsync(db, 1), StringComparison.Ordinal);
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RowsATriggerWritesIntoAJournalGoInTheSecondPassOrAreNamed(bool secondPass)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string log = db.Extra("log");
        await db.SqlAsync($"""
            CREATE TABLE [{log}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL);
            INSERT INTO [{log}] (Id, Number) VALUES (NEWID(), 100);
            """);
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{db.Parent}] AFTER DELETE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT INTO [{log}] (Id, Number) SELECT Id, Number FROM deleted;
            END
            """);
        var first = db.Step(1, log) with { TableClass = CleanupTableClass.Log };
        CleanupPlanStep[] steps = secondPass ? [first, db.Step(2, db.Parent), first with { Order = 3 }] : [first, db.Step(2, db.Parent)];

        var result = await db.ExecuteAsync(await db.PlanAsync(steps));

        AssertDone(result);
        Assert.Equal(secondPass ? "" : "1,2,3", await NumbersAsync(db, log));
        Assert.Equal(!secondPass, result.Notes.Any(note => note.Contains($"{log} holds 3 row(s) and 0 were to stay: the difference comes from the trigger(s) {db.Trigger},", StringComparison.Ordinal)));
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AKeptRowThePlanDoesNotProtectFromAnUncoveredKeyIsNeverDeletedToLetItsParentGo(bool namedByTheKeepList)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string owner = await AddOwnerAsync(db);
        await db.SqlAsync($"""
            INSERT INTO [{owner}] (Id, Number) VALUES (NEWID(), 2);
            INSERT INTO [{db.Child}] (Id, Number, ParentId, OwnerId) VALUES
                (NEWID(), 1, (SELECT Id FROM [{db.Parent}] WHERE Number = 1), (SELECT Id FROM [{owner}] WHERE Number = 2)),
                (NEWID(), 2, NULL, (SELECT Id FROM [{owner}] WHERE Number = 1));
            """);

        var result = await db.ExecuteAsync(
            await db.PlanAsync(Link(db, 1, db.Child, "OwnerId", owner), db.Step(2, owner), db.Step(3, db.Parent)),
            db.Profile(namedByTheKeepList ? await IdsAsync(db, db.Child, 1) : await IdsAsync(db, owner, 2)));

        Assert.Equal(CleanupRunStatus.KeyBlocksDelete, result.Status);
        Assert.Equal("1,2", await NumbersAsync(db, db.Child));
        Assert.Equal("1,2,3", await NumbersAsync(db, db.Parent));
        Assert.Contains(result.Notes, note => note.Contains($"{db.Child}.ParentId -> {db.Parent}: 1 row(s)", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task ARunThatLostARowThatWasToStayIsNotDone()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string owner = await AddOwnerAsync(db);
        string key = await db.ForeignKeyNameAsync();
        await db.SqlAsync($"""
            ALTER TABLE [{db.Child}] DROP CONSTRAINT [{key}];
            ALTER TABLE [{db.Child}] ADD CONSTRAINT [{key}] FOREIGN KEY (ParentId) REFERENCES [{db.Parent}](Id) ON DELETE CASCADE;
            INSERT INTO [{db.Child}] (Id, Number, ParentId, OwnerId) VALUES (NEWID(), 1, (SELECT Id FROM [{db.Parent}] WHERE Number = 1), NULL), (NEWID(), 2, NULL, (SELECT Id FROM [{owner}] WHERE Number = 1));
            """);

        var result = await db.ExecuteAsync(await db.PlanAsync(Link(db, 1, db.Child, "OwnerId", owner), db.Step(2, owner), db.Step(3, db.Parent)));

        Assert.Equal("failed", result.Status);
        Assert.Contains(result.Notes, note => note.StartsWith($"WARNING: rows that were to stay are missing: {db.Child} holds 0 row(s) and 1 were to stay", StringComparison.Ordinal));
        Assert.Equal("failed", (string?)await db.ScalarAsync($"SELECT Status FROM _ch_cleanup_run WHERE Id = '{result.RunId}'"));
    }

    [SkippableFact]
    public async Task AFilterThatStopsAnOldTriggerIsTakenOffForTheRunAndPutBack()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "ItJournal");
        await db.SqlAsync($"""
            INSERT INTO [{db.Child}] (Id, Number) VALUES (NEWID(), 4), (NEWID(), 5);
            CREATE INDEX [{db.Index}] ON [{db.Parent}] (Number) WHERE Number > 2;
            """);
        await db.SqlAsync("SET QUOTED_IDENTIFIER OFF; SET ANSI_NULLS OFF;");
        await db.SqlAsync($"CREATE TRIGGER [{db.Trigger}] ON [{db.Child}] AFTER DELETE AS BEGIN SET NOCOUNT ON; INSERT INTO [{db.Parent}] (Id, Number) SELECT Id, Number FROM deleted; END");
        await db.SqlAsync("SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;");

        var result = await db.ExecuteAsync(await db.PlanAsync(db.Step(1, db.Child)));

        AssertDone(result);
        Assert.Equal("1,2,3,4,5", await NumbersAsync(db, db.Parent));
        Assert.Contains(result.Notes, note => note.Contains($"the filter was taken off {db.Parent}.{db.Index}", StringComparison.Ordinal));
        Assert.Equal("([Number]>(2))", (string?)await db.ScalarAsync($"SELECT filter_definition FROM sys.indexes WHERE name = '{db.Index}'"));
    }

    private static async Task<CleanupRunResult> EmptyParentsAsync(CleanupIntegrationDatabase db, int staying)
    {
        var kept = new List<string>();
        for (int number = 1; number <= staying; number++)
        {
            kept.AddRange((await IdsAsync(db, db.Parent, number))[db.Parent]);
        }

        return await db.ExecuteAsync(
            await db.PlanAsync(db.Step(1, db.Parent)),
            db.Profile(new Dictionary<string, IReadOnlyList<string>> { [db.Parent] = kept }));
    }

    private static async Task AddParentAsync(CleanupIntegrationDatabase db, int number)
    {
        await db.SqlAsync($"INSERT INTO [{db.Parent}] (Id, Number) VALUES (NEWID(), {number})");
    }

    private static async Task<string> AddOwnerAsync(CleanupIntegrationDatabase db)
    {
        string owner = db.Extra("owner");
        await db.SqlAsync($"""
            CREATE TABLE [{owner}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL);
            INSERT INTO [{owner}] (Id, Number) VALUES (NEWID(), 1);
            ALTER TABLE [{db.Child}] ADD OwnerId uniqueidentifier NULL REFERENCES [{owner}](Id);
            """);
        return owner;
    }

    private static async Task AddInsteadOfTriggerAsync(CleanupIntegrationDatabase db, string condition)
    {
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{db.Parent}] INSTEAD OF DELETE AS
            BEGIN
                SET NOCOUNT ON;
                DELETE FROM [{db.Child}] WHERE EXISTS (SELECT 1 FROM deleted WHERE deleted.Id = [{db.Child}].ParentId);
                DELETE FROM [{db.Parent}] WHERE Id IN (SELECT Id FROM deleted) {condition};
            END
            """);
    }

    private static CleanupPlanStep Link(CleanupIntegrationDatabase db, int order, string table, string column, string parent, CleanupAction action = CleanupAction.DeleteLinkedRows)
    {
        return db.Step(order, table, action) with { Column = column, ParentTable = parent };
    }

    private static async Task<string> MessageAsync(CleanupIntegrationDatabase db, int step)
    {
        return (string)(await db.ScalarAsync($"SELECT ISNULL(Message, '') FROM _ch_cleanup_step WHERE StepNumber = {step}"))!;
    }

    private static async Task<string> NumbersAsync(CleanupIntegrationDatabase db, string table)
    {
        return (string)(await db.ScalarAsync($"SELECT ISNULL(STRING_AGG(CONVERT(varchar(max), Number), ',') WITHIN GROUP (ORDER BY Number), '') FROM [{table}]"))!;
    }

    private static async Task<Dictionary<string, IReadOnlyList<string>>> IdsAsync(CleanupIntegrationDatabase db, string table, int number)
    {
        return new Dictionary<string, IReadOnlyList<string>> { [table] = [((Guid)(await db.ScalarAsync($"SELECT Id FROM [{table}] WHERE Number = {number}"))!).ToString()] };
    }

    private static void AssertDone(CleanupRunResult result)
    {
        Assert.True(result.Status == "done", $"{result.Status}: {string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes))}");
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Name + ": " + invariant.Observed));
    }
}
