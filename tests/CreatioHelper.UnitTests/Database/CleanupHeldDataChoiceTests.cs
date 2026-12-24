using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupHeldDataChoiceTests : IDisposable
{
    private static readonly CleanupRowFilter NewestWithoutData = new(KeepNewest: 10, DropData: true);

    private readonly string _folder = Directory.CreateTempSubdirectory("ch_held_data_").FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, true);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData(null, false)]
    public void AConditionForEveryTableStoredEarlierIsReadWithItsChoice(string? stored, bool dropData)
    {
        var options = new Dictionary<string, string> { [CleanupRowFilter.KeepNewestOption] = "10" };
        if (stored is not null)
        {
            options[CleanupRowFilter.DropDataOption] = stored;
        }

        Assert.Equal(new CleanupRowFilter(KeepNewest: 10, DropData: dropData), CleanupRowFilter.FromOptions(options));
    }

    [Fact]
    public void TheChoiceIsPartOfTheDescriptionOnlyWhileTheConditionHoldsRows()
    {
        Assert.NotEqual((NewestWithoutData with { DropData = false }).Describe(), NewestWithoutData.Describe());
        Assert.Equal(new CleanupRowFilter(MaxRows: 5).Describe(), new CleanupRowFilter(MaxRows: 5, DropData: true).Describe());
    }

    [Fact]
    public void EachTableFollowsItsOwnConditionAndChoice()
    {
        var plan = Plan(new CleanupRowFilter(KeepNewest: 3), NewestWithoutData);

        Assert.All(plan.Steps.Where(step => step.Table == "Contact" && step.RowFilter is not null), step => Assert.Equal(NewestWithoutData, step.RowFilter));
        Assert.Equal(new CleanupRowFilter(KeepNewest: 3), plan.Steps.Single(step => step.Table == "Account" && step.Action == CleanupAction.DeleteAllRows).RowFilter);
    }

    [Fact]
    public void ATableWithoutCreatedOnIsNotAskedForItsNewestRows()
    {
        var plan = Plan(null, new CleanupRowFilter(KeepNewest: 3, MaxRows: 7), contactHasCreatedOn: false);

        Assert.All(plan.Steps.Where(step => step.Table == "Contact"), step => Assert.False(step.RowFilter?.HasKeepNewest ?? false));
        Assert.Equal(7, plan.Steps.Single(step => step.Table == "Contact" && step.Action == CleanupAction.DeleteAllRows).RowFilter?.MaxRows);
        Assert.Contains(plan.Warnings, warning => warning.Contains("no CreatedOn column", StringComparison.Ordinal) && warning.Contains("Contact", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("the condition drops the data", 7L)]
    [InlineData("a record is kept without its data", 7L)]
    [InlineData("the data stays", null)]
    public void ARowLimitRidesOnTheLinkToAParentThatLosesItsData(string parent, long? expected)
    {
        var overrides = new Dictionary<string, CleanupTableOverride>(StringComparer.OrdinalIgnoreCase)
        {
            ["Account"] = new("Account", null, CleanupOverrideAction.Auto, new CleanupRowFilter(KeepNewest: 3, DropData: parent == "the condition drops the data")),
            ["Contact"] = new("Contact", null, CleanupOverrideAction.Auto, new CleanupRowFilter(MaxRows: 7))
        };
        var kept = new Dictionary<string, IReadOnlyList<string>>();
        if (parent == "a record is kept without its data")
        {
            kept["Account"] = [Guid.NewGuid().ToString()];
        }

        var plan = new CleanupPlanner().BuildPlan(Introspection(true), Classes(), new CleanupProfile("test", ["Account"], kept, kept, overrides, false, false, false, 0, null, []), null);

        Assert.Equal(expected, plan.Steps.Single(step => step.Table == "Contact" && step.Action == CleanupAction.DeleteLinkedRows).RowFilter?.MaxRows);
        Assert.Equal(expected is null, plan.Warnings.Any(warning => warning.StartsWith("a row limit", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TheOverrideFileCarriesTheChoiceAndAnOlderFileKeepsTheData()
    {
        string path = Path.Combine(_folder, "overrides.json");
        var store = new CleanupOverrideStore();
        await store.SaveAsync(path, Introspection(true), Classes(), Plan(null, null),
            new Dictionary<string, CleanupTableOverride> { ["Contact"] = new("Contact", null, CleanupOverrideAction.Auto, NewestWithoutData) }, CancellationToken.None);

        Assert.Equal(NewestWithoutData, (await store.LoadAsync(path, CancellationToken.None)).Single(item => item.Table == "Contact").RowFilter);

        var lines = await File.ReadAllLinesAsync(path);
        await File.WriteAllLinesAsync(path, lines.Where(line => !line.Contains("KeepLinkedData", StringComparison.Ordinal)));

        Assert.Equal(new CleanupRowFilter(KeepNewest: 10), (await store.LoadAsync(path, CancellationToken.None)).Single(item => item.Table == "Contact").RowFilter);
    }

    [Fact]
    public async Task AFileThatLeftATableOutOfTheConditionForEveryTableIsReadAsNoCondition()
    {
        string path = Path.Combine(_folder, "unrestricted.json");
        var store = new CleanupOverrideStore();
        await store.SaveAsync(path, Introspection(true), Classes(), Plan(null, null), new Dictionary<string, CleanupTableOverride>(), CancellationToken.None);
        string text = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, text.Replace("\"DateCondition\": \"\"", $"\"DateCondition\": \"{CleanupRowFilter.UnrestrictedMarker}\"", StringComparison.Ordinal));

        Assert.Contains(CleanupRowFilter.UnrestrictedMarker, await File.ReadAllTextAsync(path), StringComparison.Ordinal);
        Assert.All(await store.LoadAsync(path, CancellationToken.None), table => Assert.Null(table.RowFilter));
    }

    [Fact]
    public async Task TheSettingsProfileCarriesTheChoiceAndAnOlderProfileKeepsTheData()
    {
        var store = new FileCleanupSettingsProfileStore(_folder);
        var saved = new CleanupSettingsProfile("nightly", DateTimeOffset.UnixEpoch, [], new Dictionary<string, string>(), [], [], [],
            [new CleanupSettingsTableDecision("Contact", "auto", KeepNewest: 10, DropData: true)], [], []);
        await store.SaveAsync("site", saved, CancellationToken.None);

        Assert.True((await store.LoadAsync("site", "nightly", CancellationToken.None))!.TableDecisions.Single().DropData);

        string path = Directory.EnumerateFiles(_folder, "*.json", SearchOption.AllDirectories).Single();
        string text = await File.ReadAllTextAsync(path);
        Assert.Contains("DropData", text, StringComparison.OrdinalIgnoreCase);
        await File.WriteAllTextAsync(path, System.Text.RegularExpressions.Regex.Replace(text, ",\\s*\"DropData\":\\s*true", string.Empty, System.Text.RegularExpressions.RegexOptions.IgnoreCase));

        Assert.False((await store.LoadAsync("site", "nightly", CancellationToken.None))!.TableDecisions.Single().DropData);
    }

    [SkippableFact]
    public async Task TheDecisionTableCarriesTheChoiceAndAnOlderRowKeepsTheData()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var store = new MsSqlCleanupDecisionStore();
        var decision = new CleanupTableOverride("Contact", null, CleanupOverrideAction.Auto, NewestWithoutData);
        await db.SqlAsync("""
            CREATE TABLE _ch_cleanup_decision (TableName sysname NOT NULL CONSTRAINT PK_ch_cleanup_decision PRIMARY KEY, DecidedAction nvarchar(20) NOT NULL, DecidedOn datetime2 NOT NULL, FilterKeepNewest bigint NULL);
            INSERT INTO _ch_cleanup_decision VALUES ('Account', 'Auto', SYSDATETIME(), 10);
            """);

        Assert.Equal(new CleanupRowFilter(KeepNewest: 10), (await store.LoadAsync(db.ConnectionString, db.Token)).Tables.Single().RowFilter);

        await store.WriteTableDecisionAsync(db.ConnectionString, decision, db.Token);
        var written = await store.LoadAsync(db.ConnectionString, db.Token);
        Assert.Equal(NewestWithoutData, written.Tables.Single(table => table.Table == "Contact").RowFilter);

        await store.WriteTableDecisionAsync(db.ConnectionString, decision with { RowFilter = NewestWithoutData with { DropData = false } }, db.Token);
        Assert.False((await store.LoadAsync(db.ConnectionString, db.Token)).Tables.Single(table => table.Table == "Contact").RowFilter!.DropData);

        await db.SqlAsync($"INSERT INTO _ch_cleanup_decision (TableName, DecidedAction, DecidedOn, FilterOperator) VALUES ('Order', 'Auto', SYSDATETIME(), '{CleanupRowFilter.UnrestrictedMarker}')");
        Assert.Null((await store.LoadAsync(db.ConnectionString, db.Token)).Tables.Single(table => table.Table == "Order").RowFilter);

        await store.SaveAsync(db.ConnectionString, written, db.Token);
        Assert.Equal(NewestWithoutData, (await store.LoadAsync(db.ConnectionString, db.Token)).Tables.Single(table => table.Table == "Contact").RowFilter);
    }

    [SkippableFact]
    public async Task AKeptRecordNamedForMoreReasonsThanTheColumnHoldsIsSavedWithTheReasonCut()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var store = new MsSqlCleanupDecisionStore();
        string reason = string.Join("; ", Enumerable.Range(1, 120).Select(number => $"named by system setting Setting{number:D4}"));
        Assert.True(reason.Length > 1000);

        await store.WriteKeptRecordAsync(db.ConnectionString, new CleanupKeepEntry("Contact", Guid.NewGuid(), "Integration", reason), db.Token);

        string stored = (await store.LoadAsync(db.ConnectionString, db.Token)).KeptRecords.Single().Reason;
        Assert.Equal(1000, stored.Length);
        Assert.Equal(reason[..999] + "…", stored);
    }

    [SkippableFact]
    public async Task ARecordHeldByConfigurationStillSaysSoAfterItsMergedReasonIsCut()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var store = new MsSqlCleanupDecisionStore();
        var id = Guid.NewGuid();
        var entries = Enumerable.Range(1, 40)
            .Select(number => new CleanupKeepEntry("Contact", id, "Integration", $"listed by the owner as record {number:D4} of the account manager list"))
            .Append(new CleanupKeepEntry("Contact", id, "Integration", "named by system setting IntegrationContact"))
            .ToList();
        var merged = Assert.Single(CleanupKeepSurvival.Merge(entries));
        Assert.True(merged.Reason.Length > 1000);

        await store.WriteKeptRecordAsync(db.ConnectionString, merged, db.Token);

        var stored = (await store.LoadAsync(db.ConnectionString, db.Token)).KeptRecords.Single();
        Assert.True(CleanupKeepSurvival.HeldByConfiguration(stored.Reason), stored.Reason);
    }

    [SkippableFact]
    public async Task TheJournalCarriesTheChoiceAndAnOlderRunKeepsTheData()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var run = Guid.NewGuid();
        var plan = await db.PlanAsync(db.Step(1, db.Parent) with { RowFilter = NewestWithoutData, HasCreatedOnColumn = true });
        await db.Journal.InsertRunAsync(db.Session, run, plan, db.Profile(), false, db.Token);
        await db.Journal.InsertStepsAsync(db.Session, run, plan, db.Token);

        Assert.Equal(NewestWithoutData, (await db.Journal.ReadPlanOfRunAsync(db.Session, run, db.Token))!.Plan!.Steps.Single().RowFilter);

        await db.SqlAsync("ALTER TABLE _ch_cleanup_step DROP COLUMN FilterDropData");
        await db.Journal.EnsureResumeColumnsAsync(db.Session, db.Token);

        Assert.Equal(new CleanupRowFilter(KeepNewest: 10), (await db.Journal.ReadPlanOfRunAsync(db.Session, run, db.Token))!.Plan!.Steps.Single().RowFilter);
    }

    [SkippableTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ARunStoppedInOrAfterThePreparationCarriesOnWithTheStoredChoice(bool dropData, bool insideThePreparation)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"""
            ALTER TABLE [{db.Child}] ADD SecondId uniqueidentifier NULL REFERENCES [{db.Parent}](Id);
            """);
        await db.SqlAsync($"""
            INSERT INTO [{db.Child}] (Id, Number, ParentId, SecondId) SELECT NEWID(), Number, Id, (SELECT Id FROM [{db.Parent}] WHERE Number = 1) FROM [{db.Parent}];
            INSERT INTO [{db.Child}] (Id, Number) VALUES (NEWID(), 9);
            """);
        Task<CleanupPlan> PlanAsync(bool choice)
        {
            return db.PlanAsync(
                db.Step(1, db.Child, CleanupAction.DeleteLinkedRows),
                db.Step(2, db.Child, CleanupAction.DeleteLinkedRows) with { Column = "SecondId" },
                db.Step(3, db.Parent) with { RowFilter = new CleanupRowFilter(KeepNewest: 2, DropData: choice), HasCreatedOnColumn = true });
        }

        if (insideThePreparation)
        {
            await db.StopWhenAListIsCreatedForAsync(db.Child);
            await Assert.ThrowsAnyAsync<Exception>(async () => await db.ExecuteAsync(await PlanAsync(dropData)));
            await db.SqlAsync($"UPDATE [{db.Audit}] SET RunStatus = 'pass'");
        }
        else
        {
            var breaking = db.Executor(data: CleanupBreakingCall<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), nameof(ICleanupDataRepository.CountTableRowsAsync), 1));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await db.ExecuteAsync(await PlanAsync(dropData), executor: breaking));
        }

        var stopped = (Guid)(await db.ScalarAsync("SELECT Id FROM _ch_cleanup_run WHERE FinishedOn IS NULL"))!;

        var result = await db.ExecuteAsync(await PlanAsync(!dropData));

        Assert.Equal(stopped, result.RunId);
        Assert.Equal("done", result.Status);
        Assert.Equal("2,3", (string?)await db.ScalarAsync($"SELECT STRING_AGG(Number, ',') WITHIN GROUP (ORDER BY Number) FROM [{db.Parent}]"));
        Assert.Equal(dropData ? "9" : "2,3,9", (string?)await db.ScalarAsync($"SELECT STRING_AGG(Number, ',') WITHIN GROUP (ORDER BY Number) FROM [{db.Child}]"));
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.tables WHERE name LIKE '[_]ch[_]k%'"));
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARowLimitOfAChildIsTheSameAfterAStop(bool insideThePreparation)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"""
            INSERT INTO [{db.Child}] (Id, Number, CreatedOn, ParentId) SELECT NEWID(), n, DATEADD(day, n, '20200101'), (SELECT Id FROM [{db.Parent}] WHERE Number = IIF(n > 100, 1, 2))
            FROM (SELECT TOP (105) CONVERT(int, ROW_NUMBER() OVER (ORDER BY (SELECT 1))) AS n FROM sys.all_columns) v;
            """);
        var plan = await db.PlanAsync(
            db.Step(1, db.Child, CleanupAction.DeleteLinkedRows) with { RowFilter = new CleanupRowFilter(MaxRows: 30), HasCreatedOnColumn = true },
            db.Step(2, db.Parent) with { RowFilter = new CleanupRowFilter(KeepNewest: 2, DropData: true), HasCreatedOnColumn = true });
        if (insideThePreparation)
        {
            await db.StopWhenAListIsCreatedForAsync(db.Child);
            await Assert.ThrowsAnyAsync<Exception>(() => db.ExecuteAsync(plan));
            await db.SqlAsync($"UPDATE [{db.Audit}] SET RunStatus = 'pass'");
        }
        else
        {
            var breaking = db.Executor(data: CleanupBreakingCall<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), nameof(ICleanupDataRepository.CountTableRowsAsync), 1));
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.ExecuteAsync(plan, executor: breaking));
        }

        var stopped = (Guid)(await db.ScalarAsync("SELECT Id FROM _ch_cleanup_run WHERE FinishedOn IS NULL"))!;

        var result = await db.ExecuteAsync(plan);

        Assert.Equal((stopped, "done"), (result.RunId, result.Status));
        Assert.Equal("31 100 70", (string?)await db.ScalarAsync($"SELECT CONCAT(MIN(Number), ' ', MAX(Number), ' ', COUNT(*)) FROM [{db.Child}]"));
    }

    private static CleanupPlan Plan(CleanupRowFilter? account, CleanupRowFilter? contact, bool contactHasCreatedOn = true)
    {
        var overrides = new Dictionary<string, CleanupTableOverride>(StringComparer.OrdinalIgnoreCase)
        {
            ["Account"] = new("Account", null, CleanupOverrideAction.Auto, account),
            ["Contact"] = new("Contact", null, CleanupOverrideAction.Auto, contact)
        };
        var empty = new Dictionary<string, IReadOnlyList<string>>();
        var profile = new CleanupProfile("test", ["Account", "Contact"], empty, empty, overrides, false, false, false, 0, null, []);
        return new CleanupPlanner().BuildPlan(Introspection(contactHasCreatedOn), Classes(), profile, null);
    }

    private static List<CleanupTableClassification> Classes()
    {
        return [new("Account", CleanupTableClass.Business, "test", "a root"), new("Contact", CleanupTableClass.Business, "test", "a root the cascade also reaches")];
    }

    private static SchemaIntrospectionResult Introspection(bool contactHasCreatedOn)
    {
        return new SchemaIntrospectionResult("TestDb", "16.0", DateTimeOffset.UnixEpoch, "fingerprint", CreatioProductInfo.Unknown, null,
            [
                new CleanupTableInfo("Account", 50, 2, true, false, true, true, true, true, new DateTime(2025, 1, 1), true),
                new CleanupTableInfo("Contact", 500, 5, true, false, true, true, true, true, new DateTime(2025, 1, 1), contactHasCreatedOn)
            ],
            [],
            [new CleanupForeignKeyInfo("FK_Contact_Account", "Contact", "AccountId", "Account", "Id", "NO_ACTION", false, false, true, false)],
            [],
            [new CleanupGuidColumnInfo("Contact", "AccountId", true, "Account", GuidColumnResolution.ForeignKey)],
            [], [], new OrphanSweepEstimate(1, 0, 0, 0), new SysImageBreakdown(0, 0, 0, 0), []);
    }
}
