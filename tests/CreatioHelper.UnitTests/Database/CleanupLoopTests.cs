using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupLoopTests
{
    private const string Batched = "deleted in batches";

    [SkippableTheory]
    [InlineData("a row that stays points at one that goes", "1>2,2>2,3>3,4>5,5>4,6>4", "1", "none", "1>2,2>2", 4)]
    [InlineData("the loop holds a row that stays", "1>2,2>3,3>2,4>4", "1", "none", "1>2,2>3,3>2", 1)]
    [InlineData("more than half stays", "1>1,2>1,3>3,4>4,5>6,6>7,7>5,8>3,9>9", "1,2,3,8,9", "none", "1>1,2>1,3>3,8>3,9>9", 4)]
    [InlineData("a live delete trigger, nothing stays", "1>1,2>1,3>4,4>3", "", "AFTER", "", 4)]
    [InlineData("a live delete trigger, a row stays", "1>1,2>1,3>4,4>3", "1", "AFTER", "1>1", 3)]
    [InlineData("a trigger that deletes instead", "1>2,2>2,3>3,4>5,5>4,6>4", "1", "INSTEAD OF", "1>2,2>2", 4)]
    [InlineData("a trigger that deletes instead, nothing stays", "1>1,2>1,3>4,4>3", "", "INSTEAD OF", "", 4)]
    public async Task LoopsOfAMandatorySelfReferenceGoToo(string name, string rows, string staying, string trigger, string left, int affected)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string chain = await CreateAsync(db, rows, true);
        if (trigger != "none")
        {
            await db.SqlAsync($"""
                CREATE TRIGGER [{db.Trigger}] ON [{chain}] {trigger} DELETE AS
                BEGIN
                    SET NOCOUNT ON;
                    INSERT INTO [{db.Audit}] (Changed) SELECT COUNT(*) FROM deleted;
                    {(trigger == "AFTER" ? string.Empty : $"DELETE FROM [{chain}] WHERE Id IN (SELECT Id FROM deleted);")}
                END
                """);
        }

        var result = await EmptyAsync(db, chain, staying);

        Assert.True(result.Status == "done", $"{name}: {string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes))}");
        Assert.Equal(left, await LinksAsync(db, chain));
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Observed));
        Assert.Equal(affected, result.RowsAffected);
        Assert.StartsWith(Batched, (string?)await db.ScalarAsync("SELECT Message FROM _ch_cleanup_step WHERE StepNumber = 1"), StringComparison.Ordinal);
        Assert.Contains(result.Notes, note => note.StartsWith("how the tables were emptied: 0 in one operation, 0 by carrying the rows that stay out and back, 1 in batches", StringComparison.Ordinal));
        Assert.True(trigger == "none" || await db.NumberAsync($"SELECT SUM(Changed) FROM [{db.Audit}]") == affected);
        long above = await db.NumberAsync($"SELECT COUNT(*) FROM [{chain}] WHERE Number NOT IN (0{(staying.Length == 0 ? string.Empty : "," + staying)})");
        Assert.Equal(above > 0, result.Notes.Any(note => note.Contains("are parents of rows that stay", StringComparison.Ordinal)));
        Assert.True(above == 0 || result.Notes.Any(note => note.StartsWith($"{chain}: {above:N0} row(s) that should go are parents of rows that stay", StringComparison.Ordinal)));
    }

    [SkippableTheory]
    [InlineData(true, 0, "PRIMARY KEY")]
    [InlineData(false, 249, "PRIMARY KEY")]
    [InlineData(true, 0, "PRIMARY KEY NONCLUSTERED")]
    [InlineData(false, 249, "PRIMARY KEY NONCLUSTERED")]
    public async Task HonorsUpdateTriggerSetting(bool held, int seen, string key)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        db.SuspendUpdateTriggersOnRepoint = held;
        string chain = await CreateManyAsync(db, key);
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{chain}] AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT INTO [{db.Audit}] (Changed) SELECT COUNT(*) FROM inserted;
            END
            """);

        var result = await EmptyAsync(db, chain, "1,2");

        Assert.True(result.Status == "done", string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes)));
        Assert.Equal(252, await db.NumberAsync($"SELECT COUNT(*) FROM [{chain}]"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{chain}] WHERE Number > 2000"));
        Assert.Equal(250, result.RowsAffected);
        Assert.Equal(seen, await db.NumberAsync($"SELECT ISNULL(SUM(Changed), 0) FROM [{db.Audit}]"));
        Assert.Equal(0, await db.NumberAsync($"SELECT is_disabled FROM sys.triggers WHERE name = '{db.Trigger}'"));
    }

    [SkippableTheory]
    [InlineData("AFTER", "PRIMARY KEY")]
    [InlineData("AFTER", "PRIMARY KEY NONCLUSTERED")]
    [InlineData("INSTEAD OF", "PRIMARY KEY")]
    [InlineData("INSTEAD OF", "PRIMARY KEY NONCLUSTERED")]
    public async Task ManyLoopsGoUnderADeleteTrigger(string trigger, string key)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        string chain = await CreateManyAsync(db, key);
        await db.SqlAsync($"INSERT INTO [{chain}] (Id, Number, UpperId) SELECT NEWID(), 3000 + Number, Id FROM [{chain}] WHERE Number > 2000");
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{chain}] {trigger} DELETE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT INTO [{db.Audit}] (Changed) SELECT COUNT(*) FROM deleted;
                {(trigger == "AFTER" ? string.Empty : $"DELETE FROM [{chain}] WHERE Id IN (SELECT Id FROM deleted);")}
            END
            """);

        var result = await EmptyAsync(db, chain, "1,2");

        Assert.True(result.Status == "done", string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes)));
        Assert.Equal(252, await db.NumberAsync($"SELECT COUNT(*) FROM [{chain}]"));
        Assert.Equal(500, result.RowsAffected);
        Assert.Equal(500, await db.NumberAsync($"SELECT SUM(Changed) FROM [{db.Audit}]"));
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Observed));
    }

    [SkippableTheory]
    [InlineData(nameof(ICleanupDataRepository.PointLoopRowsAtAsync), 2, false)]
    [InlineData(nameof(ICleanupDataRepository.PointLoopRowsAtAsync), 2, true)]
    [InlineData(nameof(ICleanupDataRepository.DeleteLastLoopRowAsync), 1, false)]
    [InlineData(nameof(ICleanupDataRepository.DeleteLastLoopRowAsync), 1, true)]
    public async Task ARunStoppedBetweenTheLoopsCarriesOnAndKeepsNoIdOfARowThatGoes(string call, int onCall, bool cancelled)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        string chain = await CreateManyAsync(db);
        var breaking = db.Executor(data: CleanupBreakingCall<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), call, onCall));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await EmptyAsync(db, chain, "1,2", breaking));
        string last = ((Guid)(await db.ScalarAsync($"SELECT TOP (1) UpperId FROM [{chain}] WHERE Number > 2000 GROUP BY UpperId ORDER BY COUNT(*) DESC"))!).ToString();
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [_ch_stay_{chain}] WHERE Id = '{last}'"));
        Assert.Equal(0, await db.NumberAsync($"SELECT (SELECT COUNT(*) FROM _ch_cleanup_step WHERE Message LIKE '%{last}%') + (SELECT COUNT(*) FROM _ch_cleanup_materialized WHERE State LIKE '%{last}%') + (SELECT COUNT(*) FROM _ch_cleanup_schema_change WHERE RevertScript LIKE '%{last}%')"));
        if (cancelled)
        {
            await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token);
        }

        var result = await EmptyAsync(db, chain, "1,2");

        Assert.True(result.Status == "done", string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes)));
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Observed));
        Assert.Equal(252, await db.NumberAsync($"SELECT COUNT(*) FROM [{chain}]"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{chain}] WHERE Number > 2000"));
    }

    [SkippableTheory]
    [InlineData(false, "none", "1>2,2>2,3>3,4>5,5>4,6>4", "1", "1>2,2>2", 4)]
    [InlineData(true, "none", "1>2,2>2,3>3,4>5,5>4,6>4", "1", "1>2,2>2", 4)]
    [InlineData(false, "none", "1>1,2>2,3>3,4>4", "1,2,3", "1>1,2>2,3>3", 1)]
    [InlineData(true, "AFTER", "1>2,2>2,3>3,4>5,5>4,6>4", "1", "1>2,2>2", 4)]
    [InlineData(true, "INSTEAD OF", "1>2,2>2,3>3,4>5,5>4,6>4", "1", "1>2,2>2", 4)]
    [InlineData(false, "INSTEAD OF", "1>1,2>1,3>4,4>3", "", "", 4)]
    public async Task LoopsThatATriggerProtectsGoInOneStatement(bool mandatory, string trigger, string rows, string staying, string left, int affected)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string chain = await CreateAsync(db, rows, mandatory);
        await ProtectAsync(db, chain, mandatory);
        if (trigger != "none")
        {
            await db.SqlAsync($"""
                CREATE TRIGGER [{db.Trigger}] ON [{chain}] {trigger} DELETE AS
                BEGIN
                    SET NOCOUNT ON;
                    INSERT INTO [{db.Audit}] (Changed) SELECT COUNT(*) FROM deleted;
                    {(trigger == "AFTER" ? string.Empty : $"DELETE FROM [{chain}] WHERE Id IN (SELECT Id FROM deleted);")}
                END
                """);
        }

        var result = await EmptyAsync(db, chain, staying);

        Assert.True(result.Status == "done", string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes)));
        Assert.Equal(left, await LinksAsync(db, chain));
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Observed));
        Assert.Equal(affected, result.RowsAffected);
        Assert.True(trigger == "none" || await db.NumberAsync($"SELECT SUM(Changed) FROM [{db.Audit}]") == affected);
        Assert.DoesNotContain(result.Notes, note => note.StartsWith("WARNING", StringComparison.Ordinal));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoopsTheServerRefusesToDeleteAreKeptAndCountedAndTheNextTableIsCleaned(bool mandatory)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string chain = await CreateAsync(db, "1>2,2>2,3>3,4>5,5>4,6>4", mandatory);
        await ProtectAsync(db, chain, mandatory);
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{chain}] INSTEAD OF DELETE AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @id uniqueidentifier;
                DECLARE one CURSOR LOCAL STATIC FOR SELECT Id FROM deleted ORDER BY Number;
                OPEN one;
                FETCH NEXT FROM one INTO @id;
                WHILE @@FETCH_STATUS = 0
                BEGIN
                    DELETE FROM [{chain}] WHERE Id = @id;
                    FETCH NEXT FROM one INTO @id;
                END
            END
            """);
        string kept = ((Guid)(await db.ScalarAsync($"SELECT Id FROM [{chain}] WHERE Number = 1"))!).ToString();

        var result = await db.ExecuteAsync(
            await db.PlanAsync(db.Step(1, chain) with { SelfReferenceColumn = "UpperId" }, db.Step(2, db.Parent)),
            db.Profile(new Dictionary<string, IReadOnlyList<string>> { [chain] = [kept] }));

        Assert.Equal("failed", result.Status);
        Assert.Equal("1>2,2>2,3>3,4>5,5>4", await LinksAsync(db, chain));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
        Assert.Equal(1, result.Steps.Single(step => step.StepNumber == 1).AffectedRows);
        Assert.False(result.Invariants.Single(invariant => invariant.Name.StartsWith("I4", StringComparison.Ordinal)).Passed);
        Assert.Contains(result.Notes, note => note.StartsWith($"WARNING: rows that should have gone are left in 1 table(s): {chain}: 3 row(s)", StringComparison.Ordinal));
        Assert.Contains(result.Notes, note => note.StartsWith($"{chain}: ", StringComparison.Ordinal) && note.Contains("SAME TABLE REFERENCE", StringComparison.Ordinal));
        Assert.Contains(result.Notes, note => note.StartsWith($"{chain}: 1 row(s) that should go are parents of rows that stay", StringComparison.Ordinal));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARowOfAnotherTableThatPointsAtALoopStopsTheRunLikeAnyConflict(bool isProtected)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string chain = await CreateAsync(db, "1>2,2>2,3>3,4>5,5>4,6>4", true);
        if (isProtected)
        {
            await ProtectAsync(db, chain, true);
        }

        string holder = db.Extra("holder");
        await db.SqlAsync($"CREATE TABLE [{holder}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ChainId uniqueidentifier NOT NULL REFERENCES [{chain}](Id)); INSERT INTO [{holder}] (Id, Number, ChainId) SELECT NEWID(), Number, Id FROM [{chain}] WHERE Number IN (1, 2, 4);");

        var result = await EmptyAsync(db, chain, "1");

        Assert.Equal(CleanupRunStatus.KeyBlocksDelete, result.Status);
        Assert.Equal("1>2,2>2,3>3,4>5,5>4,6>4", await LinksAsync(db, chain));
        Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{holder}]"));
        Assert.Contains(result.Notes, note => note.Contains($"{holder}.ChainId -> {chain}: 1 row(s)", StringComparison.Ordinal));
    }

    [SkippableTheory]
    [InlineData("a link that is emptied", "NULL", "", CleanupAction.SetNull, false, "1>1,2>2,3>-,5>-")]
    [InlineData("a link that is emptied", "NULL", "", CleanupAction.SetNull, true, "1>1,2>2,3>-,5>-")]
    [InlineData("a kept row whose link is released", "NULL", "", CleanupAction.DeleteLinkedRows, false, "1>1,5>-,7>2,8>-")]
    [InlineData("a kept row whose link is released", "NULL", "", CleanupAction.DeleteLinkedRows, true, "1>1,5>-,7>2,8>-")]
    [InlineData("NO ACTION the plan does not cover", "NOT NULL", "", null, false, "1>1,2>2")]
    [InlineData("NO ACTION the plan does not cover", "NOT NULL", "", null, true, "1>1,2>2")]
    [InlineData("CASCADE the plan does not cover", "NOT NULL", "ON DELETE CASCADE", null, false, "1>1,2>2")]
    [InlineData("CASCADE the plan does not cover", "NOT NULL", "ON DELETE CASCADE", null, true, "1>1,2>2")]
    public async Task ARowAboveAStayingOneIsNotTreatedAsDeleted(string name, string nullable, string rule, CleanupAction? action, bool listed, string left)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string chain = await CreateAsync(db, "1>2,2>,3>,4>3", false);
        string holder = await AddHolderAsync(db, chain, nullable, rule, nullable == "NULL" ? "1>1,2>2,3>3,5>" : rule.Length == 0 ? "1>1,2>2" : "1>1,2>2,3>3");
        var kept = new Dictionary<string, IReadOnlyList<string>> { [chain] = [await IdAsync(db, chain, 1)] };
        if (action == CleanupAction.DeleteLinkedRows)
        {
            await db.SqlAsync($"INSERT INTO [{holder}] (Id, Number, ChainId) SELECT NEWID(), 5 + Number, Id FROM [{chain}] WHERE Number IN (2, 3)");
            kept[holder] = [await IdAsync(db, holder, 7), await IdAsync(db, holder, 8)];
        }

        var steps = new List<CleanupPlanStep>();
        if (action is not null)
        {
            steps.Add(db.Step(1, holder, action.Value) with { Column = "ChainId", ParentTable = chain });
        }

        steps.Add(db.Step(2, chain) with { SelfReferenceColumn = "UpperId" });
        if (listed)
        {
            steps.Add(db.Step(3, chain, CleanupAction.DeleteOrphans) with { Column = "UpperId", ParentTable = chain, SelfReferenceColumn = "UpperId" });
        }

        var result = await db.ExecuteAsync(await db.PlanAsync(steps.ToArray()), db.Profile(kept));

        Assert.True(result.Status == "done", $"{name}: {string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes))}");
        Assert.Equal("1>2,2>", await LinksAsync(db, chain));
        Assert.Equal(left, await HoldersAsync(db, holder, chain));
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Observed));
        Assert.Contains(result.Notes, note => note.StartsWith($"{chain}: 1 row(s) that should go are parents of rows that stay", StringComparison.Ordinal));
        Assert.StartsWith(Batched, (string?)await db.ScalarAsync("SELECT Message FROM _ch_cleanup_step WHERE StepNumber = 2"), StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task AKeptRowWhoseRequiredLinkPointsAtARowAboveAStayingOneStaysWithItsLink()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string chain = await CreateAsync(db, "1>2,2>,3>,4>3", false);
        string holder = await AddHolderAsync(db, chain, "NOT NULL", "", "2>2,3>3,6>2");

        var result = await db.ExecuteAsync(
            await db.PlanAsync(
                db.Step(1, holder, CleanupAction.DeleteLinkedRows) with { Column = "ChainId", ParentTable = chain },
                db.Step(2, chain) with { SelfReferenceColumn = "UpperId" }),
            db.Profile(new Dictionary<string, IReadOnlyList<string>> { [chain] = [await IdAsync(db, chain, 1)], [holder] = [await IdAsync(db, holder, 2)] }),
            nullable: false);

        Assert.True(result.Status == "done", $"{result.Status}: {string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes))}");
        Assert.Equal("1>2,2>", await LinksAsync(db, chain));
        Assert.Equal("2>2", await HoldersAsync(db, holder, chain));
    }

    [SkippableFact]
    public async Task LoopsAKeptRowOfAnotherTableHoldsRefuseTheRunBeforeAnyTableIsCleaned()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string chain = await CreateAsync(db, "1>2,2>2,3>3,4>5,5>4,6>4", true);
        await ProtectAsync(db, chain, true);
        string holder = await AddHolderAsync(db, chain, "NOT NULL", "", "4>4,9>1");
        string owner = db.Extra("owner");
        await db.SqlAsync($"CREATE TABLE [{owner}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL); INSERT INTO [{owner}] (Id, Number) VALUES (NEWID(), 1); ALTER TABLE [{holder}] ADD OwnerId uniqueidentifier NULL REFERENCES [{owner}](Id);");
        await db.SqlAsync($"UPDATE [{holder}] SET OwnerId = (SELECT Id FROM [{owner}]) WHERE Number = 9");
        long parents = await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]");

        var result = await db.ExecuteAsync(
            await db.PlanAsync(
                db.Step(1, holder, CleanupAction.DeleteLinkedRows) with { Column = "OwnerId", ParentTable = owner },
                db.Step(2, owner),
                db.Step(3, chain) with { SelfReferenceColumn = "UpperId" },
                db.Step(4, db.Parent)),
            db.Profile(new Dictionary<string, IReadOnlyList<string>> { [chain] = [await IdAsync(db, chain, 1)], [holder] = [await IdAsync(db, holder, 4)] }));

        Assert.Equal(CleanupRunStatus.KeyBlocksDelete, result.Status);
        Assert.Equal("1>2,2>2,3>3,4>5,5>4,6>4", await LinksAsync(db, chain));
        Assert.Equal("4>4,9>1", await HoldersAsync(db, holder, chain));
        Assert.Equal(parents, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
        Assert.Contains(result.Notes, note => note.Contains($"{holder}.ChainId -> {chain}: 1 row(s)", StringComparison.Ordinal));
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.foreign_keys WHERE is_not_trusted = 1 OR is_disabled = 1"));
    }

    [SkippableFact]
    public async Task ARowAboveGoesWhenTheRowThatHeldItTurnsOutToGo()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string chain = await CreateAsync(db, "1>2,2>,3>,4>,5>6,6>", false);
        string holder = await AddHolderAsync(db, chain, "NULL", "", "1>3,2>4");
        await db.SqlAsync($"ALTER TABLE [{chain}] ADD HolderId uniqueidentifier NULL REFERENCES [{holder}](Id), Goes int NOT NULL DEFAULT 0");
        await db.SqlAsync($"UPDATE [{chain}] SET HolderId = (SELECT Id FROM [{holder}] WHERE Number = 1) WHERE Number = 1; UPDATE [{chain}] SET Goes = 1 WHERE Number IN (2, 3, 6);");

        var result = await db.ExecuteAsync(await db.PlanAsync(
            db.Step(1, chain, CleanupAction.DeleteLinkedRows) with { Column = "HolderId", ParentTable = holder, SelfReferenceColumn = "UpperId" },
            db.Step(2, chain) with { FilterColumn = "Goes", FilterValue = "1", SelfReferenceColumn = "UpperId" },
            db.Step(3, holder, CleanupAction.DeleteLinkedRows) with { Column = "ChainId", ParentTable = chain }));

        Assert.True(result.Status == "done", string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes)));
        Assert.Equal("4>,5>6,6>", await LinksAsync(db, chain));
        Assert.Equal("2>4", await HoldersAsync(db, holder, chain));
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Observed));
        Assert.Contains(result.Notes, note => note.StartsWith($"{chain}: 1 row(s) that should go are parents of rows that stay", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task WhatARowAboveAStayingOneOwnsStaysWithIt()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string chain = await CreateAsync(db, "1>2,2>,3>,4>3", false);
        string owned = db.Extra("owned");
        string image = db.Extra("image");
        foreach (string table in new[] { owned, image })
        {
            await db.SqlAsync($"CREATE TABLE [{table}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL); INSERT INTO [{table}] (Id, Number) VALUES (NEWID(), 1), (NEWID(), 2), (NEWID(), 3), (NEWID(), 4), (NEWID(), 5);");
        }

        await db.SqlAsync($"ALTER TABLE [{chain}] ADD OwnedId uniqueidentifier NULL REFERENCES [{owned}](Id), ImageId uniqueidentifier NULL REFERENCES [{image}](Id)");
        await db.SqlAsync($"UPDATE c SET OwnedId = o.Id, ImageId = i.Id FROM [{chain}] c JOIN [{owned}] o ON o.Number = c.Number JOIN [{image}] i ON i.Number = c.Number");

        var result = await db.ExecuteAsync(
            await db.PlanAsync(
                db.Step(1, chain) with { SelfReferenceColumn = "UpperId" },
                db.Step(2, owned, CleanupAction.CollectOwnedRows) with { Column = "OwnedId", ParentTable = chain },
                db.Step(3, image, CleanupAction.ReverseGarbageCollect) with { Column = "ImageId", ParentTable = chain }),
            db.Profile(new Dictionary<string, IReadOnlyList<string>> { [chain] = [await IdAsync(db, chain, 1)] }));

        Assert.True(result.Status == "done", string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes)));
        Assert.Equal("1>2,2>", await LinksAsync(db, chain));
        foreach (string table in new[] { owned, image })
        {
            Assert.Equal("1,2,5", (string?)await db.ScalarAsync($"SELECT STRING_AGG(CONVERT(varchar(9), Number), ',') WITHIN GROUP (ORDER BY Number) FROM [{table}]"));
        }

        Assert.Equal(2, await db.NumberAsync($"SELECT COUNT(*) FROM [{chain}] WHERE OwnedId IS NOT NULL AND ImageId IS NOT NULL"));
    }

    private static async Task<string> AddHolderAsync(CleanupIntegrationDatabase db, string chain, string nullable, string rule, string rows)
    {
        string holder = db.Extra("holder");
        await db.SqlAsync($"CREATE TABLE [{holder}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ChainId uniqueidentifier {nullable} REFERENCES [{chain}](Id) {rule})");
        foreach (string[] row in rows.Split(',').Select(row => row.Split('>')))
        {
            await db.SqlAsync($"INSERT INTO [{holder}] (Id, Number, ChainId) VALUES (NEWID(), {row[0]}, {(row[1].Length == 0 ? "NULL" : $"(SELECT Id FROM [{chain}] WHERE Number = {row[1]})")})");
        }

        return holder;
    }

    private static async Task<string> HoldersAsync(CleanupIntegrationDatabase db, string holder, string chain)
    {
        return (string)(await db.ScalarAsync($"SELECT ISNULL(STRING_AGG(CONCAT(h.Number, '>', ISNULL(CONVERT(varchar(9), c.Number), '-')), ',') WITHIN GROUP (ORDER BY h.Number), '') FROM [{holder}] h LEFT JOIN [{chain}] c ON c.Id = h.ChainId"))!;
    }

    private static async Task<string> IdAsync(CleanupIntegrationDatabase db, string table, int number)
    {
        return ((Guid)(await db.ScalarAsync($"SELECT Id FROM [{table}] WHERE Number = {number}"))!).ToString();
    }

    private static async Task ProtectAsync(CleanupIntegrationDatabase db, string chain, bool mandatory)
    {
        await db.SqlAsync($"CREATE TRIGGER [{db.Extra("guard")}] ON [{chain}] AFTER UPDATE AS BEGIN IF UPDATE(UpperId) BEGIN ROLLBACK; THROW 51000, 'UpperId is protected', 1; END END");
        db.GuidColumns = [new CleanupGuidColumnInfo(chain, "UpperId", !mandatory, chain, GuidColumnResolution.ForeignKey)];
    }

    [SkippableTheory]
    [InlineData("AFTER DELETE", 0)]
    [InlineData("AFTER INSERT", 3)]
    public async Task LoopsOfASelfReferenceThatMayBeEmptyGoAlready(string trigger, int staying)
    {
        foreach (int more in new[] { 0, 250 })
        {
            await using var db = await CleanupIntegrationDatabase.CreateAsync();
            db.BatchSize = 100;
            string chain = await CreateAsync(db, "1>,2>,3>,4>4,5>6,6>5,7>5", false);
            await db.SqlAsync($"CREATE TRIGGER [{db.Trigger}] ON [{chain}] {trigger} AS BEGIN SET NOCOUNT ON; INSERT INTO [{db.Audit}] (Changed) VALUES (1); END");
            await db.SqlAsync($"INSERT INTO [{chain}] (Id, Number) SELECT NEWID(), 2000 + n FROM (SELECT TOP ({more}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_columns) numbers; UPDATE [{chain}] SET UpperId = Id WHERE Number > 2000;");
            var ids = new List<string>();
            for (int number = 1; number <= staying; number++)
            {
                ids.Add(((Guid)(await db.ScalarAsync($"SELECT Id FROM [{chain}] WHERE Number = {number}"))!).ToString());
            }

            var result = await db.ExecuteAsync(
                await db.PlanAsync(
                    db.Step(1, chain, CleanupAction.SetNull) with { Column = "UpperId", ParentTable = chain },
                    db.Step(2, chain)),
                db.Profile(new Dictionary<string, IReadOnlyList<string>> { [chain] = ids }));

            Assert.True(result.Status == "done", string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes)));
            Assert.Equal(staying, await db.NumberAsync($"SELECT COUNT(*) FROM [{chain}]"));
        }
    }

    private static async Task<string> CreateAsync(CleanupIntegrationDatabase db, string rows, bool mandatory)
    {
        string chain = db.Extra("chain");
        await db.SqlAsync($"CREATE TABLE [{chain}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, UpperId uniqueidentifier NULL)");
        var links = rows.Split(',').Select(row => row.Split('>')).ToList();
        await db.SqlAsync($"INSERT INTO [{chain}] (Id, Number) VALUES {string.Join(", ", links.Select(link => $"(NEWID(), {link[0]})"))}");
        foreach (string[] link in links.Where(link => link[1].Length > 0))
        {
            await db.SqlAsync($"UPDATE [{chain}] SET UpperId = (SELECT Id FROM [{chain}] WHERE Number = {link[1]}) WHERE Number = {link[0]}");
        }

        await FinishAsync(db, chain, mandatory);
        return chain;
    }

    private static async Task<string> CreateManyAsync(CleanupIntegrationDatabase db, string key = "PRIMARY KEY")
    {
        string chain = db.Extra("chain");
        await db.SqlAsync($"CREATE TABLE [{chain}] (Id uniqueidentifier NOT NULL {key}, Number int NOT NULL, UpperId uniqueidentifier NULL)");
        await db.SqlAsync($"INSERT INTO [{chain}] (Id, Number) VALUES (NEWID(), 1), (NEWID(), 2); INSERT INTO [{chain}] (Id, Number) SELECT NEWID(), 2000 + n FROM (SELECT TOP (250) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_columns) numbers;");
        await db.SqlAsync($"INSERT INTO [{chain}] (Id, Number) SELECT NEWID(), 1000 + n FROM (SELECT TOP (250) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_columns) numbers;");
        await db.SqlAsync($"UPDATE [{chain}] SET UpperId = Id; UPDATE c SET UpperId = u.Id FROM [{chain}] c JOIN [{chain}] u ON u.Number = c.Number + 1 WHERE c.Number BETWEEN 1001 AND 1249; UPDATE [{chain}] SET UpperId = (SELECT Id FROM [{chain}] WHERE Number = 1001) WHERE Number = 1;");
        await FinishAsync(db, chain, true);
        return chain;
    }

    private static async Task FinishAsync(CleanupIntegrationDatabase db, string chain, bool mandatory)
    {
        if (mandatory)
        {
            await db.SqlAsync($"ALTER TABLE [{chain}] ALTER COLUMN UpperId uniqueidentifier NOT NULL");
        }

        await db.SqlAsync($"ALTER TABLE [{chain}] WITH CHECK ADD FOREIGN KEY (UpperId) REFERENCES [{chain}](Id)");
    }

    private static async Task<CleanupRunResult> EmptyAsync(CleanupIntegrationDatabase db, string chain, string staying, ICleanupExecutor? executor = null)
    {
        var kept = new List<string>();
        foreach (string number in staying.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            kept.Add(((Guid)(await db.ScalarAsync($"SELECT Id FROM [{chain}] WHERE Number = {number}"))!).ToString());
        }

        return await db.ExecuteAsync(
            await db.PlanAsync(db.Step(1, chain) with { SelfReferenceColumn = "UpperId" }),
            db.Profile(new Dictionary<string, IReadOnlyList<string>> { [chain] = kept }),
            executor: executor);
    }

    private static async Task<string> LinksAsync(CleanupIntegrationDatabase db, string chain)
    {
        return (string)(await db.ScalarAsync($"SELECT ISNULL(STRING_AGG(CONCAT(c.Number, '>', u.Number), ',') WITHIN GROUP (ORDER BY c.Number), '') FROM [{chain}] c LEFT JOIN [{chain}] u ON u.Id = c.UpperId"))!;
    }
}
