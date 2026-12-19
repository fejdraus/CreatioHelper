using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupCarryingOnTests
{
    public static TheoryData<string, string, int> PlacesToStop => new()
    {
        { "data", nameof(ICleanupDataRepository.ChangeReferencesAsync), 1 },
        { "data", nameof(ICleanupDataRepository.PutRowsBackAsync), 1 },
        { "journal", nameof(ICleanupJournalRepository.MarkStepsAsync), 2 },
        { "schema", nameof(ICleanupSchemaRepository.ReadTableTraitsAsync), 3 },
        { "data", nameof(ICleanupDataRepository.CopyStayingRowsAsync), 2 },
        { "data", nameof(ICleanupDataRepository.PutRowsBackAsync), 2 },
        { "journal", nameof(ICleanupJournalRepository.RecordSchemaChangeAsync), 2 },
        { "schema", nameof(ICleanupSchemaRepository.RunSchemaScriptAsync), 2 },
        { "schema", nameof(ICleanupSchemaRepository.RunSchemaScriptAsync), 5 },
        { "journal", nameof(ICleanupJournalRepository.MarkSchemaChangeRevertedAsync), 1 },
        { "journal", nameof(ICleanupJournalRepository.CloseRunAsync), 1 }
    };

    [SkippableTheory]
    [MemberData(nameof(PlacesToStop))]
    public async Task AStoppedRunCarriesOnAndEndsTheSame(string repository, string call, int onCall)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var world = await World.CreateAsync(db);

        var stopped = await world.StopAsync(repository, call, onCall);

        Assert.Null(await db.Executor().WhyRunCannotContinueAsync(db.ConnectionString, stopped, db.Token));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}] WHERE Number = 1"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE Number = 1"));
        var result = await world.RunAsync(db.Executor());
        Assert.Equal(stopped, result.RunId);
        await world.AssertFinishedAsync(result);
    }

    [SkippableTheory]
    [MemberData(nameof(PlacesToStop))]
    public async Task AStoppedRunThatIsCancelledGivesTheSchemaBackAndTheNextRunFinishes(string repository, string call, int onCall)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var world = await World.CreateAsync(db);
        var stopped = await world.StopAsync(repository, call, onCall);

        await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token);

        await world.AssertSchemaIsAsItWasAsync();
        Assert.Equal("cancelled", (string?)await db.ScalarAsync($"SELECT Status FROM _ch_cleanup_run WHERE Id = '{stopped}' AND FinishedOn IS NOT NULL"));
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.tables WHERE name LIKE '[_]ch[_]s%'"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}] WHERE Number = 1"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE Number = 1"));
        var result = await world.RunAsync(db.Executor());
        Assert.NotEqual(stopped, result.RunId);
        await world.AssertFinishedAsync(result);
    }

    [SkippableFact]
    public async Task AStoppedRunSaysWhatItChangedInTheSchema()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var world = await World.CreateAsync(db);
        var stopped = await world.StopAsync("data", nameof(ICleanupDataRepository.CopyStayingRowsAsync), 2);

        string? borrowed = await db.Executor().DescribeBorrowedSchemaAsync(db.ConnectionString, stopped, db.Token);

        Assert.Equal("missing", await world.KeyStateAsync(world.ChildKey));
        Assert.StartsWith("2 foreign key(s) were dropped", borrowed, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task ARunThatStoppedWhileATriggerWasHeldCarriesOnAndReleasesIt()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        await db.SqlAsync($"""
            CREATE TRIGGER [{db.Trigger}] ON [{db.Child}] AFTER DELETE AS
            BEGIN
                DELETE FROM [{db.Parent}] WHERE Id IN (SELECT ParentId FROM deleted);
            END
            """);
        var collect = db.Step(2, db.Parent, CleanupAction.ReverseGarbageCollect) with { Column = "ParentId", ParentTable = db.Child, Trigger = db.Trigger };
        var plan = await db.PlanAsync(db.Step(1, db.Child), collect) with
        {
            TriggerDecisions = [new(db.Trigger, db.Child, true, false, true, "explicit test permission", collect.Table)]
        };
        var breaking = db.Executor(data: CleanupBreakingCall<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), nameof(ICleanupDataRepository.TruncateTableAsync), 1));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await db.ExecuteAsync(plan, executor: breaking));
        Assert.Equal(1, await db.NumberAsync($"SELECT is_disabled FROM sys.triggers WHERE name = '{db.Trigger}'"));

        var result = await db.ExecuteAsync(plan);

        Assert.Equal("done", result.Status);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(0, await db.NumberAsync($"SELECT is_disabled FROM sys.triggers WHERE name = '{db.Trigger}'"));
    }

    [SkippableFact]
    public async Task AKeyThatCannotComeBackIsAWarningAndIsTriedAgain()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var world = await World.CreateAsync(db);
        var breaking = db.Executor(data: CleanupBreakingCall<ICleanupDataRepository>.Over(
            world.Data,
            nameof(ICleanupDataRepository.CopyStayingRowsAsync),
            2,
            () => db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, ParentId) VALUES (NEWID(), 999, NEWID())")));

        var result = await world.RunAsync(breaking);

        Assert.Equal("failed", result.Status);
        Assert.Contains(result.Notes, note => note.StartsWith($"WARNING: rows that should have gone are left in 1 table(s): {db.Child}: 1 row(s)", StringComparison.Ordinal));
        Assert.False(result.Invariants.Single(invariant => invariant.Name.StartsWith("I2", StringComparison.Ordinal)).Passed);
        Assert.Contains(result.Notes, note => note.StartsWith("WARNING: 1 schema change(s) could not be put back", StringComparison.Ordinal) && note.Contains(world.ChildKey, StringComparison.Ordinal));
        await db.SqlAsync($"DELETE FROM [{db.Child}] WHERE Number = 999");
        await db.Executor().CancelOpenRunAsync(db.ConnectionString, db.Token);
        await world.AssertSchemaIsAsItWasAsync();
    }

    [SkippableFact]
    public async Task AnUnfinishedRunOfAnOlderVersionIsClosedWithItsLeftoversAndANewOneRuns()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var world = await World.CreateAsync(db);
        var old = Guid.NewGuid();
        await db.Journal.InsertRunAsync(db.Session, old, world.Plan, world.Profile, false, db.Token);
        await db.Journal.InsertStepsAsync(db.Session, old, world.Plan, db.Token);
        await db.Journal.RecordDroppedKeysAsync(db.Session, old, [new CleanupDroppedKey(world.ChildKey, db.Child, db.Parent,
            $"ALTER TABLE [{db.Child}] WITH NOCHECK ADD CONSTRAINT [{world.ChildKey}] FOREIGN KEY ([ParentId]) REFERENCES [{db.Parent}] ([Id])", true)], db.Token);
        await db.Journal.RecordSchemaChangeAsync(db.Session, old, db.Child + "." + db.Index, "index-held", $"ALTER INDEX [{db.Index}] ON [{db.Child}] REBUILD;", db.Token);
        await db.SqlAsync($"""
            UPDATE _ch_cleanup_run SET Mechanism = NULL, BeforeFingerprint = SchemaFingerprint, MaterializedOn = SYSDATETIME() WHERE Id = '{old}';
            ALTER TABLE [{db.Child}] DROP CONSTRAINT [{world.ChildKey}];
            CREATE INDEX [{db.Index}] ON [{db.Child}] (ParentId);
            ALTER INDEX [{db.Index}] ON [{db.Child}] DISABLE;
            CREATE TABLE [_ch_del_{db.Child}] (Id uniqueidentifier NOT NULL PRIMARY KEY);
            CREATE TABLE [_ch_pnd_{db.Child}] (Id uniqueidentifier NOT NULL PRIMARY KEY);
            CREATE TABLE [_ch_frn_{db.Child}] (Id uniqueidentifier NOT NULL PRIMARY KEY);
            CREATE TABLE [_ch_rgc_{db.Child}] (Id uniqueidentifier NOT NULL PRIMARY KEY);
            """);
        Assert.Equal(world.Plan.SchemaFingerprint, await db.Schema.ReadFingerprintAsync(db.Session, db.Token));
        Assert.Equal(world.Plan.Steps.Count, (await db.Executor().ReadLastPlanAsync(db.ConnectionString, db.Token))!.Plan.Steps.Count);
        Assert.Contains("an older version", await db.Executor().WhyRunCannotContinueAsync(db.ConnectionString, old, db.Token), StringComparison.Ordinal);

        var result = await world.RunAsync(db.Executor());

        await world.AssertFinishedAsync(result);
        Assert.NotEqual(old, result.RunId);
        Assert.Contains(result.Notes, note => note.Contains($"run {old} cannot be continued: an older version", StringComparison.Ordinal));
        Assert.Equal("cancelled", (string?)await db.ScalarAsync($"SELECT Status FROM _ch_cleanup_run WHERE Id = '{old}' AND FinishedOn IS NOT NULL"));
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.tables WHERE LEFT(name, 8) IN ('_ch_del_', '_ch_pnd_', '_ch_frn_', '_ch_rgc_')"));
        Assert.Equal(0, await db.NumberAsync($"SELECT is_disabled FROM sys.indexes WHERE name = '{db.Index}'"));
    }

    [SkippableFact]
    public async Task ADryRunCountsWhatWouldGoAndChangesNothing()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var world = await World.CreateAsync(db);
        string before = await world.ChecksumAsync();
        long key = await db.NumberAsync($"SELECT object_id FROM sys.foreign_keys WHERE name = '{world.ChildKey}'");

        var result = await world.RunAsync(db.Executor(), dryRun: true);

        Assert.Equal("dry-run", result.Status);
        Assert.Equal(0, result.RowsAffected);
        Assert.Equal(before, await world.ChecksumAsync());
        Assert.Equal(key, await db.NumberAsync($"SELECT object_id FROM sys.foreign_keys WHERE name = '{world.ChildKey}'"));
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_schema_change"));
        Assert.Equal([1, 302, 302, 302, 1], result.Steps.Select(step => step.PlannedRows));
        Assert.Contains(result.Steps, step => step.Table == db.Child && step.Message?.StartsWith("1 row(s) stay, listed in ", StringComparison.Ordinal) == true);
        Assert.Contains(result.Steps, step => step.Table == world.Log && step.Message == "0 row(s) stay and none is listed");
        Assert.Equal("dry-run", (string?)await db.ScalarAsync($"SELECT Status FROM _ch_cleanup_run WHERE Id = '{result.RunId}'"));
        await world.AssertFinishedAsync(await world.RunAsync(db.Executor()));
    }

    [SkippableFact]
    public async Task ADryRunDoesNotTouchARealRunThatStoppedHalfway()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var world = await World.CreateAsync(db);
        var stopped = await world.StopAsync("data", nameof(ICleanupDataRepository.PutRowsBackAsync), 2);

        var dry = await world.RunAsync(db.Executor(), dryRun: true);

        Assert.Equal("run-in-progress", dry.Status);
        var result = await world.RunAsync(db.Executor());
        Assert.Equal(stopped, result.RunId);
        await world.AssertFinishedAsync(result);
    }

    [SkippableFact]
    public async Task ARealRunDoesNotCarryOnADryRunThatStopped()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        var world = await World.CreateAsync(db);
        var breaking = db.Executor(journal: CleanupBreakingCall<ICleanupJournalRepository>.Over(db.Journal, nameof(ICleanupJournalRepository.CloseRunAsync), 1));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await world.RunAsync(breaking, dryRun: true));

        var result = await world.RunAsync(db.Executor());

        await world.AssertFinishedAsync(result);
    }

    private sealed class World
    {
        private readonly CleanupIntegrationDatabase _db;
        private string _logKey = string.Empty;
        private string _fingerprint = string.Empty;

        private World(CleanupIntegrationDatabase db)
        {
            _db = db;
        }

        public string Owner => _db.Extra("owner");

        public string Log => _db.Extra("log");

        public string ChildKey { get; private set; } = string.Empty;

        public CleanupPlan Plan { get; private set; } = null!;

        public CleanupProfile Profile { get; private set; } = null!;

        public ICleanupDataRepository Data { get; } = new CleanupSyntheticDataRepository();

        public static async Task<World> CreateAsync(CleanupIntegrationDatabase db)
        {
            var world = new World(db) { _logKey = db.Extra("logkey") };
            await db.SeedParentsAsync(300);
            await db.SqlAsync($"""
                CREATE TABLE [{world.Owner}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL);
                INSERT INTO [{world.Owner}] (Id, Number) VALUES (NEWID(), 1);
                ALTER TABLE [{db.Child}] ADD OwnerId uniqueidentifier NULL REFERENCES [{world.Owner}](Id);
                CREATE TABLE [{world.Log}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ParentId uniqueidentifier NULL);
                INSERT INTO [{world.Log}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}] WHERE Number <> 1;
                ALTER TABLE [{world.Log}] WITH NOCHECK ADD CONSTRAINT [{world._logKey}] FOREIGN KEY (ParentId) REFERENCES [{db.Parent}](Id) ON DELETE CASCADE;
                """);
            await db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, ParentId, OwnerId) SELECT NEWID(), p.Number, p.Id, o.Id FROM [{db.Parent}] p CROSS JOIN [{world.Owner}] o");
            world.ChildKey = (string)(await db.ScalarAsync($"SELECT name FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('{db.Child}') AND referenced_object_id = OBJECT_ID('{db.Parent}')"))!;
            string kept = ((Guid)(await db.ScalarAsync($"SELECT Id FROM [{db.Parent}] WHERE Number = 1"))!).ToString();
            world.Profile = db.Profile(new Dictionary<string, IReadOnlyList<string>> { [db.Parent] = [kept] });
            world.Plan = await db.PlanAsync(
                db.Step(1, db.Child, CleanupAction.SetNull) with { Column = "OwnerId", ParentTable = world.Owner },
                db.Step(2, world.Log, CleanupAction.DeleteLinkedRows),
                db.Step(3, db.Child, CleanupAction.DeleteLinkedRows),
                db.Step(4, db.Parent),
                db.Step(5, world.Owner));
            world._fingerprint = world.Plan.SchemaFingerprint;
            return world;
        }

        public async Task<CleanupRunResult> RunAsync(ICleanupExecutor executor, bool dryRun = false)
        {
            return await _db.ExecuteAsync(Plan, Profile, executor: executor, dryRun: dryRun);
        }

        public async Task<Guid> StopAsync(string repository, string call, int onCall)
        {
            var executor = repository switch
            {
                "data" => _db.Executor(data: CleanupBreakingCall<ICleanupDataRepository>.Over(Data, call, onCall)),
                "schema" => _db.Executor(schema: CleanupBreakingCall<ICleanupSchemaRepository>.Over(_db.Schema, call, onCall)),
                _ => _db.Executor(journal: CleanupBreakingCall<ICleanupJournalRepository>.Over(_db.Journal, call, onCall))
            };
            var stopped = await Assert.ThrowsAsync<InvalidOperationException>(async () => await RunAsync(executor));
            Assert.Equal("the run is stopped here by the test", stopped.Message);
            return (Guid)(await _db.ScalarAsync("SELECT Id FROM _ch_cleanup_run WHERE FinishedOn IS NULL"))!;
        }

        public async Task AssertFinishedAsync(CleanupRunResult result)
        {
            Assert.True(result.Status == "done", $"{result.Status}: {string.Join("; ", result.Steps.Select(step => step.Message))}");
            Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Name + ": " + invariant.Observed));
            Assert.Equal("1", await NumbersAsync(_db.Parent));
            Assert.Equal("1", await NumbersAsync(_db.Child));
            Assert.Equal("", await NumbersAsync(Log));
            Assert.Equal("", await NumbersAsync(Owner));
            Assert.Equal(1, await _db.NumberAsync($"SELECT COUNT(*) FROM [{_db.Child}] c JOIN [{_db.Parent}] p ON p.Id = c.ParentId"));
            Assert.Equal(0, await _db.NumberAsync("SELECT COUNT(*) FROM sys.tables WHERE name LIKE '[_]ch[_]s%' OR name LIKE '[_]ch[_]k%'"));
            Assert.Equal(0, await _db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_schema_change WHERE RevertedOn IS NULL"));
            await AssertSchemaIsAsItWasAsync();
        }

        public async Task AssertSchemaIsAsItWasAsync()
        {
            Assert.Equal("enabled, trusted, NO_ACTION", await KeyStateAsync(ChildKey));
            Assert.Equal("enabled, untrusted, CASCADE", await KeyStateAsync(_logKey));
            Assert.Equal(0, await _db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_schema_change WHERE RevertedOn IS NULL"));
            Assert.Equal(_fingerprint, await _db.Schema.ReadFingerprintAsync(_db.Session, _db.Token));
        }

        public async Task<string> KeyStateAsync(string key)
        {
            return (string?)await _db.ScalarAsync($"""
                SELECT CONCAT(IIF(is_disabled = 1, 'disabled', 'enabled'), ', ', IIF(is_not_trusted = 1, 'untrusted', 'trusted'), ', ', delete_referential_action_desc)
                FROM sys.foreign_keys WHERE name = '{key}'
                """) ?? "missing";
        }

        public async Task<string> ChecksumAsync()
        {
            return (string)(await _db.ScalarAsync($"""
                SELECT CONCAT((SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM [{_db.Parent}]), ' ', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM [{_db.Child}]), ' ',
                    (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM [{Log}]), ' ', (SELECT COUNT(*) FROM [{_db.Child}] WHERE OwnerId IS NOT NULL))
                """))!;
        }

        private async Task<string> NumbersAsync(string table)
        {
            return (string)(await _db.ScalarAsync($"SELECT ISNULL(STRING_AGG(CONVERT(varchar(max), Number), ',') WITHIN GROUP (ORDER BY Number), '') FROM [{table}]"))!;
        }
    }
}
