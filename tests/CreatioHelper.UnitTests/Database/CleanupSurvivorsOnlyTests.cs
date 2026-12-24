using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupSurvivorsOnlyTests
{
    [SkippableFact]
    public async Task AChildWithNoLinkStaysWhileLinkedRowsGo()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await AddChildAsync(db, 1, Row(db.Parent, 1));
        await AddChildAsync(db, 2, "NULL");

        var result = await db.ExecuteAsync(await db.PlanAsync(Link(db, 1, db.Child, "ParentId", db.Parent), db.Step(2, db.Parent)));

        AssertDone(result);
        Assert.Equal("", await NumbersAsync(db, db.Parent));
        Assert.Equal("2", await NumbersAsync(db, db.Child));
    }

    [SkippableFact]
    public async Task AChildOfARecordKeptWithItsDataStaysAndItsLinkToADeletedRecordIsEmptied()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string owner = await AddOwnerAsync(db);
        await AddChildAsync(db, 1, Row(db.Parent, 1), ("OwnerId", Row(owner, 1)));
        await AddChildAsync(db, 2, Row(db.Parent, 2), ("OwnerId", Row(owner, 1)));
        await AddChildAsync(db, 3, Row(db.Parent, 1));

        var result = await db.ExecuteAsync(
            await db.PlanAsync(
                Link(db, 1, db.Child, "ParentId", db.Parent),
                Link(db, 2, db.Child, "OwnerId", owner),
                db.Step(3, owner),
                db.Step(4, db.Parent)),
            db.Profile(await IdsAsync(db, db.Parent, 1)));

        AssertDone(result);
        Assert.Equal("1", await NumbersAsync(db, db.Parent));
        Assert.Equal("", await NumbersAsync(db, owner));
        Assert.Equal("1,3", await NumbersAsync(db, db.Child));
        Assert.Equal(2, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE ParentId = {Row(db.Parent, 1)} AND OwnerId IS NULL"));
    }

    [SkippableFact]
    public async Task ARecordKeptWithoutItsDataStaysAndItsChildrenGo()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await AddChildAsync(db, 1, Row(db.Parent, 1));
        await AddChildAsync(db, 2, Row(db.Parent, 2));
        await AddChildAsync(db, 3, "NULL");
        var kept = await IdsAsync(db, db.Parent, 1);

        var result = await db.ExecuteAsync(
            await db.PlanAsync(Link(db, 1, db.Child, "ParentId", db.Parent), db.Step(2, db.Parent)),
            db.Profile(kept, kept));

        AssertDone(result);
        Assert.Equal("1", await NumbersAsync(db, db.Parent));
        Assert.Equal("3", await NumbersAsync(db, db.Child));
    }

    [SkippableFact]
    public async Task InATableCycleOnlyRowsReachedFromADeletedRecordGo()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string other = db.Extra("other");
        await db.SqlAsync($"""
            CREATE TABLE [{other}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL,
                ParentId uniqueidentifier NULL REFERENCES [{db.Parent}](Id), ChildId uniqueidentifier NULL REFERENCES [{db.Child}](Id));
            ALTER TABLE [{db.Child}] ADD OtherId uniqueidentifier NULL REFERENCES [{other}](Id);
            """);
        await AddChildAsync(db, 1, Row(db.Parent, 1));
        await AddChildAsync(db, 9, "NULL");
        await db.SqlAsync($"""
            INSERT INTO [{other}] (Id, Number, ParentId, ChildId) VALUES
                (NEWID(), 1, NULL, {Row(db.Child, 1)}), (NEWID(), 2, {Row(db.Parent, 2)}, NULL), (NEWID(), 9, NULL, {Row(db.Child, 9)});
            UPDATE [{db.Child}] SET OtherId = {Row(other, 9)} WHERE Number = 9;
            """);
        await AddChildAsync(db, 2, "NULL", ("OtherId", Row(other, 1)));
        await AddChildAsync(db, 3, "NULL", ("OtherId", Row(other, 2)));
        await db.SqlAsync($"INSERT INTO [{other}] (Id, Number, ParentId, ChildId) VALUES (NEWID(), 3, NULL, {Row(db.Child, 2)});");

        var result = await db.ExecuteAsync(await db.PlanAsync(
            Link(db, 1, other, "ChildId", db.Child, CleanupAction.SetNull),
            Link(db, 2, db.Child, "ParentId", db.Parent),
            Link(db, 3, db.Child, "OtherId", other),
            Link(db, 4, other, "ParentId", db.Parent),
            Link(db, 5, other, "ChildId", db.Child),
            db.Step(6, db.Parent)));

        AssertDone(result);
        Assert.Equal("", await NumbersAsync(db, db.Parent));
        Assert.Equal("9", await NumbersAsync(db, db.Child));
        Assert.Equal("9", await NumbersAsync(db, other));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] c JOIN [{other}] o ON o.Id = c.OtherId AND o.ChildId = c.Id"));
    }

    [SkippableFact]
    public async Task ATableWithoutAnIdLosesOnlyRowsOfDeletedRecords()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string plain = db.Extra("plain");
        await db.SqlAsync($"""
            CREATE TABLE [{plain}] (Number int NOT NULL, ParentId uniqueidentifier NULL REFERENCES [{db.Parent}](Id));
            INSERT INTO [{plain}] (Number, ParentId) VALUES (1, {Row(db.Parent, 1)}), (2, {Row(db.Parent, 2)}), (3, NULL);
            """);

        var result = await db.ExecuteAsync(
            await db.PlanAsync(Link(db, 1, plain, "ParentId", db.Parent) with { UsesStaging = false }, db.Step(2, db.Parent)),
            db.Profile(await IdsAsync(db, db.Parent, 2)));

        AssertDone(result);
        Assert.Equal("2", await NumbersAsync(db, db.Parent));
        Assert.Equal("2,3", await NumbersAsync(db, plain));
    }

    [SkippableFact]
    public async Task RowsSharingANonUniqueIdGoTogether()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string twins = db.Extra("twins");
        await db.SqlAsync($"""
            CREATE TABLE [{twins}] (Id uniqueidentifier NOT NULL, Number int NOT NULL, ParentId uniqueidentifier NULL REFERENCES [{db.Parent}](Id));
            DECLARE @going uniqueidentifier = NEWID(), @staying uniqueidentifier = NEWID();
            INSERT INTO [{twins}] (Id, Number, ParentId) VALUES (@going, 1, {Row(db.Parent, 1)}), (@going, 2, NULL), (@staying, 3, NULL), (@staying, 4, NULL);
            """);

        var result = await db.ExecuteAsync(await db.PlanAsync(Link(db, 1, twins, "ParentId", db.Parent), db.Step(2, db.Parent)));

        AssertDone(result);
        Assert.Equal("3,4", await NumbersAsync(db, twins));
    }

    [SkippableFact]
    public async Task ADateConditionOnARootDeletesOnlyTheSelectedRecordsWithTheirChildren()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"INSERT INTO [{db.Parent}] (Id, Number, CreatedOn) VALUES (NEWID(), 4, NULL)");
        await AddChildPerParentAsync(db);
        var filter = new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2024, 1, 1));

        var result = await db.ExecuteAsync(await db.PlanAsync(
            Link(db, 1, db.Child, "ParentId", db.Parent),
            db.Step(2, db.Parent) with { RowFilter = filter, HasCreatedOnColumn = true }));

        AssertDone(result);
        Assert.Equal("2,3,4", await NumbersAsync(db, db.Parent));
        Assert.Equal("2,3,4", await NumbersAsync(db, db.Child));
        Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE ParentId IS NOT NULL"));
    }

    [SkippableFact]
    public async Task ARowLimitOnARootDeletesTheOldestRecordsWithTheirChildren()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"UPDATE [{db.Parent}] SET CreatedOn = '20190101' WHERE Number = 3");
        await AddChildPerParentAsync(db);

        var result = await db.ExecuteAsync(await db.PlanAsync(
            Link(db, 1, db.Child, "ParentId", db.Parent),
            db.Step(2, db.Parent) with { RowFilter = new CleanupRowFilter(MaxRows: 2), HasCreatedOnColumn = true }));

        AssertDone(result);
        Assert.Equal("2", await NumbersAsync(db, db.Parent));
        Assert.Equal("2", await NumbersAsync(db, db.Child));
    }

    [SkippableFact]
    public async Task TheNewestRecordsOfARootStayAndHoldAChildAgainstADeletedParent()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"""
            UPDATE [{db.Parent}] SET CreatedOn = '20260101' WHERE Number = 3;
            INSERT INTO [{db.Parent}] (Id, Number, CreatedOn) VALUES (NEWID(), 4, NULL);
            ALTER TABLE [{db.Child}] ADD SecondId uniqueidentifier NULL REFERENCES [{db.Parent}](Id);
            """);
        await AddChildPerParentAsync(db);
        await AddChildAsync(db, 5, Row(db.Parent, 3), ("SecondId", Row(db.Parent, 1)));

        var result = await db.ExecuteAsync(await db.PlanAsync(
            Link(db, 1, db.Child, "ParentId", db.Parent),
            Link(db, 2, db.Child, "SecondId", db.Parent),
            db.Step(3, db.Parent) with { RowFilter = new CleanupRowFilter(KeepNewest: 1), HasCreatedOnColumn = true }));

        AssertDone(result);
        Assert.Equal("3,4", await NumbersAsync(db, db.Parent));
        Assert.Equal("3,4,5", await NumbersAsync(db, db.Child));
        Assert.Equal(3, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE ParentId IS NOT NULL AND SecondId IS NULL"));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMandatoryLinkOfAStayingRowToARowHeldWithoutItsDataIsLeftAlone(bool byDate)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(nullable: false);
        string owner = db.Extra("owner");
        var filter = byDate ? new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2024, 1, 1), DropData: true) : new CleanupRowFilter(KeepNewest: 2, DropData: true);
        await db.SqlAsync($"""
            CREATE TABLE [{owner}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL);
            INSERT INTO [{owner}] (Id, Number) VALUES (NEWID(), 1), (NEWID(), 2);
            ALTER TABLE [{db.Child}] ADD OwnerId uniqueidentifier NULL REFERENCES [{owner}](Id);
            """);
        await AddChildAsync(db, 1, Row(db.Parent, 2), ("OwnerId", Row(owner, 1)));
        await AddChildAsync(db, 2, Row(db.Parent, 2), ("OwnerId", Row(owner, 2)));
        await AddChildAsync(db, 3, Row(db.Parent, 1));

        var result = await db.ExecuteAsync(
            await db.PlanAsync(
                Link(db, 1, db.Child, "ParentId", db.Parent),
                Link(db, 2, db.Child, "OwnerId", owner),
                db.Step(3, db.Parent) with { RowFilter = filter, HasCreatedOnColumn = true },
                db.Step(4, owner)),
            db.Profile(await IdsAsync(db, owner, 1)));

        AssertDone(result);
        Assert.Equal("2,3", await NumbersAsync(db, db.Parent));
        Assert.Equal("1", await NumbersAsync(db, db.Child));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE ParentId = {Row(db.Parent, 2)}"));
    }

    [SkippableTheory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task ARowHeldByAFilterIsNotDeletedWhenAKeyOutsideThePlanPointsItAtADeletedRow(bool byDate, bool dropData, bool stopped)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"""
            INSERT INTO [{db.Child}] (Id, Number, CreatedOn, ParentId) SELECT NEWID(), Number, CreatedOn, Id FROM [{db.Parent}] WHERE Number < 3;
            """);
        var filter = (byDate ? new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2024, 1, 1)) : new CleanupRowFilter(KeepNewest: 1)) with { DropData = dropData };
        var plan = await db.PlanAsync(db.Step(1, db.Child) with { RowFilter = filter, HasCreatedOnColumn = true }, db.Step(2, db.Parent));
        if (stopped)
        {
            var breaking = db.Executor(data: CleanupBreakingCall<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), nameof(ICleanupDataRepository.CountStayingRowsPointingAtGoingRowsAsync), 1));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await db.ExecuteAsync(plan, executor: breaking));
        }

        var result = await db.ExecuteAsync(plan);

        Assert.Equal(CleanupRunStatus.KeyBlocksDelete, result.Status);
        Assert.Equal("1,2", await NumbersAsync(db, db.Child));
        Assert.Equal("1,2,3", await NumbersAsync(db, db.Parent));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] c JOIN [{db.Parent}] p ON p.Id = c.ParentId AND p.Number = 2"));
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_materialized WHERE Stage = 'lost'"));
        Assert.Contains(result.Notes, note => note.Contains($"{db.Child}.ParentId -> {db.Parent}: 1 row(s)", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task RightsOnADeletedRecordGoEvenWhenTheyBelongToAKeptUser()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "SysItThingRight");
        string record = db.Extra("record");
        string unit = db.Extra("unit");
        await AddRightsAsync(db, record, unit);
        var kept = await IdsAsync(db, unit, 1);
        kept[record] = [.. (await IdsAsync(db, record, 2))[record], .. (await IdsAsync(db, record, 3))[record]];

        var result = await db.ExecuteAsync(await db.PlanAsync(RightsSteps(db, record, unit)), db.Profile(kept, await IdsAsync(db, record, 3)));

        AssertDone(result);
        Assert.Equal("2,3", await NumbersAsync(db, record));
        Assert.Equal("2,3,4,6", await NumbersAsync(db, db.Parent));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}] WHERE RecordId IS NULL"));
    }

    [SkippableTheory]
    [InlineData("the owner picked the row", "NULL")]
    [InlineData("the owner picked the row", "NOT NULL")]
    [InlineData("the owner picked the row without its data", "NULL")]
    [InlineData("its date holds it", "NULL")]
    [InlineData("its date holds it without its data", "NOT NULL")]
    [InlineData("it is among the newest", "NULL")]
    [InlineData("it is among the newest", "NOT NULL")]
    public async Task RightsOnADeletedRecordGoWhateverHoldsThemThemselves(string held, string nullability)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "SysItThingRight");
        string record = db.Extra("record");
        string unit = db.Extra("unit");
        await AddRightsAsync(db, record, unit);
        if (nullability == "NOT NULL")
        {
            await db.SqlAsync($"DELETE FROM [{db.Parent}] WHERE RecordId IS NULL; ALTER TABLE [{db.Parent}] ALTER COLUMN RecordId uniqueidentifier NOT NULL; ALTER TABLE [{db.Parent}] ALTER COLUMN SysAdminUnitId uniqueidentifier NOT NULL;");
        }

        var kept = await IdsAsync(db, record, 2);
        kept[unit] = [.. (await IdsAsync(db, unit, 1))[unit], .. (await IdsAsync(db, unit, 2))[unit]];
        var dropped = new Dictionary<string, IReadOnlyList<string>>();
        CleanupRowFilter? filter = null;
        if (held.StartsWith("the owner", StringComparison.Ordinal))
        {
            kept[db.Parent] = [.. (await IdsAsync(db, db.Parent, 1))[db.Parent], .. (await IdsAsync(db, db.Parent, 5))[db.Parent]];
            if (held.EndsWith("without its data", StringComparison.Ordinal))
            {
                dropped[db.Parent] = kept[db.Parent];
            }
        }
        else
        {
            filter = held.Contains("date", StringComparison.Ordinal) ? new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2019, 1, 1)) : new CleanupRowFilter(KeepNewest: 100);
            filter = filter with { DropData = held.EndsWith("without its data", StringComparison.Ordinal) };
        }

        var steps = RightsSteps(db, record, unit).Select(step => step.Table == db.Parent && filter is not null ? step with { RowFilter = filter, HasCreatedOnColumn = true } : step).ToArray();

        var result = await db.ExecuteAsync(await db.PlanAsync(steps), db.Profile(kept, dropped), nullability == "NULL");

        AssertDone(result);
        Assert.Equal(nullability == "NOT NULL" ? "2,6" : "2,4,6", await NumbersAsync(db, db.Parent));
        Assert.Equal(nullability == "NULL" ? 1 : 0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}] WHERE RecordId IS NULL"));
    }

    [SkippableTheory]
    [InlineData("no filter", false)]
    [InlineData("own filter", false)]
    [InlineData("own date", false)]
    [InlineData("own filter", true)]
    [InlineData("own date", true)]
    [InlineData("no filter", true)]
    public async Task APlanTakesRightsOnDeletedRecordsWithAFilterAndFromATableMarkedToKeep(string filter, bool keepTable)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "SysItThingRight");
        string record = db.Extra("record");
        string unit = db.Extra("unit");
        await AddRightsAsync(db, record, unit);
        var kept = await IdsAsync(db, record, 2);
        kept[unit] = (await IdsAsync(db, unit, 1))[unit];
        var newest = new CleanupRowFilter(KeepNewest: 100);
        var overrides = new Dictionary<string, CleanupTableOverride>(StringComparer.OrdinalIgnoreCase);
        overrides[db.Parent] = new CleanupTableOverride(db.Parent, null, keepTable ? CleanupOverrideAction.Keep : CleanupOverrideAction.Auto, filter switch
        {
            "own filter" => newest,
            "own date" => new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2019, 1, 1)),
            _ => null
        });
        db.GuidColumns = [new(db.Parent, "RecordId", true, record, GuidColumnResolution.ForeignKey), new(db.Parent, "SysAdminUnitId", true, unit, GuidColumnResolution.ForeignKey)];
        var introspection = await db.IntrospectionAsync();
        introspection = introspection with { Tables = introspection.Tables.Where(table => table.Name != db.Child).ToList(), ForeignKeys = introspection.ForeignKeys.Where(key => key.ParentTable != db.Child).ToList() };
        List<CleanupTableClassification> classes = [new(record, CleanupTableClass.Business, "test", "test"), new(unit, CleanupTableClass.Business, "test", "test"), new(db.Parent, CleanupTableClass.Platform, "rights", "test")];
        var profile = db.Profile(kept) with { Roots = [record, unit], Overrides = overrides, RepointTargets = new Dictionary<string, string> { [unit] = kept[unit][0] } };
        var plan = new CleanupPlanner().BuildPlan(introspection, classes, profile, null) with { SchemaFingerprint = await db.Schema.ReadFingerprintAsync(db.Session, db.Token) };

        var result = await db.ExecuteAsync(plan, profile);

        AssertDone(result);
        Assert.Equal("2,4,6", await NumbersAsync(db, db.Parent));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}] WHERE RecordId IS NULL"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}] WHERE Number = 6 AND (SysAdminUnitId IS NULL OR SysAdminUnitId = {Row(unit, 1)})"));
        var step = plan.Steps.Single(step => step.Table == db.Parent && step.Column == "RecordId");
        Assert.Equal(CleanupAction.DeleteLinkedRows, step.Action);
        if (keepTable)
        {
            Assert.Contains("the owner keeps this table, but rights on a deleted record go with it", step.Reason, StringComparison.Ordinal);
            Assert.Contains(plan.Warnings, warning => warning.StartsWith("1 table(s) of access rights are marked to keep", StringComparison.Ordinal) && warning.Contains(db.Parent, StringComparison.Ordinal));
            Assert.DoesNotContain(plan.StopEdges, edge => edge.StartsWith($"{db.Parent}.RecordId", StringComparison.Ordinal));
            Assert.Contains(plan.StopEdges, edge => edge.StartsWith($"{db.Parent}.SysAdminUnitId", StringComparison.Ordinal));
            Assert.DoesNotContain(plan.Steps, other => other.Table == db.Parent && other.Column == "SysAdminUnitId" && other.Action == CleanupAction.DeleteLinkedRows);
        }
    }

    [SkippableFact]
    public async Task ARowLimitOfARightsTableDoesNotCountRightsOnDeletedRecords()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "SysItThingRight");
        string record = db.Extra("record");
        string unit = db.Extra("unit");
        await AddRightsAsync(db, record, unit);
        await db.SqlAsync($"UPDATE [{db.Parent}] SET CreatedOn = DATEADD(day, IIF(Number IN (1, 5), 0, Number), '20200101')");
        var kept = new Dictionary<string, IReadOnlyList<string>> { [unit] = [.. (await IdsAsync(db, unit, 1))[unit], .. (await IdsAsync(db, unit, 2))[unit]] };
        kept[record] = [.. (await IdsAsync(db, record, 2))[record], .. (await IdsAsync(db, record, 3))[record]];
        var steps = RightsSteps(db, record, unit).Append(db.Step(5, db.Parent) with { TableClass = CleanupTableClass.Platform, RowFilter = new CleanupRowFilter(MaxRows: 2), HasCreatedOnColumn = true }).ToArray();

        var result = await db.ExecuteAsync(await db.PlanAsync(steps), db.Profile(kept, kept));

        AssertDone(result);
        Assert.Equal("4,6", await NumbersAsync(db, db.Parent));
    }

    [SkippableFact]
    public async Task ATableTheOwnerGaveAnotherClassIsNotATableOfRights()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "SysItThingRight");
        string record = db.Extra("record");
        string unit = db.Extra("unit");
        await AddRightsAsync(db, record, unit);

        var result = await db.ExecuteAsync(
            await db.PlanAsync(RightsSteps(db, record, unit).Select(step => step with { TableClass = CleanupTableClass.Business }).ToArray()),
            db.Profile(await IdsAsync(db, unit, 1)));

        AssertDone(result);
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}] WHERE Number = 1 AND RecordId IS NULL"));
    }
    private static CleanupPlanStep[] RightsSteps(CleanupIntegrationDatabase db, string record, string unit)
    {
        return
        [
            Link(db, 1, db.Parent, "RecordId", record) with { TableClass = CleanupTableClass.Platform },
            Link(db, 2, db.Parent, "SysAdminUnitId", unit) with { TableClass = CleanupTableClass.Platform },
            db.Step(3, record),
            db.Step(4, unit)
        ];
    }

    private static async Task AddRightsAsync(CleanupIntegrationDatabase db, string record, string unit)
    {
        await db.SqlAsync($"""
            CREATE TABLE [{record}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL);
            CREATE TABLE [{unit}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL);
            INSERT INTO [{record}] VALUES (NEWID(), 1), (NEWID(), 2), (NEWID(), 3);
            INSERT INTO [{unit}] VALUES (NEWID(), 1), (NEWID(), 2);
            ALTER TABLE [{db.Parent}] ADD RecordId uniqueidentifier NULL REFERENCES [{record}](Id), SysAdminUnitId uniqueidentifier NULL REFERENCES [{unit}](Id);
            """);
        await db.SqlAsync($"""
            INSERT INTO [{db.Parent}] (Id, Number, CreatedOn) VALUES (NEWID(), 4, '20250101'), (NEWID(), 5, '20250101'), (NEWID(), 6, '20250101');
            UPDATE t SET RecordId = (SELECT Id FROM [{record}] WHERE Number = IIF(t.Number > 4, t.Number - 4, t.Number)), SysAdminUnitId = (SELECT Id FROM [{unit}] WHERE Number = IIF(t.Number > 4, 2, 1)) FROM [{db.Parent}] t;
            """);
    }

    [SkippableFact]
    public async Task AnImageGoesOnlyWhenNoStayingRowPointsAtIt()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string image = await AddImageAsync(db, 4);
        string holder = db.Extra("holder");
        await db.SqlAsync($"""
            CREATE TABLE [{holder}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ImageId uniqueidentifier NULL REFERENCES [{image}](Id));
            INSERT INTO [{holder}] (Id, Number, ImageId) VALUES (NEWID(), 1, {Row(image, 4)});
            """);
        await AddChildAsync(db, 1, Row(db.Parent, 1), ("ImageId", Row(image, 1)));
        await AddChildAsync(db, 2, "NULL", ("ImageId", Row(image, 1)));
        await AddChildAsync(db, 3, Row(db.Parent, 1), ("ImageId", Row(image, 2)));
        await AddChildAsync(db, 4, Row(db.Parent, 1), ("ImageId", Row(image, 4)));

        var result = await db.ExecuteAsync(await db.PlanAsync(
            Link(db, 1, db.Child, "ParentId", db.Parent),
            db.Step(2, db.Parent),
            Link(db, 3, image, "ImageId", db.Child, CleanupAction.ReverseGarbageCollect)));

        AssertDone(result);
        Assert.Equal("2", await NumbersAsync(db, db.Child));
        Assert.Equal("1,3,4", await NumbersAsync(db, image));
        Assert.Equal("1", await NumbersAsync(db, holder));
    }

    [SkippableFact]
    public async Task AChainOfThreeTablesLosesOnlyTheRowsUnderADeletedRecord()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string grandchild = db.Extra("grandchild");
        await AddChildPerParentAsync(db);
        await AddChildAsync(db, 4, "NULL");
        await db.SqlAsync($"""
            CREATE TABLE [{grandchild}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ChildId uniqueidentifier NULL REFERENCES [{db.Child}](Id));
            INSERT INTO [{grandchild}] (Id, Number, ChildId) SELECT NEWID(), Number, Id FROM [{db.Child}];
            INSERT INTO [{grandchild}] (Id, Number, ChildId) VALUES (NEWID(), 5, NULL);
            """);

        var result = await db.ExecuteAsync(
            await db.PlanAsync(
                Link(db, 1, grandchild, "ChildId", db.Child),
                Link(db, 2, db.Child, "ParentId", db.Parent),
                db.Step(3, db.Parent)),
            db.Profile(await IdsAsync(db, db.Parent, 2)));

        AssertDone(result);
        Assert.Equal("2", await NumbersAsync(db, db.Parent));
        Assert.Equal("2,4", await NumbersAsync(db, db.Child));
        Assert.Equal("2,4,5", await NumbersAsync(db, grandchild));
    }

    [SkippableFact]
    public async Task NoTableThatListsRowsToDeleteIsEverCreated()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string image = await AddImageAsync(db, 1);
        await AddChildAsync(db, 1, Row(db.Parent, 1), ("ImageId", Row(image, 1)));
        await AddChildAsync(db, 2, "NULL");
        await db.WatchDeleteListTablesAsync();

        var result = await db.ExecuteAsync(await db.PlanAsync(
            Link(db, 1, db.Child, "ParentId", db.Parent),
            db.Step(2, db.Parent),
            Link(db, 3, image, "ImageId", db.Child, CleanupAction.ReverseGarbageCollect)));

        AssertDone(result);
        Assert.Equal("2", await NumbersAsync(db, db.Child));
        Assert.Equal("", await NumbersAsync(db, image));
        Assert.Empty(await db.DeleteListTablesEverCreatedAsync());
    }

    [SkippableTheory]
    [InlineData("WITH NOCHECK ADD CONSTRAINT [_ch_it_number] CHECK (Number > 1)")]
    [InlineData("ADD Version rowversion NOT NULL")]
    public async Task AKeptRowSurvivesWhenPuttingItBackIsRefused(string obstacle)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedParentsAsync(5000);
        await db.SqlAsync($"ALTER TABLE [{db.Parent}] {obstacle}");
        string key = await db.ForeignKeyNameAsync();

        var result = await EmptyParentsExceptTheFirstAsync(db);

        Assert.Equal("done", result.Status);
        Assert.Equal("1", await NumbersAsync(db, db.Parent));
        Assert.Equal("enabled, trusted", await KeyStateAsync(db, key));
    }

    [SkippableFact]
    public async Task CopyDoesNotRepeatInsertEffects()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedParentsAsync(5000);
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{db.Parent}] AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                INSERT INTO [{db.Audit}] (Changed) SELECT COUNT(*) FROM inserted;
            END
            """);
        long keyBefore = await KeyObjectIdAsync(db, await db.ForeignKeyNameAsync());

        var result = await EmptyParentsExceptTheFirstAsync(db);

        Assert.Equal("done", result.Status);
        Assert.Equal("1", await NumbersAsync(db, db.Parent));
        Assert.NotEqual(keyBefore, await KeyObjectIdAsync(db, await db.ForeignKeyNameAsync()));
        Assert.Contains(result.Steps, step => step.Table == db.Parent && step.Strategy == "Carry");
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Audit}]"));
        Assert.Equal(0, await db.NumberAsync($"SELECT is_disabled FROM sys.triggers WHERE name = '{db.Trigger}'"));
    }

    [SkippableFact]
    public async Task AForeignKeyAStoppedRunHadDroppedIsBackAndTrustedAfterCancelling()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        string key = await db.ForeignKeyNameAsync();
        var run = await StartRunAsync(db);
        await db.Journal.RecordDroppedKeysAsync(db.Session, run, [new CleanupDroppedKey(key, db.Child, db.Parent,
            $"ALTER TABLE [{db.Child}] WITH NOCHECK ADD CONSTRAINT [{key}] FOREIGN KEY ([ParentId]) REFERENCES [{db.Parent}] ([Id])", true)], db.Token);
        await db.SqlAsync($"ALTER TABLE [{db.Child}] DROP CONSTRAINT [{key}]");

        await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token);

        Assert.Equal("enabled, trusted", await KeyStateAsync(db, key));
        Assert.Equal("cancelled", await RunStatusAsync(db, run));
    }

    [SkippableFact]
    public async Task AnIndexAStoppedRunHeldIsEnabledAfterCancelling()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        await db.SqlAsync($"CREATE INDEX [{db.Index}] ON [{db.Child}] (ParentId)");
        var run = await StartRunAsync(db);
        await db.Journal.RecordSchemaChangeAsync(db.Session, run, db.Child + "." + db.Index, "index-held",
            $"ALTER INDEX [{db.Index}] ON [{db.Child}] REBUILD;", db.Token);
        await db.SqlAsync($"ALTER INDEX [{db.Index}] ON [{db.Child}] DISABLE");

        await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token);

        Assert.Equal(0, await db.NumberAsync($"SELECT is_disabled FROM sys.indexes WHERE object_id = OBJECT_ID('{db.Child}') AND name = '{db.Index}'"));
        Assert.Equal("cancelled", await RunStatusAsync(db, run));
    }

    [SkippableFact]
    public async Task ACascadeAClosedRunLeftSuspendedIsBackAndTrustedAfterCancelling()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        string key = await db.ForeignKeyNameAsync();
        var run = await StartRunAsync(db);
        await db.Journal.RecordSchemaChangeAsync(db.Session, run, db.Child + "." + key, "cascade-suspended",
            $"ALTER TABLE [{db.Child}] WITH CHECK CHECK CONSTRAINT [{key}];", db.Token);
        await db.SqlAsync($"ALTER TABLE [{db.Child}] NOCHECK CONSTRAINT [{key}]");
        await db.Journal.CloseRunAsync(db.Session, run, "failed", db.Token);

        await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token);

        Assert.Equal("enabled, trusted", await KeyStateAsync(db, key));
        Assert.Equal(0, await db.Journal.CountPendingSchemaChangesAsync(db.Session, run, db.Token));
    }

    [SkippableFact]
    public async Task ADroppedKeyComesBackUntrustedOrDisabledAsItWas()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedParentsAsync(5000);
        string disabled = await db.ForeignKeyNameAsync();
        string untrusted = db.Extra("untrusted");
        string log = db.Extra("log");
        await db.SqlAsync($"""
            CREATE TABLE [{log}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ParentId uniqueidentifier NULL);
            ALTER TABLE [{log}] WITH NOCHECK ADD CONSTRAINT [{untrusted}] FOREIGN KEY (ParentId) REFERENCES [{db.Parent}](Id);
            ALTER TABLE [{db.Child}] NOCHECK CONSTRAINT [{disabled}];
            """);
        Assert.Equal("enabled, untrusted", await KeyStateAsync(db, untrusted));
        Assert.Equal("disabled, untrusted", await KeyStateAsync(db, disabled));
        long untrustedBefore = await KeyObjectIdAsync(db, untrusted);
        long disabledBefore = await KeyObjectIdAsync(db, disabled);

        var result = await EmptyParentsExceptTheFirstAsync(db);

        Assert.Equal("done", result.Status);
        Assert.Equal("1", await NumbersAsync(db, db.Parent));
        Assert.NotEqual(untrustedBefore, await KeyObjectIdAsync(db, untrusted));
        Assert.NotEqual(disabledBefore, await KeyObjectIdAsync(db, disabled));
        Assert.Equal("enabled, untrusted", await KeyStateAsync(db, untrusted));
        Assert.Equal("disabled, untrusted", await KeyStateAsync(db, disabled));
    }

    [SkippableTheory]
    [InlineData(CleanupAction.SetNull)]
    [InlineData(CleanupAction.RepointToSupervisor)]
    public async Task ALinkStepDoesNotUpdateRowsThatAreAboutToBeDeleted(CleanupAction action)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string owner = await AddOwnerAsync(db);
        await AddChildAsync(db, 1, Row(db.Parent, 1), ("OwnerId", Row(owner, 1)));
        await AddChildAsync(db, 2, "NULL", ("OwnerId", Row(owner, 1)));
        await db.CreateUpdateAuditAsync();
        db.SuspendUpdateTriggersOnRepoint = false;
        var kept = await IdsAsync(db, owner, 2);
        var profile = db.Profile(kept) with { RepointTargets = new Dictionary<string, string> { [owner] = kept[owner][0] } };

        var result = await db.ExecuteAsync(
            await db.PlanAsync(
                Link(db, 1, db.Child, "OwnerId", owner, action),
                Link(db, 2, db.Child, "ParentId", db.Parent),
                db.Step(3, owner),
                db.Step(4, db.Parent)),
            profile);

        AssertDone(result);
        Assert.Equal("2", await NumbersAsync(db, owner));
        Assert.Equal("2", await NumbersAsync(db, db.Child));
        string expected = action == CleanupAction.SetNull ? "OwnerId IS NULL" : $"OwnerId = {Row(owner, 2)}";
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE {expected}"));
        Assert.Equal(1, await db.NumberAsync($"SELECT SUM(Changed) FROM [{db.Audit}]"));
    }

    private static CleanupPlanStep Link(CleanupIntegrationDatabase db, int order, string table, string column, string parent, CleanupAction action = CleanupAction.DeleteLinkedRows)
    {
        return db.Step(order, table, action) with { Column = column, ParentTable = parent };
    }

    private static string Row(string table, int number)
    {
        return $"(SELECT Id FROM [{table}] WHERE Number = {number})";
    }

    private static async Task<string> NumbersAsync(CleanupIntegrationDatabase db, string table)
    {
        return (string)(await db.ScalarAsync($"SELECT ISNULL(STRING_AGG(CONVERT(varchar(max), Number), ',') WITHIN GROUP (ORDER BY Number), '') FROM [{table}]"))!;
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

    private static async Task AddChildPerParentAsync(CleanupIntegrationDatabase db)
    {
        await db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}]");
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

    private static async Task<string> AddImageAsync(CleanupIntegrationDatabase db, int count)
    {
        string image = db.Extra("image");
        await db.SqlAsync($"""
            CREATE TABLE [{image}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL);
            INSERT INTO [{image}] (Id, Number) SELECT NEWID(), n FROM (VALUES (1), (2), (3), (4)) v(n) WHERE n <= {count};
            ALTER TABLE [{db.Child}] ADD ImageId uniqueidentifier NULL REFERENCES [{image}](Id);
            """);
        return image;
    }

    private static async Task<CleanupRunResult> EmptyParentsExceptTheFirstAsync(CleanupIntegrationDatabase db)
    {
        return await db.ExecuteAsync(
            await db.PlanAsync(db.Step(1, db.Parent)),
            db.Profile(await IdsAsync(db, db.Parent, 1)));
    }

    private static async Task<Guid> StartRunAsync(CleanupIntegrationDatabase db)
    {
        var run = Guid.NewGuid();
        var plan = await db.PlanAsync(Link(db, 1, db.Child, "ParentId", db.Parent), db.Step(2, db.Parent));
        await db.Journal.InsertRunAsync(db.Session, run, plan, db.Profile(), false, db.Token);
        await db.Journal.InsertStepsAsync(db.Session, run, plan, db.Token);
        return run;
    }

    private static async Task<string?> RunStatusAsync(CleanupIntegrationDatabase db, Guid run)
    {
        return (string?)await db.ScalarAsync($"SELECT Status FROM _ch_cleanup_run WHERE Id = '{run}' AND FinishedOn IS NOT NULL");
    }

    private static async Task<string> KeyStateAsync(CleanupIntegrationDatabase db, string key)
    {
        return (string?)await db.ScalarAsync($"""
            SELECT CONCAT(IIF(is_disabled = 1, 'disabled', 'enabled'), ', ', IIF(is_not_trusted = 1, 'untrusted', 'trusted'))
            FROM sys.foreign_keys WHERE name = '{key}'
            """) ?? "missing";
    }

    private static async Task<long> KeyObjectIdAsync(CleanupIntegrationDatabase db, string key)
    {
        return await db.NumberAsync($"SELECT object_id FROM sys.foreign_keys WHERE name = '{key}'");
    }

    private static void AssertDone(CleanupRunResult result)
    {
        Assert.True(result.Status == "done", $"{result.Status}: {string.Join("; ", result.Steps.Select(step => step.Message))}");
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Name + ": " + invariant.Observed));
    }
}
