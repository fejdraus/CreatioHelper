using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupIncomingKeyTests
{
    private const string Truncated = "emptied in one operation";
    private const string Carried = "emptied by carrying the surviving rows out and back";
    private const string Batched = "deleted in batches";
    private const string Id = "PId uniqueidentifier NULL";
    private const string RequiredId = "PId uniqueidentifier NOT NULL";
    private const string ToId = "(PId) REFERENCES [{0}](Id)";
    private const string ToCode = "(PCode) REFERENCES [{0}](Code)";
    private const string ToTwoColumns = "(PId, PCode) REFERENCES [{0}](Id, Code)";

    [SkippableTheory]
    [InlineData("CASCADE", Id, ToId + " ON DELETE CASCADE", false, 0, "failed; parents ; links 5>-; rows below 5; audit deleted 5; lost 0; not passed I4")]
    [InlineData("CASCADE", Id, ToId + " ON DELETE CASCADE", false, 1, "failed; parents 1; links 1>1,5>-; rows below 1,5; audit deleted 4; lost 0; not passed I4")]
    [InlineData("SET NULL", Id, ToId + " ON DELETE SET NULL", false, 0, "done; parents ; links 1>-,2>-,3>-,4>-,5>-; rows below 1,2,3,4,5; audit deleted 1,updated 4; lost 0; not passed ")]
    [InlineData("SET NULL", Id, ToId + " ON DELETE SET NULL", false, 1, "done; parents 1; links 1>1,2>-,3>-,4>-,5>-; rows below 1,2,3,4,5; audit deleted 1,updated 3; lost 0; not passed ")]
    [InlineData("SET DEFAULT", Id, ToId + " ON DELETE SET DEFAULT", false, 1, "done; parents 1; links 1>1,2>1,3>1,4>1,5>-; rows below 1,2,3,4,5; audit deleted 1,updated 3; lost 0; not passed ")]
    [InlineData("NO ACTION", Id, ToId, false, 0, "key-blocks-delete; parents 1,2,3,4; links 1>1,2>2,3>3,4>4,5>-,9>4; rows below 1,2,3,4,5; audit ; lost 0; not passed ")]
    [InlineData("NO ACTION", Id, ToId, false, 1, "key-blocks-delete; parents 1,2,3,4; links 1>1,2>2,3>3,4>4,5>-,9>4; rows below 1,2,3,4,5; audit ; lost 0; not passed ")]
    [InlineData("NO ACTION, required", RequiredId, ToId, false, 0, "key-blocks-delete; parents 1,2,3,4; links 1>1,2>2,3>3,4>4,9>4; rows below 1,2,3,4; audit ; lost 0; not passed ")]
    [InlineData("NO ACTION, required", RequiredId, ToId, false, 1, "key-blocks-delete; parents 1,2,3,4; links 1>1,2>2,3>3,4>4,9>4; rows below 1,2,3,4; audit ; lost 0; not passed ")]
    [InlineData("NO ACTION, kept record", Id, ToId, true, 1, "key-blocks-delete; parents 1,2,3,4; links 1>1,2>2,3>3,4>4,5>-,9>4; rows below 1,2,3,4,5; audit ; lost 0; not passed ")]
    [InlineData("CASCADE, kept record", Id, ToId + " ON DELETE CASCADE", true, 1, "failed; parents 1; links 1>1,5>-; rows below 1,5; audit deleted 4; lost 0; not passed I4")]
    [InlineData("not on Id, CASCADE", "PCode int NULL", ToCode + " ON DELETE CASCADE", false, 1, "failed; parents 1; links 1>1,5>-; rows below 1,5; audit deleted 4; lost 0; not passed I4")]
    [InlineData("not on Id, SET NULL", "PCode int NULL", ToCode + " ON DELETE SET NULL", false, 1, "done; parents 1; links 1>1,2>-,3>-,4>-,5>-; rows below 1,2,3,4,5; audit deleted 1,updated 3; lost 0; not passed ")]
    [InlineData("not on Id, NO ACTION", "PCode int NULL", ToCode, false, 1, "failed; parents 1,2,3,4; links 1>1,2>2,3>3,4>4,5>-; rows below 1,2,3,4,5; audit deleted 1; lost 0; not passed I4")]
    [InlineData("two columns, SET NULL", "PId uniqueidentifier NULL, PCode int NULL", ToTwoColumns + " ON DELETE SET NULL", false, 1, "done; parents 1; links 1>1,2>-,3>-,4>-,5>-; rows below 1,2,3,4,5; audit deleted 1,updated 3; lost 0; not passed ")]
    [InlineData("two columns, NO ACTION", "PId uniqueidentifier NULL, PCode int NULL", ToTwoColumns, false, 1, "failed; parents 1,2,3,4; links 1>1,2>2,3>3,4>4,5>-; rows below 1,2,3,4,5; audit deleted 1; lost 0; not passed I4")]
    public async Task RowsThatStayAndPointAtRowsThatGoEndTheWayTheKeySays(string name, string column, string key, bool keeps, int staying, string expected)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var world = await World.CreateAsync(db, column, key, name == "SET DEFAULT");

        var result = await world.RunAsync(staying, keeps);

        Assert.Equal(expected, await world.DescribeAsync(result));
        if (result.Steps.Any(step => step.Table == db.Parent && step.Status == "done"))
        {
            string path = staying == 0 ? Truncated : name.Contains("NO ACTION", StringComparison.Ordinal) ? Carried : Batched;
            Assert.StartsWith(path, await world.PathAsync(), StringComparison.Ordinal);
            Assert.Equal(4 - staying, result.Steps.Single(step => step.Table == db.Parent).AffectedRows);
        }

        if (result.Status == CleanupRunStatus.KeyBlocksDelete)
        {
            Assert.Contains(result.Notes, note => note.Contains($"{world.Link}.PId -> {db.Parent}: {4 - staying} row(s)", StringComparison.Ordinal));
        }

        Assert.Equal("enabled, trusted", await world.KeyStateAsync());
    }

    [SkippableTheory]
    [InlineData(Id, ToId + " ON DELETE SET NULL")]
    [InlineData("PCode int NULL", ToCode)]
    [InlineData("PId uniqueidentifier NULL, PCode int NULL", ToTwoColumns)]
    public async Task AKeyNoRowPointsThroughDoesNotChangeThePath(string column, string key)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var world = await World.CreateAsync(db, column, key, false);
        await db.SqlAsync($"UPDATE [{world.Link}] SET {string.Join(", ", column.Split(", ").Select(one => one.Split(' ')[0] + " = NULL"))} WHERE Number <> 1");

        var result = await world.RunAsync(1, false);

        Assert.StartsWith("done; parents 1; links 1>1,2>-,3>-,4>-,5>-;", await world.DescribeAsync(result), StringComparison.Ordinal);
        Assert.StartsWith(Carried, await world.PathAsync(), StringComparison.Ordinal);
        Assert.Equal("enabled, trusted", await world.KeyStateAsync());
    }

    [SkippableTheory]
    [InlineData(" ON DELETE SET NULL", 255, 1, 253, 0)]
    public async Task RowsPointedAtGoInSeveralBatchesToo(string rule, int links, int linked, int updated, int lost)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        var world = await World.CreateAsync(db, Id, ToId + rule, false);
        await db.SqlAsync($"""
            INSERT INTO [{db.Parent}] (Id, Number, Code) SELECT NEWID(), 1000 + n, 10000 + n FROM (SELECT TOP (250) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_columns) numbers;
            INSERT INTO [{world.Link}] (Id, Number, PId) SELECT NEWID(), Number, Id FROM [{db.Parent}] WHERE Number > 1000;
            """);

        var result = await world.RunAsync(1, false);

        Assert.Equal("done", result.Status);
        Assert.Equal("1", await NumbersAsync(db, db.Parent));
        Assert.Equal(links, await db.NumberAsync($"SELECT COUNT(*) FROM [{world.Link}]"));
        Assert.Equal(linked, await db.NumberAsync($"SELECT COUNT(*) FROM [{world.Link}] WHERE PId IS NOT NULL"));
        Assert.Equal(updated, await db.NumberAsync($"SELECT ISNULL(SUM(Changed), 0) FROM [{db.Audit}] WHERE RunStatus = 'updated'"));
        Assert.Equal(lost, await db.NumberAsync("SELECT ISNULL(SUM(CONVERT(bigint, State)), 0) FROM _ch_cleanup_materialized WHERE Stage = 'lost'"));
        Assert.True(result.Invariants.All(invariant => invariant.Passed));
        Assert.Equal(253, result.Steps.Single(step => step.Table == db.Parent).AffectedRows);
        Assert.StartsWith(rule.Length == 0 ? Carried : Batched, await world.PathAsync(), StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task RowsThatStayAndPointAtRowsThatGoInSeveralBatchesAreAllCountedInTheRefusal()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        var world = await World.CreateAsync(db, Id, ToId, false);
        await db.SqlAsync($"""
            INSERT INTO [{db.Parent}] (Id, Number, Code) SELECT NEWID(), 1000 + n, 10000 + n FROM (SELECT TOP (250) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_columns) numbers;
            INSERT INTO [{world.Link}] (Id, Number, PId) SELECT NEWID(), Number, Id FROM [{db.Parent}] WHERE Number > 1000;
            """);
        long parents = await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]");
        long links = await db.NumberAsync($"SELECT COUNT(*) FROM [{world.Link}]");

        var result = await world.RunAsync(1, false);

        Assert.Equal(CleanupRunStatus.KeyBlocksDelete, result.Status);
        Assert.Equal(parents, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
        Assert.Equal(links, await db.NumberAsync($"SELECT COUNT(*) FROM [{world.Link}]"));
        Assert.Contains(result.Notes, note => note.Contains($"{world.Link}.PId -> {db.Parent}: 253 row(s)", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task EveryKeyThatHoldsTheDeleteBackIsNamedInTheRefusalHoweverManyThereAre()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        for (int number = 1; number <= 10; number++)
        {
            string holder = db.Extra("holder" + number);
            await db.SqlAsync($"""
                CREATE TABLE [{holder}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ParentId uniqueidentifier NOT NULL REFERENCES [{db.Parent}](Id));
                INSERT INTO [{holder}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}];
                """);
        }

        string parents = await NumbersAsync(db, db.Parent);

        var result = await db.ExecuteAsync(await db.PlanAsync(db.Step(1, db.Parent)), db.Profile(await IdsAsync(db, db.Parent, 1)));

        Assert.Equal(CleanupRunStatus.KeyBlocksDelete, result.Status);
        Assert.Equal(parents, await NumbersAsync(db, db.Parent));
        for (int number = 1; number <= 10; number++)
        {
            string holder = db.Extra("holder" + number);
            Assert.Equal(parents, await NumbersAsync(db, holder));
            Assert.Contains(result.Notes, note => note.Contains($"{holder}.ParentId -> {db.Parent}: 2 row(s)", StringComparison.Ordinal));
        }
    }

    [SkippableFact]
    public async Task AKeyDroppedBeforeTheServerRefusedIsNotDroppedASecondTime()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}]");
        string key = await db.ForeignKeyNameAsync();
        var refusing = CleanupBreakingCall<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), nameof(ICleanupDataRepository.TruncateTableAsync), 1, () => db.SqlAsync("THROW 51000, 'refused on purpose', 1;"));

        var result = await db.ExecuteAsync(
            await db.PlanAsync(db.Step(1, db.Parent), db.Step(2, db.Child, CleanupAction.DeleteLinkedRows)),
            executor: db.Executor(data: refusing));

        Assert.True(result.Status == "done", string.Join("; ", result.Steps.Select(step => step.Message)));
        Assert.Contains(result.Notes, note => note.Contains("refused on purpose", StringComparison.Ordinal));
        Assert.Equal("", await NumbersAsync(db, db.Parent));
        Assert.Equal("", await NumbersAsync(db, db.Child));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM sys.foreign_keys WHERE name = '{key}' AND is_disabled = 0 AND is_not_trusted = 0"));
    }

    [SkippableTheory]
    [InlineData(0, true, "failed; parents 1,2,3,4", "enabled, trusted")]
    [InlineData(250, true, "done; parents 1", "enabled, untrusted")]
    [InlineData(0, false, "done; parents 1", "disabled, untrusted")]
    public async Task ARowThatStaysAndPointsAtARowThatGoesInTheSameTable(int more, bool enabled, string expected, string state)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        await db.SeedParentsAsync(more);
        string key = db.Extra("selfkey");
        await db.SqlAsync($"""
            INSERT INTO [{db.Parent}] (Id, Number) VALUES (NEWID(), 4);
            ALTER TABLE [{db.Parent}] ADD UpperId uniqueidentifier NULL CONSTRAINT [{key}] REFERENCES [{db.Parent}](Id);
            """);
        await db.SqlAsync($"UPDATE c SET UpperId = u.Id FROM [{db.Parent}] c JOIN [{db.Parent}] u ON u.Number = c.Number + 1");
        if (!enabled)
        {
            await db.SqlAsync($"ALTER TABLE [{db.Parent}] NOCHECK CONSTRAINT [{key}]");
        }

        var result = await db.ExecuteAsync(await db.PlanAsync(db.Step(1, db.Parent)), db.Profile(await IdsAsync(db, db.Parent, 1)));

        Assert.True(expected == $"{result.Status}; parents {await NumbersAsync(db, db.Parent)}", $"{result.Status}; parents {await NumbersAsync(db, db.Parent)}: {string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes))}");
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}] WHERE Number = 1 AND UpperId IS NOT NULL"));
        if (result.Status == "done")
        {
            Assert.StartsWith(Carried, (string?)await db.ScalarAsync("SELECT Message FROM _ch_cleanup_step WHERE StepNumber = 1"), StringComparison.Ordinal);
        }

        Assert.Equal(state, (string?)await db.ScalarAsync($"SELECT CONCAT(IIF(is_disabled = 1, 'disabled', 'enabled'), ', ', IIF(is_not_trusted = 1, 'untrusted', 'trusted')) FROM sys.foreign_keys WHERE name = '{key}'") ?? "missing");
    }

    [SkippableTheory]
    [InlineData("nothing stays", "1>2,2>3,3>,4>2", "", "done; rows ; not passed ", Truncated)]
    [InlineData("the rows that stay point at nothing that goes", "1>,2>3,3>,4>2", "1", "done; rows 1>; not passed ", Carried)]
    [InlineData("the rows that stay point at each other", "1>2,2>,3>2,4>3,5>4", "1,2", "done; rows 1>2,2>; not passed ", Carried)]
    [InlineData("more than half stays", "1>,2>1,3>1,4>2", "1,2,3", "done; rows 1>,2>1,3>1; not passed ", Batched)]
    [InlineData("a row that stays points at one that goes", "1>2,2>3,3>,4>2", "1", "done; rows 1>2,2>3,3>; not passed ", Batched)]
    [InlineData("a loop, nothing stays", "1>2,2>1,3>3,4>3", "", "done; rows ; not passed ", Truncated)]
    [InlineData("a loop, the rows that stay point at nothing that goes", "1>,2>3,3>2,4>4", "1", "done; rows 1>; not passed ", Carried)]
    [InlineData("a loop, a row that stays points at one that goes", "1>2,2>,3>3,4>5,5>4,6>4", "1", "done; rows 1>2,2>; not passed ", Batched)]
    [InlineData("a loop, more than half stays", "1>,2>,3>,4>4", "1,2,3", "done; rows 1>,2>,3>; not passed ", Batched)]
    public async Task TheChainOfATableDecidesItsPath(string name, string rows, string staying, string expected, string path)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string chain = db.Extra("chain");
        await db.SqlAsync($"CREATE TABLE [{chain}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, UpperId uniqueidentifier NULL REFERENCES [{chain}](Id))");
        var links = rows.Split(',').Select(row => row.Split('>')).ToList();
        await db.SqlAsync($"INSERT INTO [{chain}] (Id, Number) VALUES {string.Join(", ", links.Select(link => $"(NEWID(), {link[0]})"))}");
        foreach (string[] link in links.Where(link => link[1].Length > 0))
        {
            await db.SqlAsync($"UPDATE [{chain}] SET UpperId = (SELECT Id FROM [{chain}] WHERE Number = {link[1]}) WHERE Number = {link[0]}");
        }

        var kept = new List<string>();
        foreach (string number in staying.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            kept.AddRange((await IdsAsync(db, chain, int.Parse(number)))[chain]);
        }

        var result = await db.ExecuteAsync(
            await db.PlanAsync(db.Step(1, chain) with { SelfReferenceColumn = "UpperId" }),
            db.Profile(new Dictionary<string, IReadOnlyList<string>> { [chain] = kept }));

        string left = (string)(await db.ScalarAsync($"SELECT ISNULL(STRING_AGG(CONCAT(c.Number, '>', u.Number), ',') WITHIN GROUP (ORDER BY c.Number), '') FROM [{chain}] c LEFT JOIN [{chain}] u ON u.Id = c.UpperId"))!;
        string failed = string.Join(",", result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Name[..2]));
        string notes = string.Join(" | ", result.Notes.Where(note => note.Contains(chain, StringComparison.Ordinal)));
        Assert.True(expected == $"{result.Status}; rows {left}; not passed {failed}", $"{name}: {result.Status}; rows {left}; not passed {failed}; affected {result.RowsAffected}; notes {notes}; {result.Invariants.Last().Observed}");
        Assert.StartsWith(path, (string?)await db.ScalarAsync("SELECT Message FROM _ch_cleanup_step WHERE StepNumber = 1"), StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task ARowOfAnotherTableDoesNotSendAChainedTableToBatches()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"ALTER TABLE [{db.Parent}] ADD UpperId uniqueidentifier NULL REFERENCES [{db.Parent}](Id)");
        await db.SqlAsync($"""
            UPDATE c SET UpperId = u.Id FROM [{db.Parent}] c JOIN [{db.Parent}] u ON u.Number = c.Number - 1;
            INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), Number, IIF(Number = 3, NULL, Id) FROM [{db.Parent}];
            """);

        var result = await db.ExecuteAsync(await db.PlanAsync(db.Step(1, db.Parent) with { SelfReferenceColumn = "UpperId" }, db.Step(2, db.Child, CleanupAction.DeleteLinkedRows)));

        Assert.True(result.Status == "done", string.Join("; ", result.Steps.Select(step => step.Message)));
        Assert.Equal("", await NumbersAsync(db, db.Parent));
        Assert.Equal("3", await NumbersAsync(db, db.Child));
        Assert.Equal(Truncated, (string?)await db.ScalarAsync("SELECT Message FROM _ch_cleanup_step WHERE StepNumber = 1"));
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.foreign_keys WHERE is_not_trusted = 1 OR is_disabled = 1"));
    }

    [SkippableTheory]
    [InlineData(" ON DELETE SET NULL", nameof(ICleanupDataRepository.DeleteGoingRowsPointedAtAsync), 2, false)]
    [InlineData(" ON DELETE SET NULL", nameof(ICleanupDataRepository.DeleteGoingRowsPointedAtAsync), 2, true)]
    [InlineData("", nameof(ICleanupDataRepository.CopyStayingRowsAsync), 1, false)]
    [InlineData("", nameof(ICleanupDataRepository.CopyStayingRowsAsync), 1, true)]
    [InlineData("", nameof(ICleanupDataRepository.PutRowsBackAsync), 1, false)]
    [InlineData("", nameof(ICleanupDataRepository.PutRowsBackAsync), 1, true)]
    public async Task ARunStoppedWhileTheKeysActEndsTheSame(string rule, string call, int onCall, bool cancelled)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        var world = await World.CreateAsync(db, Id, ToId + rule, false);
        await db.SqlAsync($"""
            INSERT INTO [{db.Parent}] (Id, Number, Code) SELECT NEWID(), 1000 + n, 10000 + n FROM (SELECT TOP (250) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_columns) numbers;
            INSERT INTO [{world.Link}] (Id, Number, PId, OwnerId) SELECT NEWID(), Number, Id, NULL FROM [{db.Parent}] WHERE Number > 1000;
            """);
        var breaking = db.Executor(data: CleanupBreakingCall<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), call, onCall));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await world.RunAsync(1, false, breaking, rule.Length == 0));
        if (cancelled)
        {
            await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token);
            Assert.Equal("enabled, trusted", await world.KeyStateAsync());
        }

        var result = await world.RunAsync(1, false, linksGoWithTheirRecord: rule.Length == 0);

        Assert.True(result.Status == "done", string.Join("; ", result.Steps.Select(step => step.Message)));
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Observed));
        Assert.Equal("1", await NumbersAsync(db, db.Parent));
        Assert.Equal(rule.Length == 0 ? 2 : 255, await db.NumberAsync($"SELECT COUNT(*) FROM [{world.Link}]"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{world.Link}] WHERE PId IS NOT NULL"));
        Assert.Equal("enabled, trusted", await world.KeyStateAsync());
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_schema_change WHERE RevertedOn IS NULL"));
    }

    private static async Task<string> NumbersAsync(CleanupIntegrationDatabase db, string table)
    {
        return (string)(await db.ScalarAsync($"SELECT ISNULL(STRING_AGG(CONVERT(varchar(max), Number), ',') WITHIN GROUP (ORDER BY Number), '') FROM [{table}]"))!;
    }

    private static async Task<Dictionary<string, IReadOnlyList<string>>> IdsAsync(CleanupIntegrationDatabase db, string table, int number)
    {
        return new Dictionary<string, IReadOnlyList<string>> { [table] = [((Guid)(await db.ScalarAsync($"SELECT Id FROM [{table}] WHERE Number = {number}"))!).ToString()] };
    }

    private sealed class World
    {
        private readonly CleanupIntegrationDatabase _db;
        private bool _required;

        private World(CleanupIntegrationDatabase db)
        {
            _db = db;
        }

        public string Link => _db.Extra("link");

        private string Owner => _db.Extra("owner");

        private string Below => _db.Extra("below");

        private string Key => _db.Extra("key");

        public static async Task<World> CreateAsync(CleanupIntegrationDatabase db, string column, string key, bool hasDefault)
        {
            var world = new World(db) { _required = column.Contains("NOT NULL", StringComparison.Ordinal) };
            string names = string.Join(", ", column.Split(", ").Select(one => one.Split(' ')[0]));
            await db.SqlAsync($"INSERT INTO [{db.Parent}] (Id, Number) VALUES (NEWID(), 4); ALTER TABLE [{db.Parent}] ADD Code int NULL;");
            await db.SqlAsync($"""
                UPDATE [{db.Parent}] SET Code = Number * 10;
                ALTER TABLE [{db.Parent}] ALTER COLUMN Code int NOT NULL;
                """);
            await db.SqlAsync($"""
                ALTER TABLE [{db.Parent}] ADD UNIQUE (Code);
                ALTER TABLE [{db.Parent}] ADD UNIQUE (Id, Code);
                CREATE TABLE [{world.Owner}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL);
                INSERT INTO [{world.Owner}] (Id, Number) VALUES (NEWID(), 1);
                CREATE TABLE [{world.Link}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, {column}, OwnerId uniqueidentifier NULL REFERENCES [{world.Owner}](Id));
                CREATE TABLE [{world.Below}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, LinkId uniqueidentifier NOT NULL REFERENCES [{world.Link}](Id) ON DELETE CASCADE);
                """);
            if (hasDefault)
            {
                await db.SqlAsync($"DECLARE @sql nvarchar(max) = (SELECT CONCAT('ALTER TABLE [{world.Link}] ADD DEFAULT ''', Id, ''' FOR PId') FROM [{db.Parent}] WHERE Number = 1); EXEC sp_executesql @sql;");
            }

            string values = names.Replace("PId", "p.Id", StringComparison.Ordinal).Replace("PCode", "p.Code", StringComparison.Ordinal);
            await db.SqlAsync($"""
                INSERT INTO [{world.Link}] (Id, Number, {names}, OwnerId) SELECT NEWID(), p.Number, {values}, NULL FROM [{db.Parent}] p;
                INSERT INTO [{world.Link}] (Id, Number, {names}, OwnerId) SELECT NEWID(), 9, {values}, (SELECT Id FROM [{world.Owner}]) FROM [{db.Parent}] p WHERE p.Number = 4;
                ALTER TABLE [{world.Link}] WITH CHECK ADD CONSTRAINT [{world.Key}] FOREIGN KEY {string.Format(key, db.Parent)};
                """);
            if (!world._required)
            {
                await db.SqlAsync($"INSERT INTO [{world.Link}] (Id, Number, {names}) SELECT NEWID(), 5, {string.Join(", ", names.Split(", ").Select(_ => "NULL"))}");
            }

            await db.SqlAsync($"INSERT INTO [{world.Below}] (Id, Number, LinkId) SELECT NEWID(), Number, Id FROM [{world.Link}] WHERE Number <> 9");
            await db.SqlAsync($"""
                CREATE TRIGGER [{db.Trigger}] ON [{world.Link}] AFTER UPDATE, DELETE AS
                BEGIN
                    SET NOCOUNT ON;
                    INSERT INTO [{db.Audit}] (Changed, RunStatus) SELECT COUNT(*), IIF(EXISTS (SELECT 1 FROM inserted), 'updated', 'deleted') FROM deleted;
                END
                """);
            return world;
        }

        public async Task<CleanupRunResult> RunAsync(int staying, bool keepsTheThirdLink, ICleanupExecutor? executor = null, bool linksGoWithTheirRecord = false)
        {
            var kept = new Dictionary<string, IReadOnlyList<string>>();
            if (staying == 1)
            {
                kept = await IdsAsync(_db, _db.Parent, 1);
            }

            if (keepsTheThirdLink)
            {
                kept[Link] = (await IdsAsync(_db, Link, 3))[Link];
            }

            CleanupPlanStep[] steps = linksGoWithTheirRecord
                ?
                [
                    _db.Step(1, Link, CleanupAction.DeleteLinkedRows) with { Column = "OwnerId", ParentTable = Owner },
                    _db.Step(2, Link, CleanupAction.DeleteLinkedRows) with { Column = "PId", ParentTable = _db.Parent },
                    _db.Step(3, Owner),
                    _db.Step(4, _db.Parent),
                ]
                :
                [
                    _db.Step(1, Link, CleanupAction.DeleteLinkedRows) with { Column = "OwnerId", ParentTable = Owner },
                    _db.Step(2, Owner),
                    _db.Step(3, _db.Parent),
                ];
            return await _db.ExecuteAsync(await _db.PlanAsync(steps), _db.Profile(kept), executor: executor);
        }

        public async Task<string> DescribeAsync(CleanupRunResult result)
        {
            bool byCode = await _db.NumberAsync($"SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('{Link}') AND name = 'PId'") == 0;
            string links = (string)(await _db.ScalarAsync($"SELECT ISNULL(STRING_AGG(CONCAT(c.Number, '>', ISNULL(CONVERT(varchar(9), p.Number), '-')), ',') WITHIN GROUP (ORDER BY c.Number), '') FROM [{Link}] c LEFT JOIN [{_db.Parent}] p ON {(byCode ? "p.Code = c.PCode" : "p.Id = c.PId")}"))!;
            string audit = (string)(await _db.ScalarAsync($"SELECT ISNULL(STRING_AGG(CONCAT(a.RunStatus, ' ', a.Changed), ',') WITHIN GROUP (ORDER BY a.RunStatus), '') FROM (SELECT RunStatus, SUM(Changed) AS Changed FROM [{_db.Audit}] WHERE Changed > 0 GROUP BY RunStatus) a"))!;
            long lost = await _db.NumberAsync("SELECT ISNULL(SUM(CONVERT(bigint, State)), 0) FROM _ch_cleanup_materialized WHERE Stage = 'lost'");
            string failed = string.Join(",", result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Name[..2]));
            return $"{result.Status}; parents {await NumbersAsync(_db, _db.Parent)}; links {links}; rows below {await NumbersAsync(_db, Below)}; audit {audit}; lost {lost}; not passed {failed}";
        }

        public async Task<string> PathAsync()
        {
            return (string)(await _db.ScalarAsync("SELECT ISNULL(Message, '') FROM _ch_cleanup_step WHERE StepNumber = 3"))!;
        }

        public async Task<string> KeyStateAsync()
        {
            return (string?)await _db.ScalarAsync($"SELECT CONCAT(IIF(is_disabled = 1, 'disabled', 'enabled'), ', ', IIF(is_not_trusted = 1, 'untrusted', 'trusted')) FROM sys.foreign_keys WHERE name = '{Key}'") ?? "missing";
        }
    }
}
