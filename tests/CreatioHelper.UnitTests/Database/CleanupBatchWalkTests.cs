using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupBatchWalkTests
{
    [SkippableFact]
    public async Task LaterBatchesDoNotReadTheRowsAlreadyPassed()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var world = await LargeWorld.CreateAsync(db, "clustered");

        var (result, reads) = await world.RunAsync();

        AssertDone(result);
        await world.AssertEmptiedAsync();
        double early = reads.Skip(1).Take(3).Average();
        double late = reads.Skip(6).Take(3).Average();
        Assert.True(late < early * 1.5, $"the pages read per batch grow: {string.Join(", ", reads)}");
    }

    [SkippableTheory]
    [InlineData("clustered by Id", "Id uniqueidentifier NOT NULL PRIMARY KEY", "", true)]
    [InlineData("clustered by Id first", "Id uniqueidentifier NOT NULL", "CREATE CLUSTERED INDEX CX ON [{0}] (Id, Number)", true)]
    [InlineData("a heap with an index on Id", "Id uniqueidentifier NOT NULL PRIMARY KEY NONCLUSTERED", "", false)]
    [InlineData("another clustered index", "Id uniqueidentifier NOT NULL PRIMARY KEY NONCLUSTERED", "CREATE CLUSTERED INDEX CX ON [{0}] (Number)", false)]
    [InlineData("clustered with Id second", "Id uniqueidentifier NOT NULL PRIMARY KEY NONCLUSTERED", "CREATE CLUSTERED INDEX CX ON [{0}] (Number, Id)", false)]
    [InlineData("no index on Id", "Id uniqueidentifier NOT NULL", "", false)]
    public async Task UsesAvailableIdIndex(string shape, string column, string after, bool goesOn)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        string table = await CreatePlainAsync(db, column, "NEWID()", 1000);
        if (after.Length > 0)
        {
            await db.SqlAsync(string.Format(after, table));
        }

        int along = 0;
        int fromTheStart = 0;

        var result = await db.ExecuteAsync(await db.PlanAsync(Goes(db, table)), executor: db.Executor(data: Counting(() => along++, () => fromTheStart++)));

        AssertDone(result);
        Assert.Equal(250, result.RowsAffected);
        Assert.Equal(750, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}] WHERE Goes = 0"));
        Assert.True(goesOn ? along >= 3 && fromTheStart == 0 : along == 0 && fromTheStart == 3, $"{shape}: {along} batch(es) went on, {fromTheStart} began at the start");
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_schema_change"));
        Assert.Contains(result.Notes, note => note.StartsWith("how the tables were emptied: ", StringComparison.Ordinal) && note.EndsWith($"and {(goesOn ? 1 : 0)} of them in order of Id", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task ADisabledClusteredIndexOnIdIsNotFollowed()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string table = await CreatePlainAsync(db, "Id uniqueidentifier NOT NULL", "NEWID()", 10);
        await db.SqlAsync($"CREATE CLUSTERED INDEX CX ON [{table}] (Id)");
        Assert.Equal("CX", (await db.Schema.ReadTableTraitsAsync(db.Session, table, [], db.Token)).IdIndex);

        await db.SqlAsync($"ALTER INDEX CX ON [{table}] DISABLE");

        Assert.Null((await db.Schema.ReadTableTraitsAsync(db.Session, table, [], db.Token)).IdIndex);
    }

    [SkippableFact]
    public async Task ABatchUnderATriggerThatDeletesInsteadReadsOnlyItsOwnRange()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var world = await LargeWorld.CreateAsync(db, "deletes instead");
        long pages = await db.NumberAsync($"SELECT SUM(in_row_data_page_count) FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID('{db.Child}') AND index_id IN (0, 1)");

        var (result, reads) = await world.RunAsync();

        AssertDone(result);
        await world.AssertEmptiedAsync();
        Assert.True(reads.Skip(1).Take(8).Max() < pages * 1.5, $"a batch reads more than the {pages} pages of the whole table: {string.Join(", ", reads)}");
    }

    [SkippableFact]
    public async Task ARunStoppedAfterAConflictReleaseCarriesOnAndEndsDone()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(nullable: false);
        var plan = await PlanWithAConflictAsync(db);
        var breaking = db.Executor(data: WritingRowsDuringTheRun(db), journal: CleanupBreakingCall<ICleanupJournalRepository>.Over(db.Journal, nameof(ICleanupJournalRepository.CloseRunAsync), 1));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await db.ExecuteAsync(plan, nullable: false, executor: breaking));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));

        var result = await db.ExecuteAsync(plan, nullable: false);

        AssertDone(result);
    }

    [SkippableTheory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public async Task ATableIsCountedOnceUnlessSomethingChangedIt(bool conflict, int counts)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(nullable: false);
        var plan = conflict ? await PlanWithAConflictAsync(db) : await db.PlanAsync(db.Step(1, db.Parent));
        int counted = 0;
        void Count(string call, object?[] args)
        {
            counted += call == nameof(ICleanupDataRepository.CountTableRowsAsync) && args.OfType<CleanupTableStay>().Single().Table == db.Parent ? 1 : 0;
        }

        var data = conflict ? WritingRowsDuringTheRun(db, Count) : CleanupWatchedCalls<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), Count);

        var result = await db.ExecuteAsync(plan, nullable: false, executor: db.Executor(data: data));

        AssertDone(result);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
        Assert.Equal(counts, counted);
        Assert.Equal(conflict, result.Notes.Any(note => note.Contains($"after deleting 3 row(s) of {db.Child}", StringComparison.Ordinal)));
    }

    [SkippableFact]
    public async Task ATableIsCountedAgainAfterItsLinksWereReleased()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(5);
        string kept = ((Guid)(await db.ScalarAsync($"SELECT Id FROM [{db.Child}] WHERE Number = 1"))!).ToString();
        int counted = 0;
        var data = CleanupWatchedCalls<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), (call, args) =>
        {
            counted += call == nameof(ICleanupDataRepository.CountTableRowsAsync) && args.OfType<CleanupTableStay>().Single().Table == db.Parent ? 1 : 0;
        });

        var result = await db.ExecuteAsync(
            await db.PlanAsync(db.Step(1, db.Child, CleanupAction.DeleteLinkedRows), db.Step(2, db.Parent)),
            db.Profile(new Dictionary<string, IReadOnlyList<string>> { [db.Child] = [kept] }),
            executor: db.Executor(data: data));

        AssertDone(result);
        Assert.Equal(3, counted);
    }

    [SkippableTheory]
    [InlineData("PRIMARY KEY")]
    [InlineData("PRIMARY KEY NONCLUSTERED")]
    public async Task ATriggerThatRefusesAWholeBatchDoesNotHoldTheRowsBehindIt(string key)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        string table = await CreatePlainAsync(db, "Id int NOT NULL " + key, "n", 1600);
        await AddInsteadOfTriggerAsync(db, table, "AND Number > 600");

        var result = await db.ExecuteAsync(await db.PlanAsync(Goes(db, table)));

        Assert.Equal(150, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}] WHERE Goes = 1"));
        Assert.Equal(250, result.RowsAffected);
        Assert.Equal("failed", result.Status);
        Assert.Contains(result.Notes, note => note.StartsWith($"WARNING: rows that should have gone are left in 1 table(s): {table}: 150 row(s)", StringComparison.Ordinal));
        Assert.False(result.Invariants.Single(invariant => invariant.Name.StartsWith("I4", StringComparison.Ordinal)).Passed);
    }

    [SkippableTheory]
    [InlineData("Id is not unique and the table is clustered by it", "Id uniqueidentifier NOT NULL INDEX IX CLUSTERED", "CONVERT(uniqueidentifier, CONVERT(binary(16), n % 4))")]
    [InlineData("Id is not unique", "Id uniqueidentifier NOT NULL INDEX IX NONCLUSTERED", "CONVERT(uniqueidentifier, CONVERT(binary(16), n % 4))")]
    [InlineData("Id is a number", "Id int NOT NULL PRIMARY KEY", "n")]
    [InlineData("Id is a text", "Id varchar(40) NOT NULL PRIMARY KEY", "CONCAT(N'row ', n)")]
    [InlineData("Id has no index", "Id uniqueidentifier NOT NULL", "NEWID()")]
    [InlineData("the table has no Id", "Code int NOT NULL", "n")]
    public async Task EveryRowThatGoesIsDeletedInSeveralBatches(string shape, string column, string value)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        string table = await CreatePlainAsync(db, column, value, 1000);

        var result = await db.ExecuteAsync(await db.PlanAsync(Goes(db, table) with { UsesStaging = column.StartsWith("Id", StringComparison.Ordinal) }));

        AssertDone(result);
        Assert.True(result.RowsAffected == 250, $"{shape}: {result.RowsAffected} row(s) were deleted");
        Assert.Equal(750, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}] WHERE Goes = 0"));
        Assert.Equal(750, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}]"));
    }

    [SkippableTheory]
    [InlineData("AFTER", "CLUSTERED")]
    [InlineData("AFTER", "NONCLUSTERED")]
    [InlineData("INSTEAD OF", "CLUSTERED")]
    [InlineData("INSTEAD OF", "NONCLUSTERED")]
    public async Task RowsWithoutAnIdGoToo(string kind, string index)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        string table = await CreatePlainAsync(db, "Id uniqueidentifier NULL INDEX IX " + index, "IIF(n % 4 < 3, NULL, NEWID())", 600);
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{table}] {kind} DELETE AS
            BEGIN
                SET NOCOUNT ON;
                {(kind == "AFTER" ? string.Empty : $"DELETE FROM [{table}] WHERE Number IN (SELECT Number FROM deleted);")}
                INSERT INTO [{db.Audit}] (Changed) SELECT COUNT(*) FROM deleted;
            END
            """);

        var result = await db.ExecuteAsync(await db.PlanAsync(db.Step(1, table)));

        AssertDone(result);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}]"));
        Assert.Equal(600, result.RowsAffected);
        Assert.Equal(600, await db.NumberAsync($"SELECT SUM(Changed) FROM [{db.Audit}]"));
        Assert.Equal(100, await db.NumberAsync($"SELECT MAX(Changed) FROM [{db.Audit}]"));
    }

    [SkippableFact]
    public async Task AProtectedHierarchyGoesFromTheLeavesInSeveralBatches()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        string table = await CreatePlainAsync(db, "Id uniqueidentifier NOT NULL PRIMARY KEY, UpperId uniqueidentifier NULL", "NEWID(), NULL", 2000, "Id, UpperId");
        await db.SqlAsync($"""
            UPDATE c SET UpperId = u.Id FROM [{table}] c JOIN [{table}] u ON u.Number = c.Number - 400 WHERE c.Goes = 1;
            ALTER TABLE [{table}] ADD CONSTRAINT [{db.Extra("self")}] FOREIGN KEY (UpperId) REFERENCES [{table}](Id);
            """);

        var result = await db.ExecuteAsync(await db.PlanAsync(Goes(db, table) with { SelfReferenceColumn = "UpperId" }));

        AssertDone(result);
        Assert.Equal(500, result.RowsAffected);
        Assert.Equal(1500, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}]"));
    }

    [SkippableFact]
    public async Task RowsATriggerAddsBehindTheBorderGoToo()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        string table = await CreatePlainAsync(db, "Id int NOT NULL PRIMARY KEY", "n", 1000);
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{table}] AFTER DELETE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT INTO [{table}] (Id, Number, Goes) SELECT -Id, -Number, 1 FROM deleted WHERE Id BETWEEN 1 AND 40;
            END
            """);

        var result = await db.ExecuteAsync(await db.PlanAsync(Goes(db, table)));

        AssertDone(result);
        Assert.Equal(260, result.RowsAffected);
        Assert.Equal(750, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}]"));
    }

    [SkippableTheory]
    [InlineData("a whole batch is refused", "PRIMARY KEY NONCLUSTERED", "AND Number > 600", true, 150)]
    [InlineData("a part of every batch is refused", "PRIMARY KEY NONCLUSTERED", "AND Number % 16 <> 1", true, 100)]
    [InlineData("one row is refused", "PRIMARY KEY NONCLUSTERED", "AND Number <> 1", true, 1)]
    [InlineData("nothing is refused", "PRIMARY KEY NONCLUSTERED", "", false, 0)]
    [InlineData("no index begins with Id", "", "AND Number > 600", false, 400)]
    [InlineData("the only index on Id has a filter", "INDEX IX NONCLUSTERED WHERE Id IS NOT NULL", "AND Number > 600", false, 400)]
    public async Task HeapUsesFallbackIndex(string name, string key, string condition, bool goesOn, int left)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        string table = await CreatePlainAsync(db, "Id uniqueidentifier NOT NULL " + key, "NEWID()", 1600);
        await AddInsteadOfTriggerAsync(db, table, condition);
        int along = 0;
        int fromTheStart = 0;

        var result = await db.ExecuteAsync(await db.PlanAsync(Goes(db, table)), executor: db.Executor(data: Counting(() => along++, () => fromTheStart++)));

        Assert.Equal(left == 0 ? "done" : "failed", result.Status);
        Assert.Equal(left, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}] WHERE Goes = 1"));
        Assert.Equal(1200 + left, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}]"));
        Assert.Equal(400 - left, result.RowsAffected);
        Assert.Equal(400 - left, await db.NumberAsync("SELECT AffectedRows FROM _ch_cleanup_step WHERE StepNumber = 1"));
        Assert.Equal(400, await db.NumberAsync("SELECT PlannedRows FROM _ch_cleanup_step WHERE StepNumber = 1"));
        Assert.True(goesOn ? along > 0 && fromTheStart == 1 : along == 0, $"{name}: {along} batch(es) went on, {fromTheStart} began at the start");
        Assert.Equal(goesOn ? 1 : 0, result.Notes.Count(note => note.StartsWith($"{table}: a trigger did not let every row go, so the batches go on in order of Id", StringComparison.Ordinal)));
        Assert.Equal(!goesOn && left > 0 ? 1 : 0, result.Notes.Count(note => note.StartsWith($"{table}: a trigger did not let every row go, and no index begins with Id to go on by", StringComparison.Ordinal)));
        Assert.Contains(result.Notes, note => note.EndsWith($"and {(goesOn ? 1 : 0)} of them in order of Id", StringComparison.Ordinal));
        Assert.True(left == 0 || result.Notes.Any(note => note.StartsWith($"WARNING: rows that should have gone are left in 1 table(s): {table}: {left} row(s)", StringComparison.Ordinal)));
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_schema_change"));
    }

    [SkippableFact]
    public async Task ShortBatchesOfAChainAreNotTakenForARefusal()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        string table = await CreatePlainAsync(db, "Id uniqueidentifier NOT NULL PRIMARY KEY NONCLUSTERED, UpperId uniqueidentifier NULL", "NEWID(), NULL", 2000, "Id, UpperId");
        await db.SqlAsync($"""
            UPDATE c SET UpperId = u.Id FROM [{table}] c JOIN [{table}] u ON u.Number = c.Number - 40 WHERE c.Goes = 1;
            ALTER TABLE [{table}] ADD CONSTRAINT [{db.Extra("self")}] FOREIGN KEY (UpperId) REFERENCES [{table}](Id);
            """);
        await AddInsteadOfTriggerAsync(db, table, string.Empty);
        int along = 0;
        int fromTheStart = 0;

        var result = await db.ExecuteAsync(
            await db.PlanAsync(Goes(db, table) with { SelfReferenceColumn = "UpperId" }),
            executor: db.Executor(data: Counting(() => along++, () => fromTheStart++)));

        AssertDone(result);
        Assert.Equal(500, result.RowsAffected);
        Assert.Equal(1500, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}]"));
        Assert.True(along == 0 && fromTheStart > 5, $"{along} batch(es) went on, {fromTheStart} began at the start");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunStoppedAfterItWentOnInOrderOfIdEndsTheSame(bool cancelled)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        string table = await CreatePlainAsync(db, "Id int NOT NULL PRIMARY KEY NONCLUSTERED", "n", 1600);
        await AddInsteadOfTriggerAsync(db, table, "AND Number > 600");
        var plan = await db.PlanAsync(Goes(db, table));
        var breaking = db.Executor(data: CleanupBreakingCall<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), nameof(ICleanupDataRepository.DeleteNextGoingRowsAsync), 4));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await db.ExecuteAsync(plan, executor: breaking));
        Assert.Equal(250, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}] WHERE Goes = 1"));
        if (cancelled)
        {
            await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token);
        }

        var result = await db.ExecuteAsync(plan);

        Assert.Equal("failed", result.Status);
        Assert.Equal(150, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}] WHERE Goes = 1"));
        Assert.Equal(1350, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}]"));
        Assert.Equal(100, result.RowsAffected);
        Assert.Contains(result.Notes, note => note.StartsWith($"WARNING: rows that should have gone are left in 1 table(s): {table}: 150 row(s)", StringComparison.Ordinal));
    }

    private static ICleanupDataRepository Counting(Action along, Action fromTheStart)
    {
        return CleanupWatchedCalls<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), (call, _) =>
        {
            if (call == nameof(ICleanupDataRepository.DeleteNextGoingRowsAsync))
            {
                along();
            }

            if (call == nameof(ICleanupDataRepository.DeleteGoingRowsAsync))
            {
                fromTheStart();
            }
        });
    }

    private static CleanupPlanStep Goes(CleanupIntegrationDatabase db, string table)
    {
        return db.Step(1, table) with { FilterColumn = "Goes", FilterValue = "1" };
    }

    private static string Numbers(int count)
    {
        return $"(SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_columns a CROSS JOIN sys.all_columns b) numbers";
    }

    private static async Task<string> CreatePlainAsync(CleanupIntegrationDatabase db, string columns, string values, int count, string? names = null)
    {
        string table = db.Extra("plain");
        names ??= columns.Split(' ')[0];
        await db.SqlAsync($"CREATE TABLE [{table}] ({columns}, Number int NOT NULL, Goes int NOT NULL)");
        await db.SqlAsync($"INSERT INTO [{table}] ({names}, Number, Goes) SELECT {values}, n, IIF(n % 4 = 1, 1, 0) FROM {Numbers(count)}");
        return table;
    }

    private static async Task<CleanupPlan> PlanWithAConflictAsync(CleanupIntegrationDatabase db)
    {
        await db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, Flag, ParentId) SELECT NEWID(), Number, 1, Id FROM [{db.Parent}]");
        await db.SqlAsync($"CREATE TRIGGER [{db.Trigger}] ON [{db.Parent}] AFTER DELETE AS INSERT INTO [{db.Audit}] (Changed) SELECT COUNT(*) FROM deleted");
        return await db.PlanAsync(db.Step(1, db.Child) with { FilterColumn = "Flag", FilterValue = "1" }, db.Step(2, db.Parent));
    }

    private static ICleanupDataRepository WritingRowsDuringTheRun(CleanupIntegrationDatabase db, Action<string, object?[]>? seen = null)
    {
        bool written = false;
        return CleanupWatchedCalls<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), (call, args) =>
        {
            seen?.Invoke(call, args);
            if (!written && call == nameof(ICleanupDataRepository.CountTableRowsAsync) && args.OfType<CleanupTableStay>().Single().Table == db.Parent)
            {
                written = true;
                db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, Flag, ParentId) SELECT NEWID(), 100 + Number, 1, Id FROM [{db.Parent}]").GetAwaiter().GetResult();
            }
        });
    }

    private static async Task AddInsteadOfTriggerAsync(CleanupIntegrationDatabase db, string table, string condition)
    {
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{table}] INSTEAD OF DELETE AS
            BEGIN
                SET NOCOUNT ON;
                DELETE FROM [{table}] WHERE Id IN (SELECT Id FROM deleted) {condition};
            END
            """);
    }

    private static void AssertDone(CleanupRunResult result)
    {
        Assert.True(result.Status == "done", $"{result.Status}: {string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes))}");
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Name + ": " + invariant.Observed));
    }

    private sealed class LargeWorld
    {
        private const int Rows = 10000;

        private readonly CleanupIntegrationDatabase _db;

        private LargeWorld(CleanupIntegrationDatabase db)
        {
            _db = db;
        }

        public CleanupPlan Plan { get; private set; } = null!;

        public CleanupProfile Profile { get; private set; } = null!;

        public static async Task<LargeWorld> CreateAsync(CleanupIntegrationDatabase db, string shape)
        {
            db.BatchSize = 100;
            await db.SqlAsync($"ALTER TABLE [{db.Child}] ADD Filler char(800) NOT NULL DEFAULT ''");
            await db.SeedChildrenAsync(Rows);
            await db.SqlAsync($"""
                UPDATE [{db.Child}] SET ParentId = (SELECT Id FROM [{db.Parent}] WHERE Number = 2) WHERE Number > 0 AND Number % 10 = 0;
                DELETE FROM [{db.Child}] WHERE Number < 0;
                """);
            if (shape == "deletes instead")
            {
                await AddInsteadOfTriggerAsync(db, db.Child, string.Empty);
            }

            string kept = ((Guid)(await db.ScalarAsync($"SELECT Id FROM [{db.Parent}] WHERE Number = 1"))!).ToString();
            return new LargeWorld(db)
            {
                Profile = db.Profile(new Dictionary<string, IReadOnlyList<string>> { [db.Parent] = [kept] }),
                Plan = await db.PlanAsync(db.Step(1, db.Child, CleanupAction.DeleteLinkedRows), db.Step(2, db.Parent))
            };
        }

        public async Task<(CleanupRunResult Result, List<long> Reads)> RunAsync()
        {
            var marks = new List<long>();
            var journal = CleanupWatchedCalls<ICleanupJournalRepository>.Over(_db.Journal, (call, args) =>
            {
                if (call == nameof(ICleanupJournalRepository.MarkStepAsync) && Equals(args[3], 1))
                {
                    int session = ((MsSqlCleanupSession)args[0]!).Connection.ServerProcessId;
                    marks.Add(_db.NumberAsync($"SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = {session}").GetAwaiter().GetResult());
                }
            });
            var result = await _db.ExecuteAsync(Plan, Profile, executor: _db.Executor(journal: journal));
            Assert.True(marks.Count >= 10, $"only {marks.Count} batch(es) ran");
            return (result, marks.Zip(marks.Skip(1), (from, to) => to - from).ToList());
        }

        public async Task AssertEmptiedAsync()
        {
            Assert.Equal(Rows - Rows / 10, await _db.NumberAsync($"SELECT COUNT(*) FROM [{_db.Child}]"));
            Assert.Equal(0, await _db.NumberAsync($"SELECT COUNT(*) FROM [{_db.Child}] WHERE Number % 10 = 0"));
        }
    }
}
