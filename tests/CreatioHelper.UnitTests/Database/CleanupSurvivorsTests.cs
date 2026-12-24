using System.Reflection;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupSurvivorsTests
{
    private static readonly CleanupRowFilter BeforeTheYear2024 = new(CleanupDateOperator.Before, new DateTime(2024, 1, 1));

    public static IEnumerable<object[]> EveryChoiceOf(int flags)
    {
        return Enumerable.Range(0, 1 << flags).Select(choice => Enumerable.Range(0, flags).Select(flag => (object)((choice >> flag & 1) == 1)).ToArray());
    }

    [SkippableFact]
    public async Task AWholeTableIsEmptiedAndAChildWithNoLinkStays()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await AddChildAsync(db, 1, Row(db.Parent, 1));
        await AddChildAsync(db, 2, "NULL");
        await db.WatchDeleteListTablesAsync();

        var result = await ResolveAsync(db, [Link(db, 1, db.Child, "ParentId", db.Parent), db.Step(2, db.Parent)]);

        Assert.Null(result.Refusal);
        Assert.Equal(CleanupStayKind.NothingStays, result.Tables[db.Parent].Kind);
        Assert.Equal(CleanupStayKind.BySet, result.Tables[db.Child].Kind);
        Assert.Equal(1, result.Tables[db.Child].StayingRows);
        Assert.Equal(1, result.StayingRowsInSets);
        Assert.Equal("2", await StayingAsync(db, result, db.Child));
        Assert.Contains(result.Notes, note => note.Contains("1 table(s) are emptied, 0 keep every row, 0 keep the rows a condition names, 1 keep listed rows: 1 row(s) are listed", StringComparison.Ordinal));
        Assert.Empty(await db.DeleteListTablesEverCreatedAsync());
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.tables WHERE name LIKE '[_]ch[_]k%'"));
        Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
    }

    [SkippableFact]
    public async Task ATableNothingReachesKeepsEveryRowAndATableThatLosesEveryRowIsEmptied()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string log = db.Extra("log");
        await db.SqlAsync($"""
            CREATE TABLE [{log}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ParentId uniqueidentifier NULL REFERENCES [{db.Parent}](Id));
            INSERT INTO [{log}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}];
            """);
        await AddChildAsync(db, 1, "NULL");

        var result = await ResolveAsync(db, [Link(db, 1, db.Child, "ParentId", db.Parent), Link(db, 2, log, "ParentId", db.Parent), db.Step(3, db.Parent)]);

        Assert.Equal(CleanupStayKind.EverythingStays, result.Tables[db.Child].Kind);
        Assert.Equal(CleanupStayKind.NothingStays, result.Tables[log].Kind);
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.tables WHERE name LIKE '[_]ch[_]stay[_]%'"));
    }

    [SkippableFact]
    public async Task TheDataOfARecordKeptWithItsDataStaysAgainstAnotherDeletedParent()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string owner = await AddOwnerAsync(db);
        string grandchild = await AddGrandchildAsync(db, "NULL");
        await AddChildAsync(db, 1, Row(db.Parent, 1), ("OwnerId", Row(owner, 1)));
        await AddChildAsync(db, 2, Row(db.Parent, 2), ("OwnerId", Row(owner, 1)));
        await AddChildAsync(db, 3, Row(db.Parent, 1));
        await AddGrandchildrenAsync(db, grandchild);

        var result = await ResolveAsync(db,
            [
                Link(db, 1, grandchild, "ChildId", db.Child),
                Link(db, 2, db.Child, "ParentId", db.Parent),
                Link(db, 3, db.Child, "OwnerId", owner),
                db.Step(4, owner),
                db.Step(5, db.Parent)
            ],
            db.Profile(await IdsAsync(db, db.Parent, 1)));

        Assert.Equal(CleanupStayKind.ByCondition, result.Tables[db.Parent].Kind);
        Assert.Equal("1", await StayingAsync(db, result, db.Parent));
        Assert.Equal(CleanupStayKind.NothingStays, result.Tables[owner].Kind);
        Assert.Equal("1,3", await StayingAsync(db, result, db.Child));
        Assert.Equal("1,3", await StayingAsync(db, result, grandchild));
    }

    [SkippableFact]
    public async Task ARecordKeptWithoutItsDataStaysAndItsChildrenGoWithTheirOwnChildren()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string grandchild = await AddGrandchildAsync(db, "NULL");
        await AddChildAsync(db, 1, Row(db.Parent, 1));
        await AddChildAsync(db, 2, Row(db.Parent, 2));
        await AddChildAsync(db, 3, "NULL");
        await AddGrandchildrenAsync(db, grandchild);
        var kept = await IdsAsync(db, db.Parent, 1);

        var result = await ResolveAsync(db,
            [Link(db, 1, grandchild, "ChildId", db.Child), Link(db, 2, db.Child, "ParentId", db.Parent), db.Step(3, db.Parent)],
            db.Profile(kept, kept));

        Assert.Equal("1", await StayingAsync(db, result, db.Parent));
        Assert.Equal("3", await StayingAsync(db, result, db.Child));
        Assert.Equal("3", await StayingAsync(db, result, grandchild));
    }

    [SkippableFact]
    public async Task ARecordKeptWithoutItsDataLosesItsChildrenOnlyWhenALinkReachesIt()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string grandchild = await AddGrandchildAsync(db, "NULL");
        await AddChildAsync(db, 1, Row(db.Parent, 1));
        await AddChildAsync(db, 2, "NULL");
        await AddChildAsync(db, 3, Row(db.Parent, 1));
        await AddGrandchildrenAsync(db, grandchild);
        var kept = new Dictionary<string, IReadOnlyList<string>>
        {
            [db.Child] = [.. (await IdsAsync(db, db.Child, 1))[db.Child], .. (await IdsAsync(db, db.Child, 2))[db.Child]]
        };

        var result = await ResolveAsync(db,
            [Link(db, 1, grandchild, "ChildId", db.Child), Link(db, 2, db.Child, "ParentId", db.Parent), db.Step(3, db.Parent)],
            db.Profile(kept, kept));

        Assert.Equal("1,2", await StayingAsync(db, result, db.Child));
        Assert.Equal("1", await NumbersAsync(db, $"SELECT c.Number FROM [_ch_stay_{db.Child}] s JOIN [{db.Child}] c ON c.Id = s.Id WHERE s.DropsData = 1"));
        Assert.Equal("2", await StayingAsync(db, result, grandchild));
    }

    [SkippableTheory]
    [InlineData("NULL", false)]
    [InlineData("NOT NULL", false)]
    [InlineData("NULL", true)]
    [InlineData("NOT NULL", true)]
    public async Task AHeldRowThatPointsAtARecordKeptWithoutItsDataStaysWithoutAConflict(string nullability, bool parentInASet)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string owner = await AddOwnerAsync(db);
        await db.SqlAsync($"""
            ALTER TABLE [{db.Child}] ADD SecondId uniqueidentifier {nullability} REFERENCES [{db.Parent}](Id);
            ALTER TABLE [{db.Parent}] ADD OwnerId uniqueidentifier NULL REFERENCES [{owner}](Id);
            """);
        await AddChildAsync(db, 1, "NULL", ("SecondId", Row(db.Parent, 1)), ("OwnerId", Row(owner, 1)));
        await AddChildAsync(db, 2, "NULL", ("SecondId", Row(db.Parent, 1)));
        var dropped = await IdsAsync(db, db.Parent, 1);
        var kept = new Dictionary<string, IReadOnlyList<string>>(dropped) { [owner] = (await IdsAsync(db, owner, 1))[owner] };
        var steps = new List<CleanupPlanStep>
        {
            Link(db, 1, db.Child, "SecondId", db.Parent),
            Link(db, 2, db.Child, "OwnerId", owner),
            db.Step(3, db.Parent),
            db.Step(4, owner)
        };
        if (parentInASet)
        {
            steps.Add(Link(db, 5, db.Parent, "OwnerId", owner));
        }

        var result = await ResolveAsync(db, steps, db.Profile(kept, dropped));

        Assert.Null(result.Refusal);
        Assert.Equal(parentInASet || nullability == "NOT NULL" ? CleanupStayKind.BySet : CleanupStayKind.ByCondition, result.Tables[db.Parent].Kind);
        Assert.Equal("1", await StayingAsync(db, result, db.Parent));
        Assert.Equal("1", await StayingAsync(db, result, db.Child));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE Number = 1 AND SecondId = {Row(db.Parent, 1)}"));
    }

    [SkippableFact]
    public async Task InATableCycleOnlyRowsReachedFromADeletedRecordGo()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string other = db.Extra("other");
        await db.SqlAsync($"""
            CREATE TABLE [{other}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ChildId uniqueidentifier NULL REFERENCES [{db.Child}](Id));
            ALTER TABLE [{db.Child}] ADD OtherId uniqueidentifier NULL REFERENCES [{other}](Id);
            """);
        await AddChildAsync(db, 1, Row(db.Parent, 1));
        await AddChildAsync(db, 9, "NULL");
        for (int number = 1; number <= 4; number++)
        {
            await db.SqlAsync($"INSERT INTO [{other}] (Id, Number, ChildId) VALUES (NEWID(), {number}, {Row(db.Child, number)})");
            await AddChildAsync(db, number + 1, "NULL", ("OtherId", Row(other, number)));
        }

        await db.SqlAsync($"""
            INSERT INTO [{other}] (Id, Number, ChildId) VALUES (NEWID(), 9, {Row(db.Child, 9)});
            UPDATE [{db.Child}] SET OtherId = {Row(other, 9)} WHERE Number = 9;
            """);

        var result = await ResolveAsync(db,
        [
            Link(db, 1, db.Child, "ParentId", db.Parent),
            Link(db, 2, db.Child, "OtherId", other),
            Link(db, 3, other, "ChildId", db.Child),
            db.Step(4, db.Parent)
        ]);

        Assert.Equal("9", await StayingAsync(db, result, db.Child));
        Assert.Equal("9", await StayingAsync(db, result, other));
    }

    [SkippableFact]
    public async Task ATableWithoutAnIdIsDescribedByItsLinks()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string plain = db.Extra("plain");
        await db.SqlAsync($"""
            CREATE TABLE [{plain}] (Number int NOT NULL, ParentId uniqueidentifier NULL REFERENCES [{db.Parent}](Id), Kind int NULL);
            INSERT INTO [{plain}] (Number, ParentId, Kind) VALUES (1, {Row(db.Parent, 1)}, 7), (2, {Row(db.Parent, 2)}, 7), (3, NULL, 7), (4, {Row(db.Parent, 1)}, NULL);
            """);

        var result = await ResolveAsync(db,
            [Link(db, 1, plain, "ParentId", db.Parent) with { UsesStaging = false, FilterColumn = "Kind", FilterValue = "7" }, db.Step(2, db.Parent)],
            db.Profile(await IdsAsync(db, db.Parent, 2)));

        Assert.Equal(CleanupStayKind.ByCondition, result.Tables[plain].Kind);
        Assert.Equal(3, result.Tables[plain].StayingRows);
    }

    [SkippableFact]
    public async Task AnIdGoesWhenAnyRowWithItGoes()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string twins = db.Extra("twins");
        await db.SqlAsync($"""
            CREATE TABLE [{twins}] (Id uniqueidentifier NULL, Number int NOT NULL, ParentId uniqueidentifier NULL REFERENCES [{db.Parent}](Id));
            DECLARE @going uniqueidentifier = NEWID(), @staying uniqueidentifier = NEWID();
            INSERT INTO [{twins}] (Id, Number, ParentId) VALUES (@going, 1, {Row(db.Parent, 1)}), (@going, 2, NULL), (@staying, 3, NULL), (@staying, 4, NULL), (NULL, 5, {Row(db.Parent, 1)});
            """);

        var result = await ResolveAsync(db, [Link(db, 1, twins, "ParentId", db.Parent), db.Step(2, db.Parent)]);

        Assert.Equal(CleanupStayKind.BySet, result.Tables[twins].Kind);
        Assert.Equal("3,4", await StayingAsync(db, result, twins));
        Assert.Equal(3, result.Tables[twins].StayingRows);
    }

    [SkippableFact]
    public async Task ADateConditionIsAConditionAndHoldsTheDataOfTheRowsItKeeps()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string owner = await AddOwnerAsync(db);
        await db.SqlAsync($"""
            INSERT INTO [{db.Parent}] (Id, Number, CreatedOn) VALUES (NEWID(), 4, NULL);
            INSERT INTO [{db.Child}] (Id, Number, ParentId, OwnerId) SELECT NEWID(), Number, Id, {Row(owner, 1)} FROM [{db.Parent}];
            """);

        var result = await ResolveAsync(db,
        [
            Link(db, 1, db.Child, "ParentId", db.Parent),
            Link(db, 2, db.Child, "OwnerId", owner),
            db.Step(3, db.Parent) with { RowFilter = BeforeTheYear2024, HasCreatedOnColumn = true },
            db.Step(4, owner)
        ]);

        Assert.Equal(CleanupStayKind.ByCondition, result.Tables[db.Parent].Kind);
        Assert.Equal("2,3,4", await StayingAsync(db, result, db.Parent));
        Assert.Equal("2,3,4", await StayingAsync(db, result, db.Child));
    }

    [SkippableFact]
    public async Task ARowLimitEndsInsideRowsOfTheSameDate()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"""
            UPDATE [{db.Parent}] SET CreatedOn = '2020-01-01T10:20:30.1234567';
            INSERT INTO [{db.Parent}] (Id, Number, CreatedOn) SELECT NEWID(), n, '2020-01-01T10:20:30.1234567' FROM (VALUES (4), (5), (6)) v(n);
            INSERT INTO [{db.Parent}] (Id, Number, CreatedOn) VALUES (NEWID(), 7, NULL), (NEWID(), 8, '2021-01-01');
            INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}];
            """);
        string expected = await NumbersAsync(db, $"SELECT Number FROM (SELECT Number, ROW_NUMBER() OVER (ORDER BY CreatedOn, Id) AS Place FROM [{db.Parent}]) x WHERE Place > 4");

        var result = await ResolveAsync(db,
            [Link(db, 1, db.Child, "ParentId", db.Parent), db.Step(2, db.Parent) with { RowFilter = new CleanupRowFilter(MaxRows: 4), HasCreatedOnColumn = true }]);

        Assert.Equal(CleanupStayKind.ByCondition, result.Tables[db.Parent].Kind);
        Assert.Equal(4, result.Tables[db.Parent].StayingRows);
        Assert.Equal(expected, await StayingAsync(db, result, db.Parent));
        Assert.Equal(expected, await StayingAsync(db, result, db.Child));
    }

    [SkippableFact]
    public async Task ARowLimitPassesOverKeptRowsAndEndsInsideRowsWithNoDate()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"UPDATE [{db.Parent}] SET CreatedOn = NULL");
        string first = await NumbersAsync(db, $"SELECT TOP (1) Number FROM [{db.Parent}] ORDER BY Id");
        string last = await NumbersAsync(db, $"SELECT TOP (1) Number FROM [{db.Parent}] ORDER BY Id DESC");

        var result = await ResolveAsync(db,
            [db.Step(1, db.Parent) with { RowFilter = new CleanupRowFilter(MaxRows: 1), HasCreatedOnColumn = true }],
            db.Profile(await IdsAsync(db, db.Parent, int.Parse(first))));

        Assert.Equal(string.Join(",", new[] { first, last }.Order()), await StayingAsync(db, result, db.Parent));
    }

    [SkippableFact]
    public async Task ARowLimitOnANonUniqueIdCountsIdsByTheirOldestRow()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string twins = db.Extra("twins");
        await db.SqlAsync($"""
            CREATE TABLE [{twins}] (Id uniqueidentifier NOT NULL, Number int NOT NULL, CreatedOn datetime NULL);
            DECLARE @a uniqueidentifier = NEWID(), @b uniqueidentifier = NEWID(), @c uniqueidentifier = NEWID();
            INSERT INTO [{twins}] (Id, Number, CreatedOn) VALUES (@a, 1, '20240101'), (@a, 2, '2020-01-01T10:20:30.123'), (@b, 3, '2020-01-01T10:20:30.123'), (@b, 4, '20250101'), (@c, 5, NULL), (@c, 6, '20200201');
            """);
        string expected = await NumbersAsync(db, $"SELECT Number FROM [{twins}] WHERE Id NOT IN (SELECT TOP (1) Id FROM [{twins}] GROUP BY Id ORDER BY MIN(CreatedOn), Id)");

        var result = await ResolveAsync(db, [db.Step(1, twins) with { RowFilter = new CleanupRowFilter(MaxRows: 1), HasCreatedOnColumn = true }]);

        Assert.Equal(CleanupStayKind.BySet, result.Tables[twins].Kind);
        Assert.Equal(expected, await StayingAsync(db, result, twins));
        Assert.Equal(4, result.Tables[twins].StayingRows);
    }

    [SkippableFact]
    public async Task ARowLimitIsSharedByTheStepsOfATableAndOrdersByIdWithoutADate()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, Flag) SELECT NEWID(), n, IIF(n <= 2, 4, 0) FROM (VALUES (1), (2), (3), (4), (5)) v(n)");
        string expected = await NumbersAsync(db, $"SELECT Number FROM (SELECT Number, ROW_NUMBER() OVER (ORDER BY Id) AS Place FROM [{db.Child}]) x WHERE Place > 3");
        var limit = new CleanupRowFilter(MaxRows: 3);

        var result = await ResolveAsync(db,
            [db.Step(1, db.Child) with { RowFilter = limit, FilterColumn = "Flag", FilterValue = "4" }, db.Step(2, db.Child) with { RowFilter = limit }]);

        Assert.Equal(expected, await StayingAsync(db, result, db.Child));
    }

    [SkippableFact]
    public async Task TheNewestRowsStayAndHoldTheirData()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string owner = await AddOwnerAsync(db);
        await db.SqlAsync($"""
            UPDATE [{db.Parent}] SET CreatedOn = DATEFROMPARTS(2020 + Number, 1, 1);
            INSERT INTO [{db.Parent}] (Id, Number, CreatedOn) VALUES (NEWID(), 4, NULL);
            INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}];
            INSERT INTO [{db.Child}] (Id, Number, ParentId, OwnerId) SELECT NEWID(), 10 + Number, Id, {Row(owner, 1)} FROM [{db.Parent}];
            """);

        var result = await ResolveAsync(db,
            [
                Link(db, 1, db.Child, "ParentId", db.Parent),
                Link(db, 2, db.Child, "OwnerId", owner),
                db.Step(3, db.Parent) with { RowFilter = new CleanupRowFilter(KeepNewest: 2), HasCreatedOnColumn = true },
                db.Step(4, owner)
            ],
            db.Profile(await IdsAsync(db, db.Parent, 3)));

        Assert.Equal("2,3,4", await StayingAsync(db, result, db.Parent));
        Assert.Equal("2,3,4,12,13,14", await StayingAsync(db, result, db.Child));
    }

    [SkippableTheory]
    [MemberData(nameof(EveryChoiceOf), 3)]
    public async Task RowsHeldByAFilterKeepOrDropTheirDataAsTheChoiceSays(bool byDate, bool dropData, bool parentInASet)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string owner = await AddOwnerAsync(db);
        string grandchild = await AddFamilyAsync(db, owner);

        var result = await ResolveAsync(db, FamilySteps(db, owner, grandchild, Holding(byDate, dropData), parentInASet));

        Assert.Null(result.Refusal);
        Assert.Equal("2,3,4", await StayingAsync(db, result, db.Parent));
        string data = dropData ? "20" : "2,3,4,12,13,14,20";
        Assert.Equal(data, await StayingAsync(db, result, db.Child));
        Assert.Equal(data, await StayingAsync(db, result, grandchild));
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.tables WHERE name LIKE '[_]ch[_]k%'"));
        Assert.Contains(result.Notes, note => note.Contains("their linked data goes", StringComparison.Ordinal) == dropData && note.StartsWith("3 row(s)", StringComparison.Ordinal));
    }

    [SkippableTheory]
    [MemberData(nameof(EveryChoiceOf), 3)]
    public async Task ARecordKeptByHandFollowsTheChoiceMadeByHand(bool byDate, bool dropData, bool parentInASet)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string owner = await AddOwnerAsync(db);
        string grandchild = await AddFamilyAsync(db, owner);
        var dropped = await IdsAsync(db, db.Parent, 3);
        var kept = new Dictionary<string, IReadOnlyList<string>> { [db.Parent] = [.. (await IdsAsync(db, db.Parent, 2))[db.Parent], .. dropped[db.Parent]] };

        var result = await ResolveAsync(db, FamilySteps(db, owner, grandchild, Holding(byDate, dropData), parentInASet), db.Profile(kept, dropped));

        Assert.Equal("2,3,4", await StayingAsync(db, result, db.Parent));
        string data = dropData ? "2,12,20" : "2,4,12,14,20";
        Assert.Equal(data, await StayingAsync(db, result, db.Child));
        Assert.Equal(data, await StayingAsync(db, result, grandchild));
    }

    [SkippableTheory]
    [MemberData(nameof(EveryChoiceOf), 2)]
    public async Task ASystemChildOfARowHeldWithoutItsDataStaysAsForARecordKeptByHand(bool byDate, bool topInASet)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "SysItLink");
        string owner = await AddOwnerAsync(db);
        string top = db.Extra("top");
        await db.SqlAsync($"""
            CREATE TABLE [{top}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, CreatedOn datetime2 NULL, OwnerId uniqueidentifier NULL REFERENCES [{owner}](Id));
            INSERT INTO [{top}] (Id, Number, CreatedOn, OwnerId) SELECT NEWID(), Number, CreatedOn, {Row(owner, 1)} FROM [{db.Parent}];
            ALTER TABLE [{db.Parent}] ADD TopId uniqueidentifier NULL REFERENCES [{top}](Id);
            ALTER TABLE [{db.Child}] ADD TopId uniqueidentifier NULL REFERENCES [{top}](Id);
            """);
        await db.SqlAsync($"""
            UPDATE s SET TopId = t.Id FROM [{db.Parent}] s JOIN [{top}] t ON t.Number = s.Number;
            INSERT INTO [{db.Child}] (Id, Number, TopId) SELECT NEWID(), Number, Id FROM [{top}];
            """);
        var steps = new List<CleanupPlanStep>
        {
            Link(db, 1, db.Parent, "TopId", top),
            Link(db, 2, db.Child, "TopId", top),
            db.Step(3, top) with { RowFilter = Holding(byDate, true), HasCreatedOnColumn = true },
            db.Step(4, owner)
        };
        if (topInASet)
        {
            steps.Add(Link(db, 5, top, "OwnerId", owner) with { RowFilter = Holding(byDate, true), HasCreatedOnColumn = true });
        }

        var result = await ResolveAsync(db, steps);

        Assert.Equal("2,3", await StayingAsync(db, result, top));
        Assert.Equal("2,3", await StayingAsync(db, result, db.Parent));
        Assert.Equal(CleanupStayKind.NothingStays, result.Tables[db.Child].Kind);
    }
    [SkippableTheory]
    [MemberData(nameof(EveryChoiceOf), 1)]
    public async Task ARowLimitTakesTheSameRowsWhateverHappensToTheDataOfTheHeldOnes(bool dropData)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"INSERT INTO [{db.Parent}] (Id, Number, CreatedOn) VALUES (NEWID(), 4, NULL), (NEWID(), 5, '20210101'), (NEWID(), 6, '20220101');");

        var result = await ResolveAsync(db,
            [db.Step(1, db.Parent) with { RowFilter = BeforeTheYear2024 with { MaxRows = 2, DropData = dropData }, HasCreatedOnColumn = true }]);

        Assert.Equal("2,3,4,6", await StayingAsync(db, result, db.Parent));
    }

    [SkippableTheory]
    [MemberData(nameof(EveryChoiceOf), 1)]
    public async Task RowsOfAHierarchyHeldWithoutTheirDataAreNotTakenForRowsAboveStayingOnes(bool byDate)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"ALTER TABLE [{db.Parent}] ADD UpperId uniqueidentifier NULL REFERENCES [{db.Parent}](Id);");
        await db.SqlAsync($"""
            INSERT INTO [{db.Parent}] (Id, Number, CreatedOn) VALUES (NEWID(), 4, '20210101');
            UPDATE [{db.Parent}] SET UpperId = {Row(db.Parent, 1)} WHERE Number = 2;
            INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}];
            """);

        var result = await ResolveAsync(db,
            [
                Link(db, 1, db.Child, "ParentId", db.Parent),
                db.Step(2, db.Parent) with { SelfReferenceColumn = "UpperId", RowFilter = Holding(byDate, true), HasCreatedOnColumn = true }
            ]);

        Assert.Equal("1,2,3", await StayingAsync(db, result, db.Parent));
        Assert.Equal(1, result.Tables[db.Parent].RowsAbove);
        Assert.Equal(CleanupStayKind.NothingStays, result.Tables[db.Child].Kind);
    }

    [SkippableTheory]
    [MemberData(nameof(EveryChoiceOf), 2)]
    public async Task AFilterHoldsRowsOfATableWhoseIdIsNotUniqueOrIsMissing(bool byDate, bool dropData)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string twins = db.Extra("twins");
        await db.SqlAsync($"""
            CREATE TABLE [{twins}] (Id uniqueidentifier NULL, Number int NOT NULL, CreatedOn datetime NULL);
            DECLARE @a uniqueidentifier = NEWID();
            INSERT INTO [{twins}] (Id, Number, CreatedOn) VALUES (@a, 1, '20250101'), (@a, 2, '20250101'), (NEWID(), 3, '20200101'), (NULL, 4, NULL);
            """);

        var result = await ResolveAsync(db, [db.Step(1, twins) with { RowFilter = Holding(byDate, dropData), HasCreatedOnColumn = true }]);

        Assert.Equal("1,2", await StayingAsync(db, result, twins));
        Assert.Equal(3, result.Tables[twins].StayingRows);
    }
    [SkippableTheory]
    [MemberData(nameof(EveryChoiceOf), 2)]
    public async Task ARowLimitOfAChildTakesTheOldestRowsOfAParentThatStaysWithoutItsData(bool byDate, bool ordered)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string grandchild = await AddGrandchildAsync(db, "NULL");
        await db.SqlAsync($"ALTER TABLE [{db.Child}] ADD SecondId uniqueidentifier NULL REFERENCES [{db.Parent}](Id);");
        await AddDatedChildrenAsync(db, 1, 7, Row(db.Parent, 1), "NULL");
        await AddDatedChildrenAsync(db, 8, 10, Row(db.Parent, 3), Row(db.Parent, 1));
        await AddDatedChildrenAsync(db, 101, 1100, Row(db.Parent, 3), "NULL");
        await AddDatedChildrenAsync(db, 2000, 2000, "NULL", "NULL");
        await AddGrandchildrenAsync(db, grandchild);
        string order = ordered ? "CreatedOn, Id" : "Id";
        string expected = await NumbersAsync(db, $"SELECT Number FROM (SELECT Number, ROW_NUMBER() OVER (ORDER BY {order}) AS Place FROM [{db.Child}] WHERE Number BETWEEN 101 AND 1100) x WHERE Place > 50 UNION ALL SELECT 2000");

        var result = await ResolveAsync(db,
        [
            Link(db, 1, grandchild, "ChildId", db.Child),
            Link(db, 2, db.Child, "ParentId", db.Parent) with { RowFilter = new CleanupRowFilter(MaxRows: 50), HasCreatedOnColumn = ordered },
            Link(db, 3, db.Child, "SecondId", db.Parent),
            db.Step(4, db.Parent) with { RowFilter = Holding(byDate, true), HasCreatedOnColumn = true }
        ]);

        Assert.Equal(951, result.Tables[db.Child].StayingRows);
        Assert.Equal(expected, await NumbersAsync(db, $"SELECT c.Number FROM [_ch_stay_{db.Child}] s JOIN [{db.Child}] c ON c.Id = s.Id"));
        Assert.Equal(expected, await NumbersAsync(db, $"SELECT c.Number FROM [_ch_stay_{grandchild}] s JOIN [{grandchild}] c ON c.Id = s.Id"));
    }

    [SkippableFact]
    public async Task ARowLimitIsOneForTheWholeTableAndTheLinksOfAParentWithoutItsData()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await AddDatedChildrenAsync(db, 1, 5, Row(db.Parent, 1), "NULL", false);
        await AddDatedChildrenAsync(db, 11, 110, Row(db.Parent, 3), "NULL", false);
        await AddDatedChildrenAsync(db, 111, 210, "NULL", "NULL", false);
        await db.SqlAsync($"UPDATE [{db.Child}] SET CreatedOn = DATEADD(day, Number % 100, '20200101') WHERE Number > 10");
        string expected = await NumbersAsync(db, $"SELECT Number FROM (SELECT Number, ROW_NUMBER() OVER (ORDER BY CreatedOn, Id) AS Place FROM [{db.Child}] WHERE Number > 10) x WHERE Place > 50");
        var limit = new CleanupRowFilter(MaxRows: 50);

        var result = await ResolveAsync(db,
        [
            Link(db, 1, db.Child, "ParentId", db.Parent) with { RowFilter = limit, HasCreatedOnColumn = true },
            db.Step(2, db.Child) with { RowFilter = limit, HasCreatedOnColumn = true },
            db.Step(3, db.Parent) with { RowFilter = Holding(false, true), HasCreatedOnColumn = true }
        ]);

        Assert.Equal(150, result.Tables[db.Child].StayingRows);
        Assert.Equal(expected, await NumbersAsync(db, $"SELECT c.Number FROM [_ch_stay_{db.Child}] s JOIN [{db.Child}] c ON c.Id = s.Id"));
    }

    [SkippableFact]
    public async Task ALimitOfARecordKeptByHandWithoutItsDataPassesOverHeldRowsAndRowsBelowATakenRowGoToo()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"ALTER TABLE [{db.Child}] ADD UpperId uniqueidentifier NULL REFERENCES [{db.Child}](Id);");
        await AddDatedChildrenAsync(db, 1, 20, Row(db.Parent, 1), "NULL", false);
        await AddDatedChildrenAsync(db, 101, 120, "NULL", "NULL", false);
        await db.SqlAsync($"UPDATE [{db.Child}] SET CreatedOn = DATEADD(day, Number, '20200101')");
        await db.SqlAsync($"UPDATE [{db.Child}] SET UpperId = (SELECT u.Id FROM [{db.Child}] u WHERE u.Number = [{db.Child}].Number - 100) WHERE Number > 100");
        var kept = await IdsAsync(db, db.Parent, 1);
        kept[db.Child] = (await IdsAsync(db, db.Child, 2))[db.Child];

        var result = await ResolveAsync(db,
            [
                Link(db, 1, db.Child, "ParentId", db.Parent) with { RowFilter = new CleanupRowFilter(MaxRows: 3), HasCreatedOnColumn = true },
                Link(db, 2, db.Child, "UpperId", db.Child),
                db.Step(3, db.Parent)
            ],
            db.Profile(kept, await IdsAsync(db, db.Parent, 1)));

        Assert.Equal("2," + string.Join(",", Enumerable.Range(5, 16)) + ",102," + string.Join(",", Enumerable.Range(105, 16)), await StayingAsync(db, result, db.Child));
    }

    [SkippableTheory]
    [MemberData(nameof(EveryChoiceOf), 1)]
    public async Task AConditionOfAChildHoldsItsRowsWhenTheParentStaysWithoutItsData(bool byDate)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, CreatedOn, ParentId) SELECT NEWID(), n, IIF(n > 3, '20250101', '20200101'), {Row(db.Parent, 1)} FROM (VALUES (1), (2), (3), (4), (5)) v(n)");
        var kept = await IdsAsync(db, db.Parent, 1);

        var result = await ResolveAsync(db,
            [Link(db, 1, db.Child, "ParentId", db.Parent) with { RowFilter = Holding(byDate, false), HasCreatedOnColumn = true }, db.Step(2, db.Parent)],
            db.Profile(kept, kept));

        Assert.Equal("4,5", await StayingAsync(db, result, db.Child));
    }

    [SkippableFact]
    public async Task ARowLimitLeavesTheDataOfHeldRowsItDoesNotReach()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"""
            INSERT INTO [{db.Parent}] (Id, Number, CreatedOn) VALUES (NEWID(), 4, NULL), (NEWID(), 5, '20210101'), (NEWID(), 6, '20220101');
            INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}];
            """);

        var result = await ResolveAsync(db,
            [Link(db, 1, db.Child, "ParentId", db.Parent), db.Step(2, db.Parent) with { RowFilter = BeforeTheYear2024 with { MaxRows = 2, DropData = true }, HasCreatedOnColumn = true }]);

        Assert.Equal("2,3,4,6", await StayingAsync(db, result, db.Parent));
        Assert.Equal("2,3,6", await StayingAsync(db, result, db.Child));
    }

    private static async Task AddDatedChildrenAsync(CleanupIntegrationDatabase db, int from, int to, string parent, string second, bool hasSecond = true)
    {
        await db.SqlAsync($"""
            INSERT INTO [{db.Child}] (Id, Number, CreatedOn, ParentId{(hasSecond ? ", SecondId" : string.Empty)})
            SELECT NEWID(), n, DATEADD(day, n / 3, '20200101'), {parent}{(hasSecond ? ", " + second : string.Empty)}
            FROM (SELECT TOP ({to - from + 1}) {from} - 1 + CONVERT(int, ROW_NUMBER() OVER (ORDER BY (SELECT 1))) AS n FROM sys.all_columns) v;
            """);
    }

    [SkippableFact]
    public async Task AMissingParentIsAReasonOnlyForAnOrphanStep()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string grandchild = await AddGrandchildAsync(db, "NULL");
        await db.SqlAsync($"ALTER TABLE [{db.Child}] ADD LostId uniqueidentifier NULL, StrayId uniqueidentifier NULL, Kind int NULL;");
        await AddChildAsync(db, 1, "NULL", ("LostId", "NEWID()"), ("Kind", "7"));
        await AddChildAsync(db, 2, "NULL", ("LostId", "NEWID()"), ("Kind", "8"));
        await AddChildAsync(db, 3, "NULL", ("LostId", "NEWID()"), ("Kind", "NULL"));
        await AddChildAsync(db, 4, "NULL", ("LostId", Row(db.Parent, 1)), ("Kind", "7"));
        await AddChildAsync(db, 5, "NULL", ("StrayId", "NEWID()"));
        await AddGrandchildrenAsync(db, grandchild);

        var result = await ResolveAsync(db,
        [
            Link(db, 1, grandchild, "ChildId", db.Child),
            Link(db, 2, db.Child, "LostId", db.Parent, CleanupAction.DeleteOrphans) with { FilterColumn = "Kind", FilterValue = "7" },
            Link(db, 3, db.Child, "StrayId", db.Parent),
            db.Step(4, db.Parent)
        ]);

        Assert.Equal("2,3,4,5", await StayingAsync(db, result, db.Child));
        Assert.Equal("2,3,4,5", await StayingAsync(db, result, grandchild));
    }

    [SkippableFact]
    public async Task ATargetGoesWithItsOwnerAndTakesItsHoldersUnlessAnOwnerThatStaysPointsAtIt()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string owned = await AddOwnerAsync(db);
        string holder = db.Extra("holder");
        await db.SqlAsync($"""
            INSERT INTO [{owned}] (Id, Number) VALUES (NEWID(), 3), (NEWID(), 4);
            CREATE TABLE [{holder}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, TargetId uniqueidentifier NOT NULL REFERENCES [{owned}](Id));
            INSERT INTO [{holder}] (Id, Number, TargetId) SELECT NEWID(), Number, Id FROM [{owned}];
            """);
        await AddChildAsync(db, 1, Row(db.Parent, 1), ("OwnerId", Row(owned, 1)));
        await AddChildAsync(db, 2, Row(db.Parent, 1), ("OwnerId", Row(owned, 2)));
        await AddChildAsync(db, 3, "NULL", ("OwnerId", Row(owned, 2)));
        await AddChildAsync(db, 4, "NULL", ("OwnerId", Row(owned, 3)));

        var result = await ResolveAsync(db,
        [
            Link(db, 1, db.Child, "ParentId", db.Parent),
            db.Step(2, db.Parent),
            Link(db, 3, holder, "TargetId", owned, CleanupAction.CollectOwnedHolderRows),
            Link(db, 4, owned, "OwnerId", db.Child, CleanupAction.CollectOwnedRows)
        ]);

        Assert.Equal("3,4", await StayingAsync(db, result, db.Child));
        Assert.Equal("2,3,4", await StayingAsync(db, result, owned));
        Assert.Equal("2,3,4", await StayingAsync(db, result, holder));
    }

    [SkippableFact]
    public async Task AnImageGoesOnlyWhenNoStayingRowPointsAtIt()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string image = await AddOwnerAsync(db);
        string outsider = db.Extra("outsider");
        string plain = db.Extra("plain");
        string disabled = db.Extra("disabled");
        await db.SqlAsync($"""
            INSERT INTO [{image}] (Id, Number) VALUES (NEWID(), 3), (NEWID(), 4), (NEWID(), 5), (NEWID(), 6), (NEWID(), 7);
            CREATE TABLE [{outsider}] (Id uniqueidentifier NOT NULL PRIMARY KEY, ImageId uniqueidentifier NULL REFERENCES [{image}](Id),
                IgnoredId uniqueidentifier NULL CONSTRAINT [{disabled}] REFERENCES [{image}](Id));
            INSERT INTO [{outsider}] (Id, ImageId, IgnoredId) VALUES (NEWID(), {Row(image, 4)}, {Row(image, 1)});
            ALTER TABLE [{outsider}] NOCHECK CONSTRAINT [{disabled}];
            CREATE TABLE [{plain}] (ParentId uniqueidentifier NULL REFERENCES [{db.Parent}](Id), ImageId uniqueidentifier NULL REFERENCES [{image}](Id));
            INSERT INTO [{plain}] (ParentId, ImageId) VALUES ({Row(db.Parent, 1)}, {Row(image, 5)}), (NULL, {Row(image, 6)});
            """);
        foreach (int number in new[] { 1, 3, 4, 5, 6 })
        {
            await AddChildAsync(db, number, Row(db.Parent, 1), ("OwnerId", Row(image, number)));
        }

        await AddChildAsync(db, 9, "NULL", ("OwnerId", Row(image, 3)));

        var result = await ResolveAsync(db,
        [
            Link(db, 1, db.Child, "ParentId", db.Parent),
            Link(db, 2, plain, "ParentId", db.Parent) with { UsesStaging = false },
            db.Step(3, db.Parent),
            Link(db, 4, image, "OwnerId", db.Child, CleanupAction.ReverseGarbageCollect)
        ]);

        Assert.Equal("2,3,4,6,7", await StayingAsync(db, result, image));
    }

    [SkippableFact]
    public async Task OnlyAccountsOfRemovableTypesGoAndTheSupervisorStays()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "SysAdminUnit");
        await db.SqlAsync("ALTER TABLE [SysAdminUnit] ADD SysAdminUnitTypeValue int NULL;");
        await db.SqlAsync($"""
            DELETE FROM [SysAdminUnit];
            INSERT INTO [SysAdminUnit] (Id, Number, SysAdminUnitTypeValue) SELECT NEWID(), n, n FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7)) v(n);
            INSERT INTO [SysAdminUnit] (Id, Number, SysAdminUnitTypeValue) VALUES (NEWID(), 8, NULL), ('{CleanupKeepProtection.SupervisorUserId}', 9, 4);
            INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [SysAdminUnit];
            """);

        var result = await ResolveAsync(db, [Link(db, 1, db.Child, "ParentId", db.Parent), db.Step(2, db.Parent)]);

        Assert.Equal(CleanupStayKind.ByCondition, result.Tables[db.Parent].Kind);
        Assert.Equal("0,1,2,3,6,7,8,9", await StayingAsync(db, result, db.Parent));
        Assert.Equal("0,1,2,3,6,7,8,9", await StayingAsync(db, result, db.Child));
    }

    [SkippableFact]
    public async Task ASystemChildOfAKeptRecordStaysEvenWhenTheRecordLosesItsData()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "SysItLink");
        string owner = await AddOwnerAsync(db);
        await db.SqlAsync($"ALTER TABLE [SysItLink] ADD OwnerId uniqueidentifier NULL REFERENCES [{owner}](Id);");
        await db.SqlAsync($"UPDATE [SysItLink] SET OwnerId = {Row(owner, 1)} WHERE Number = 1; UPDATE [SysItLink] SET OwnerId = {Row(owner, 2)} WHERE Number = 2;");
        await AddChildAsync(db, 1, "NULL", ("OwnerId", Row(owner, 1)));
        var kept = await IdsAsync(db, owner, 1);

        var result = await ResolveAsync(db,
            [Link(db, 1, db.Parent, "OwnerId", owner), Link(db, 2, db.Child, "OwnerId", owner), db.Step(3, owner)],
            db.Profile(kept, kept));

        Assert.Equal("1,3", await StayingAsync(db, result, db.Parent));
        Assert.Equal(CleanupStayKind.NothingStays, result.Tables[db.Child].Kind);
    }

    [SkippableFact]
    public async Task TheRecordsHeldRowsMustNameStayAndNothingHeldIsGivenUp()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(nullable: false);
        string owner = await AddOwnerAsync(db);
        string grandchild = await AddGrandchildAsync(db, "NOT NULL");
        string last = db.Extra("last");
        await AddChildAsync(db, 1, Row(db.Parent, 1), ("OwnerId", Row(owner, 1)));
        await AddChildAsync(db, 2, Row(db.Parent, 2), ("OwnerId", Row(owner, 1)));
        await AddGrandchildrenAsync(db, grandchild);
        await db.SqlAsync($"""
            CREATE TABLE [{last}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, GrandchildId uniqueidentifier NOT NULL REFERENCES [{grandchild}](Id));
            INSERT INTO [{last}] (Id, Number, GrandchildId) SELECT NEWID(), Number, Id FROM [{grandchild}];
            ALTER TABLE [{db.Child}] ADD LastId uniqueidentifier NULL REFERENCES [{last}](Id);
            """);
        await AddChildAsync(db, 3, Row(db.Parent, 2), ("OwnerId", Row(owner, 1)), ("LastId", Row(last, 1)));
        var kept = await IdsAsync(db, owner, 1);
        kept[db.Parent] = (await IdsAsync(db, db.Parent, 2))[db.Parent];

        var result = await ResolveAsync(db,
            [
                Link(db, 1, last, "GrandchildId", grandchild),
                Link(db, 2, grandchild, "ChildId", db.Child),
                Link(db, 3, db.Child, "ParentId", db.Parent),
                Link(db, 4, db.Child, "OwnerId", owner),
                Link(db, 5, db.Child, "LastId", last),
                db.Step(6, db.Parent),
                db.Step(7, owner)
            ],
            db.Profile(kept));

        Assert.Null(result.Refusal);
        Assert.Equal("1,2", await StayingAsync(db, result, db.Parent));
        Assert.Equal("1,2,3", await StayingAsync(db, result, db.Child));
        Assert.Equal("1,2", await StayingAsync(db, result, grandchild));
        Assert.Equal("1,2", await StayingAsync(db, result, last));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRecordARecordOfTheKeepListMustNameStays(bool withoutItsData)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(nullable: false);
        await db.SeedChildrenAsync(7);
        var kept = await IdsAsync(db, db.Child, 1);

        var result = await ResolveAsync(db,
            [Link(db, 1, db.Child, "ParentId", db.Parent), db.Step(2, db.Parent)],
            db.Profile(kept, withoutItsData ? kept : null));

        Assert.Null(result.Refusal);
        Assert.Equal("1", await StayingAsync(db, result, db.Child));
        Assert.Equal("1", await StayingAsync(db, result, db.Parent));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRecordsRowsHeldByTheRowConditionMustNameStay(bool byDate)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(nullable: false);
        await db.SeedChildrenAsync(7);
        var filter = byDate ? BeforeTheYear2024 : new CleanupRowFilter(KeepNewest: 9);

        var result = await ResolveAsync(db,
            [Link(db, 1, db.Child, "ParentId", db.Parent) with { RowFilter = filter, HasCreatedOnColumn = true }, db.Step(2, db.Parent)]);

        Assert.Null(result.Refusal);
        Assert.Equal(9, result.Tables[db.Child].StayingRows);
        Assert.Equal(await NumbersAsync(db, $"SELECT Number FROM [{db.Parent}] WHERE Id IN (SELECT ParentId FROM [{db.Child}] WHERE Number <> -1)"), await StayingAsync(db, result, db.Parent));
    }

    [SkippableFact]
    public async Task AReplacementThatGoesIsARefusal()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "Account");
        db.OwnCompany = (Guid)(await db.ScalarAsync("SELECT Id FROM [Account] WHERE Number = 1"))!;

        var result = await ResolveAsync(db, [db.Step(1, db.Parent) with { RowFilter = BeforeTheYear2024, HasCreatedOnColumn = true }]);

        Assert.Equal(CleanupRunStatus.KeepConflict, result.Refusal?.Status);
        Assert.Contains("is itself marked for deletion by this plan", result.Refusal!.Reason, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task ADateConditionThatHoldsNearlyTheWholeTableIsARefusal()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(60000);

        var result = await ResolveAsync(db,
            [Link(db, 1, db.Child, "ParentId", db.Parent) with { RowFilter = BeforeTheYear2024, HasCreatedOnColumn = true }, db.Step(2, db.Parent)]);

        Assert.Equal(CleanupRunStatus.KeepConflict, result.Refusal?.Status);
        Assert.Contains("and marks only 1 for deletion", result.Refusal!.Reason, StringComparison.Ordinal);
    }

    [SkippableTheory]
    [InlineData(nameof(ICleanupWorkingSetRepository.PushKeptEdgeAsync), 1, 2)]
    [InlineData(nameof(ICleanupWorkingSetRepository.FillStaySetAsync), 1, 2)]
    [InlineData(nameof(ICleanupWorkingSetRepository.FillStaySetAsync), 2, 1)]
    [InlineData(nameof(ICleanupWorkingSetRepository.MeasureStaySetsAsync), 1, 0)]
    public async Task AStoppedPreparationCarriesOnAndDecidesTheSame(string brokenCall, int onCall, int tablesDecidedAgain)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string owner = await AddOwnerAsync(db);
        string grandchild = await AddGrandchildAsync(db, "NULL");
        await db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, ParentId, OwnerId) SELECT NEWID(), Number, Id, {Row(owner, 1)} FROM [{db.Parent}]");
        await AddChildAsync(db, 4, "NULL");
        await AddGrandchildrenAsync(db, grandchild);
        CleanupPlanStep[] steps =
        [
            Link(db, 1, grandchild, "ChildId", db.Child),
            Link(db, 2, db.Child, "ParentId", db.Parent),
            Link(db, 3, db.Child, "OwnerId", owner),
            db.Step(4, db.Parent) with { RowFilter = BeforeTheYear2024, HasCreatedOnColumn = true },
            db.Step(5, owner)
        ];
        var run = await StartRunAsync(db, steps, db.Profile());
        var breaking = BreakingSets.Over(db.Sets, brokenCall, onCall);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(db, steps, run: run, sets: breaking));
        var counting = BreakingSets.Over(db.Sets, string.Empty, 0);

        var result = await ResolveAsync(db, steps, run: run, sets: counting);

        Assert.Equal(CleanupStayKind.ByCondition, result.Tables[db.Parent].Kind);
        Assert.Equal("2,3,4", await StayingAsync(db, result, db.Child));
        Assert.Equal("2,3", await StayingAsync(db, result, db.Parent));
        Assert.Equal("2,3,4", await StayingAsync(db, result, grandchild));
        Assert.Equal(tablesDecidedAgain, ((BreakingSets)counting).CallsOf(nameof(ICleanupWorkingSetRepository.FillStaySetAsync)));
    }

    private static CleanupRowFilter Holding(bool byDate, bool dropData)
    {
        return (byDate ? BeforeTheYear2024 : new CleanupRowFilter(KeepNewest: 2)) with { DropData = dropData };
    }

    private static async Task<string> AddFamilyAsync(CleanupIntegrationDatabase db, string owner)
    {
        string grandchild = await AddGrandchildAsync(db, "NULL");
        await db.SqlAsync($"ALTER TABLE [{db.Parent}] ADD OwnerId uniqueidentifier NULL REFERENCES [{owner}](Id);");
        await db.SqlAsync($"""
            INSERT INTO [{db.Parent}] (Id, Number, CreatedOn) VALUES (NEWID(), 4, NULL);
            UPDATE [{db.Parent}] SET OwnerId = {Row(owner, 1)};
            INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}];
            INSERT INTO [{db.Child}] (Id, Number, ParentId, OwnerId) SELECT NEWID(), 10 + Number, Id, {Row(owner, 1)} FROM [{db.Parent}];
            INSERT INTO [{db.Child}] (Id, Number) VALUES (NEWID(), 20);
            """);
        await AddGrandchildrenAsync(db, grandchild);
        return grandchild;
    }

    private static List<CleanupPlanStep> FamilySteps(CleanupIntegrationDatabase db, string owner, string grandchild, CleanupRowFilter filter, bool parentInASet)
    {
        var steps = new List<CleanupPlanStep>
        {
            Link(db, 1, grandchild, "ChildId", db.Child),
            Link(db, 2, db.Child, "ParentId", db.Parent),
            Link(db, 3, db.Child, "OwnerId", owner),
            db.Step(4, db.Parent) with { RowFilter = filter, HasCreatedOnColumn = true },
            db.Step(5, owner)
        };
        if (parentInASet)
        {
            steps.Add(Link(db, 6, db.Parent, "OwnerId", owner) with { RowFilter = filter, HasCreatedOnColumn = true });
        }

        return steps;
    }

    private static CleanupPlanStep Link(CleanupIntegrationDatabase db, int order, string table, string column, string parent, CleanupAction action = CleanupAction.DeleteLinkedRows)
    {
        return db.Step(order, table, action) with { Column = column, ParentTable = parent };
    }

    private static string Row(string table, int number)
    {
        return $"(SELECT Id FROM [{table}] WHERE Number = {number})";
    }

    private static async Task<Guid> StartRunAsync(CleanupIntegrationDatabase db, IReadOnlyList<CleanupPlanStep> steps, CleanupProfile profile)
    {
        var run = Guid.NewGuid();
        await db.Journal.InsertRunAsync(db.Session, run, await db.PlanAsync([.. steps]), profile, false, db.Token);
        return run;
    }

    private static async Task<CleanupSurvivorsResult> ResolveAsync(
        CleanupIntegrationDatabase db,
        IReadOnlyList<CleanupPlanStep> steps,
        CleanupProfile? profile = null,
        Guid? run = null,
        ICleanupWorkingSetRepository? sets = null)
    {
        profile ??= db.Profile();
        var survivors = new CleanupSurvivors(db.Journal, db.Schema, sets ?? db.Sets, new CleanupSyntheticDataRepository { OwnCompany = db.OwnCompany });
        return await survivors.ResolveAsync(
            db.Session,
            run ?? await StartRunAsync(db, steps, profile),
            await db.PlanAsync([.. steps]),
            profile,
            await db.IntrospectionAsync(),
            false,
            db.Token);
    }

    private static async Task<string> StayingAsync(CleanupIntegrationDatabase db, CleanupSurvivorsResult result, string table)
    {
        var numbers = new List<string>();
        foreach (string number in (await NumbersAsync(db, $"SELECT Number FROM [{table}] WHERE Id IS NOT NULL")).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string id = ((Guid)(await db.ScalarAsync($"SELECT Id FROM [{table}] WHERE Number = {number}"))!).ToString();
            if (!await db.Sets.RecordGoesAsync(db.Session, result.Tables[table], id, db.Token))
            {
                numbers.Add(number);
            }
        }

        return string.Join(",", numbers);
    }

    private static async Task<string> NumbersAsync(CleanupIntegrationDatabase db, string query)
    {
        return (string)(await db.ScalarAsync($"SELECT ISNULL(STRING_AGG(CONVERT(varchar(max), Number), ',') WITHIN GROUP (ORDER BY Number), '') FROM ({query}) q"))!;
    }

    private static async Task<Dictionary<string, IReadOnlyList<string>>> IdsAsync(CleanupIntegrationDatabase db, string table, int number)
    {
        return new Dictionary<string, IReadOnlyList<string>> { [table] = [((Guid)(await db.ScalarAsync($"SELECT Id FROM [{table}] WHERE Number = {number}"))!).ToString()] };
    }

    private static async Task AddChildAsync(CleanupIntegrationDatabase db, int number, string parent, params (string Column, string Value)[] links)
    {
        string columns = string.Concat(links.Select(link => ", " + link.Column));
        string values = string.Concat(links.Select(link => ", " + link.Value));
        await db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, ParentId{columns}) VALUES (NEWID(), {number}, {parent}{values})");
    }

    private static async Task<string> AddOwnerAsync(CleanupIntegrationDatabase db)
    {
        string owner = db.Extra("owner");
        await db.SqlAsync($"""
            CREATE TABLE [{owner}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL);
            INSERT INTO [{owner}] (Id, Number) VALUES (NEWID(), 1), (NEWID(), 2);
            ALTER TABLE [{db.Child}] ADD OwnerId uniqueidentifier NULL REFERENCES [{owner}](Id);
            """);
        return owner;
    }

    private static async Task<string> AddGrandchildAsync(CleanupIntegrationDatabase db, string nullability)
    {
        string grandchild = db.Extra("grandchild");
        await db.SqlAsync($"CREATE TABLE [{grandchild}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ChildId uniqueidentifier {nullability} REFERENCES [{db.Child}](Id))");
        return grandchild;
    }

    private static async Task AddGrandchildrenAsync(CleanupIntegrationDatabase db, string grandchild)
    {
        await db.SqlAsync($"INSERT INTO [{grandchild}] (Id, Number, ChildId) SELECT NEWID(), Number, Id FROM [{db.Child}]");
    }

    public class BreakingSets : DispatchProxy
    {
        private readonly Dictionary<string, int> _calls = new(StringComparer.Ordinal);
        private ICleanupWorkingSetRepository _inner = null!;
        private string _brokenCall = string.Empty;
        private int _onCall;

        public static ICleanupWorkingSetRepository Over(ICleanupWorkingSetRepository inner, string brokenCall, int onCall)
        {
            var proxy = Create<ICleanupWorkingSetRepository, BreakingSets>();
            var breaking = (BreakingSets)proxy;
            breaking._inner = inner;
            breaking._brokenCall = brokenCall;
            breaking._onCall = onCall;
            return proxy;
        }

        public int CallsOf(string method)
        {
            return _calls.GetValueOrDefault(method);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            string name = targetMethod!.Name;
            _calls[name] = CallsOf(name) + 1;
            if (name == _brokenCall && _calls[name] == _onCall)
            {
                throw new InvalidOperationException("the preparation is stopped here by the test");
            }

            return targetMethod.Invoke(_inner, args);
        }
    }
}
