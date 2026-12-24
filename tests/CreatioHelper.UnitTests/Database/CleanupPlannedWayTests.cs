using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupPlannedWayTests
{
    private static readonly string[] OldNames = ["truncate:", "reload", "batched delete", "one delete statement", "one statement", "would break the key", "parent set"];

    [Theory]
    [InlineData("", true)]
    [InlineData("INSERT INTO Audit(Id) SELECT Id FROM deleted;", false)]
    [InlineData("THROW 51000, 'guard', 1;", false)]
    public void ChecksTriggerReplacement(string extra, bool mayDisable)
    {
        var introspection = new SchemaIntrospectionResult("TestDb", "13.0", DateTimeOffset.UnixEpoch, "fingerprint",
            CreatioProductInfo.Unknown, null,
            [new("Contact", 100, 1, true, false, true, true, true, true, DateTime.UnixEpoch, true),
             new("SysImage", 100, 1, true, false, false, true, true, true, DateTime.UnixEpoch, true)],
            [], [new("FK_Photo", "Contact", "PhotoId", "SysImage", "Id", "NO_ACTION", false, false, true, false)],
            [new("TR_Photo", "Contact", false, false, false, true, false,
                $"DELETE FROM SysImage WHERE Id IN (SELECT deleted.PhotoId FROM deleted); {extra}")],
            [new("Contact", "PhotoId", true, "SysImage", GuidColumnResolution.ForeignKey)], [], [],
            new(0, 0, 0, 0), new(0, 0, 0, 0), [], CleanupEngineCapabilities.ForMsSql("13.0", "Enterprise"));
        var profile = new CleanupProfile("test", ["Contact"], new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, CleanupTableOverride>(), false, false, false, 0);
        var plan = new CleanupPlanner().BuildPlan(introspection,
            [new("Contact", CleanupTableClass.Business, "test", "root"), new("SysImage", CleanupTableClass.Platform, "test", "images")], profile, null);
        Assert.Contains(plan.Steps, step => step.Action == CleanupAction.ReverseGarbageCollect && step.Trigger == "TR_Photo");
        Assert.Equal(mayDisable, Assert.Single(plan.TriggerDecisions, trigger => trigger.Trigger == "TR_Photo").MayBeDisabled);
    }

    [Fact]
    public void ThePlanSaysTheWayIsChosenAtRunTimeAndNamesNoOldMethod()
    {
        var plan = BuildPlan();

        var deletes = plan.Steps.Where(step => step.Action is CleanupAction.DeleteAllRows or CleanupAction.DeleteLinkedRows or CleanupAction.DeleteOrphans).ToList();
        Assert.Contains(deletes, step => step.Table == "Contact");
        Assert.Contains(deletes, step => step.Table == "ContactLog" && !step.UsesStaging);
        Assert.Contains(deletes, step => step.SelfReferenceColumn == "UpperId");
        Assert.All(deletes, step => Assert.Equal("ChosenAtRunTime", step.Strategy.ToString()));
        Assert.All(deletes.Where(step => !step.Reason.StartsWith("a second pass", StringComparison.Ordinal)), step => Assert.Contains("the way the table is emptied is chosen when the run reaches it, by the share of rows that stay", step.Reason, StringComparison.Ordinal));
        Assert.All(plan.Steps, step => Assert.DoesNotContain(OldNames, name => step.Reason.Contains(name, StringComparison.OrdinalIgnoreCase)));
        Assert.All(plan.Warnings, warning => Assert.DoesNotContain(OldNames, name => warning.Contains(name, StringComparison.OrdinalIgnoreCase)));
    }

    [Theory]
    [InlineData("one column")]
    [InlineData("two columns")]
    [InlineData("cascade")]
    public void AKeyWithoutAStepIsNamedForWhatTheRunDoesWithIt(string key)
    {
        List<CleanupForeignKeyInfo> keys = key switch
        {
            "one column" => [new("FK_InvoicePart_Invoice", "InvoicePart", "InvoiceId", "Invoice", "Id", "NO_ACTION", false, false, false, false)],
            "two columns" =>
            [
                new("FK_InvoicePart_Invoice", "InvoicePart", "InvoiceId", "Invoice", "Id", "NO_ACTION", false, false, false, false),
                new("FK_InvoicePart_Invoice", "InvoicePart", "InvoiceNumber", "Invoice", "Number", "NO_ACTION", false, false, false, false)
            ],
            _ => [new("FK_InvoicePart_Invoice", "InvoicePart", "InvoiceId", "Invoice", "Id", "CASCADE", false, false, false, false)]
        };
        var introspection = new SchemaIntrospectionResult("TestDb", "16.0", DateTimeOffset.UnixEpoch, "fingerprint",
            CreatioProductInfo.Unknown, null,
            [new("Invoice", 10, 1, true, false, true, true, true, true, DateTime.UnixEpoch, true),
             new("InvoicePart", 10, 1, true, false, true, true, true, true, DateTime.UnixEpoch, true)],
            [], keys,
            [], [new("InvoicePart", "InvoiceId", false, "Invoice", GuidColumnResolution.ForeignKey)], [], [],
            new(0, 0, 0, 0), new(0, 0, 0, 0), [], CleanupEngineCapabilities.ForMsSql("16.0", "Enterprise"));
        var profile = new CleanupProfile("test", ["Invoice"], new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, CleanupTableOverride> { ["InvoicePart"] = new("InvoicePart", null, CleanupOverrideAction.Keep) },
            false, false, false, 0);

        var plan = new CleanupPlanner().BuildPlan(introspection,
            [new("Invoice", CleanupTableClass.Business, "test", "root"), new("InvoicePart", CleanupTableClass.Business, "test", "a part")], profile, null);

        var named = plan.Warnings.Where(warning => warning.Contains("InvoicePart.InvoiceId -> Invoice", StringComparison.Ordinal)).ToList();
        Assert.All(plan.Warnings, warning => Assert.DoesNotContain("NOT EXECUTABLE", warning, StringComparison.Ordinal));
        switch (key)
        {
            case "one column":
                string checkedKey = Assert.Single(named);
                Assert.Equal($"1 enabled foreign key(s) point at records this run deletes and no step of the plan covers them. The run checks them against the data before anything is deleted: if rows that stay point at records that go, nothing is deleted and the run is refused with {CleanupRunStatus.KeyBlocksDelete}: InvoicePart.InvoiceId -> Invoice", checkedKey);
                break;
            case "two columns":
                string uncheckedKey = Assert.Single(named);
                Assert.Equal("WARNING: 1 enabled foreign key column(s) point at records this run deletes and no step of the plan covers them, and they are not checked before the run because the key has several columns: if rows that stay point at records that go, the server refuses the delete during the run and the run stops halfway. Keep the records these rows point at, or mark the tables these rows are in to be cleaned, then build the plan again: InvoicePart.InvoiceId -> Invoice", uncheckedKey);
                break;
            default:
                Assert.Empty(named);
                break;
        }
    }

    [Fact]
    public void AKeyCoveredOnlyByStepsTheRunDoesNotCountAsCoveringIsNamedAsChecked()
    {
        var introspection = new SchemaIntrospectionResult("TestDb", "16.0", DateTimeOffset.UnixEpoch, "fingerprint",
            CreatioProductInfo.Unknown, null,
            [new("Contact", 10, 1, true, false, true, true, true, true, DateTime.UnixEpoch, true),
             new("SysAdminUnit", 10, 1, true, false, true, true, true, true, DateTime.UnixEpoch, true)],
            [], [new("FK_SysAdminUnit_Contact", "SysAdminUnit", "ContactId", "Contact", "Id", "NO_ACTION", false, false, true, false)],
            [new("TR_SysAdminUnit_Guard", "SysAdminUnit", false, false, true, false, false, "IF UPDATE(ContactId) RAISERROR('the contact must not change', 16, 1)")],
            [new("SysAdminUnit", "ContactId", true, "Contact", GuidColumnResolution.ForeignKey)], [], [],
            new(0, 0, 0, 0), new(0, 0, 0, 0), [], CleanupEngineCapabilities.ForMsSql("16.0", "Enterprise"));
        var profile = new CleanupProfile("test", ["Contact"], new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, CleanupTableOverride> { ["SysAdminUnit"] = new("SysAdminUnit", null, CleanupOverrideAction.Clean) }, false, false, false, 0);

        var plan = new CleanupPlanner().BuildPlan(introspection,
            [new("Contact", CleanupTableClass.Business, "test", "root"), new("SysAdminUnit", CleanupTableClass.Business, "test", "users")], profile, null);

        var onTheKey = plan.Steps.Where(step => step.Table == "SysAdminUnit" && step.Column == "ContactId").ToList();
        Assert.NotEmpty(onTheKey);
        Assert.All(onTheKey, step => Assert.NotNull(step.FilterColumn));
        Assert.Contains(plan.Warnings, warning => warning.StartsWith("1 enabled foreign key(s) point at records this run deletes", StringComparison.Ordinal)
            && warning.EndsWith(": SysAdminUnit.ContactId -> Contact", StringComparison.Ordinal));
    }

    [Fact]
    public void ThePlanDoesNotSpeakOfWaysTheRunNeverTakes()
    {
        Assert.DoesNotContain(BuildPlan(CleanupEngineCapabilities.ForMsSql("11.0.7001.0", "Standard")).Warnings, warning => warning.Contains("deleting faster", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task TheReportOfARunNamesTheWayThatReallyRan()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        string log = db.Extra("log");
        await db.SqlAsync($"CREATE TABLE [{log}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, Goes int NOT NULL)");
        await db.SqlAsync($"INSERT INTO [{log}] (Id, Number, Goes) VALUES (NEWID(), 1, 1), (NEWID(), 2, 0), (NEWID(), 3, 0)");
        string kept = ((Guid)(await db.ScalarAsync($"SELECT Id FROM [{db.Parent}] WHERE Number = 1"))!).ToString();

        var result = await db.ExecuteAsync(
            await db.PlanAsync(db.Step(1, log) with { FilterColumn = "Goes", FilterValue = "1" }, db.Step(2, db.Child), db.Step(3, db.Parent)),
            db.Profile(new Dictionary<string, IReadOnlyList<string>> { [db.Parent] = [kept] }));

        Assert.Equal("done", result.Status);
        Assert.Equal(["Batches", "Truncate", "Carry"], result.Steps.OrderBy(step => step.StepNumber).Select(step => step.Strategy));
    }

    [SkippableTheory]
    [InlineData("Truncate")]
    [InlineData("ReloadSurvivors")]
    [InlineData("BatchedDelete")]
    [InlineData("BatchedDeleteWithoutIndexes")]
    [InlineData("SingleStatement")]
    public async Task APlanStoredByAnOlderVersionIsReadAndDescribedTheNewWay(string name)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var plan = await db.PlanAsync(
            db.Step(1, db.Child, CleanupAction.SetNull) with { Column = "ParentId", ParentTable = db.Parent },
            db.Step(2, db.Child, CleanupAction.DeleteLinkedRows),
            db.Step(3, db.Parent));
        await db.Executor().StorePlanAsync(db.ConnectionString, plan, db.Profile(), db.Token);
        await db.SqlAsync($"""
            UPDATE _ch_cleanup_step SET Strategy = '{name}';
            UPDATE _ch_cleanup_run SET ProfileJson = REPLACE(ProfileJson, '"UnusedBlobMinBytes"', '"ReloadMaxSurvivorRows":100000,"ReloadMaxSurvivorShare":0.01,"UnusedBlobMinBytes"') WHERE ProfileJson NOT LIKE '%ReloadMaxSurvivorRows%';
            """);

        var stored = await db.Executor().ReadLastPlanAsync(db.ConnectionString, db.Token);

        Assert.NotNull(stored);
        Assert.Equal(["SingleStatement", "ChosenAtRunTime", "ChosenAtRunTime"], stored!.Plan.Steps.Select(step => step.Strategy.ToString()));
        Assert.Equal(1, await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_run WHERE ProfileJson LIKE '%ReloadMaxSurvivorRows%'"));
    }

    [SkippableFact]
    public async Task APlanStoredInAJournalWithoutTheTableOfPreparedSetsIsRead()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var plan = await db.PlanAsync(db.Step(1, db.Child, CleanupAction.DeleteLinkedRows), db.Step(2, db.Parent));
        await db.Executor().StorePlanAsync(db.ConnectionString, plan, db.Profile(), db.Token);
        await db.SqlAsync("DROP TABLE _ch_cleanup_materialized");
        var journal = new MsSqlCleanupJournalRepository();

        var stored = await db.Executor().ReadLastPlanAsync(db.ConnectionString, db.Token);

        Assert.NotNull(stored);
        Assert.Equal(2, stored!.Plan.Steps.Count);
        Assert.Empty(await journal.ReadLostRowsAsync(db.Session, stored.RunId, db.Token));
        Assert.Empty(await journal.ReadTableStaysAsync(db.Session, stored.RunId, db.Token));
    }

    [SkippableFact]
    public async Task ARowThatStaysLetsGoOfItsParentInTheSameTableAndTheTableIsCarried()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string node = db.Extra("node");
        await db.SqlAsync($"CREATE TABLE [{node}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, CreatedOn datetime2 NULL, UpperId uniqueidentifier NULL REFERENCES [{node}](Id))");
        await db.SqlAsync($"INSERT INTO [{node}] (Id, Number, CreatedOn) SELECT NEWID(), n, IIF(n <= 4, '20250101', '20200101') FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10)) v(n)");
        await db.SqlAsync($"UPDATE c SET UpperId = u.Id FROM [{node}] c JOIN (VALUES (1, 5), (2, 3), (3, 4), (6, 5), (7, 6), (8, 1)) l(Child, Upper) ON l.Child = c.Number JOIN [{node}] u ON u.Number = l.Upper");
        db.GuidColumns = [new CleanupGuidColumnInfo(node, "UpperId", true, node, GuidColumnResolution.ForeignKey)];
        var introspection = await db.IntrospectionAsync() with { SchemaFingerprint = await db.Schema.ReadFingerprintAsync(db.Session, db.Token) };
        var classes = introspection.Tables.Select(table => new CleanupTableClassification(table.Name, CleanupTableClass.Business, "test", "a business table")).ToList();
        var profile = new CleanupProfile(
            "test",
            [node],
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, CleanupTableOverride> { [node] = new(node, null, CleanupOverrideAction.Auto, new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2024, 1, 1))) },
            EmptyLogTables: false,
            EmptyStateTables: false,
            CollectOrphans: false,
            UnusedBlobMinBytes: 0);
        var plan = new CleanupPlanner().BuildPlan(introspection, classes, profile, null);
        Assert.Equal([node], plan.AcceptedRoots);
        Assert.All(plan.Steps, step => Assert.Null(step.SelfReferenceColumn));

        var result = await db.ExecuteAsync(plan, profile);

        Assert.True(result.Status == "done", $"{result.Status}: {string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes))}");
        Assert.Equal("1>-,2>3,3>4,4>-", (string?)await db.ScalarAsync($"SELECT STRING_AGG(CONCAT(c.Number, '>', ISNULL(CONVERT(varchar(9), u.Number), '-')), ',') WITHIN GROUP (ORDER BY c.Number) FROM [{node}] c LEFT JOIN [{node}] u ON u.Id = c.UpperId"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{node}] WHERE Number = 1 AND UpperId IS NULL"));
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Observed));
        Assert.Contains(result.Steps, step => step.Table == node && step.Strategy == "Carry" && step.AffectedRows == 6);
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.foreign_keys WHERE is_not_trusted = 1 OR is_disabled = 1"));
    }

    private static CleanupPlan BuildPlan(CleanupEngineCapabilities? engine = null)
    {
        var changed = new DateTime(2025, 1, 1);
        var introspection = new SchemaIntrospectionResult(
            "TestDb",
            "16.0",
            DateTimeOffset.UnixEpoch,
            "fingerprint",
            CreatioProductInfo.Unknown,
            null,
            [
                new CleanupTableInfo("Contact", 10, 1, true, false, true, true, true, true, changed, true),
                new CleanupTableInfo("ContactPart", 10, 1, true, false, true, true, true, true, changed, true),
                new CleanupTableInfo("ContactLog", 1000, 5, false, false, false, false, false, true, changed, true)
            ],
            [],
            [
                new CleanupForeignKeyInfo("FK_ContactPart_Contact", "ContactPart", "ContactId", "Contact", "Id", "NO_ACTION", false, false, true, false),
                new CleanupForeignKeyInfo("FK_ContactPart_Upper", "ContactPart", "UpperId", "ContactPart", "Id", "NO_ACTION", false, false, false, true),
                new CleanupForeignKeyInfo("FK_ContactLog_Contact", "ContactLog", "ContactId", "Contact", "Id", "NO_ACTION", false, false, true, false)
            ],
            [],
            [
                new CleanupGuidColumnInfo("ContactPart", "ContactId", true, "Contact", GuidColumnResolution.ForeignKey),
                new CleanupGuidColumnInfo("ContactPart", "UpperId", false, "ContactPart", GuidColumnResolution.ForeignKey),
                new CleanupGuidColumnInfo("ContactLog", "ContactId", true, "Contact", GuidColumnResolution.ForeignKey)
            ],
            [],
            [],
            new OrphanSweepEstimate(1, 0, 0, 0),
            new SysImageBreakdown(0, 0, 0, 0),
            [],
            engine);
        List<CleanupTableClassification> classes =
        [
            new("Contact", CleanupTableClass.Business, "test", "the root of the profile"),
            new("ContactPart", CleanupTableClass.Business, "test", "a part of a contact"),
            new("ContactLog", CleanupTableClass.Log, "test", "a journal")
        ];
        var profile = new CleanupProfile(
            "test",
            ["Contact"],
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, CleanupTableOverride>(),
            EmptyLogTables: true,
            EmptyStateTables: false,
            CollectOrphans: true,
            UnusedBlobMinBytes: 0);
        return new CleanupPlanner().BuildPlan(introspection, classes, profile, null);
    }
}
