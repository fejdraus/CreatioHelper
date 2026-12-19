using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupServerFilledColumnTests
{
    private const string Truncated = "emptied in one operation";
    private const string Carried = "emptied by carrying the surviving rows out and back";
    private const string Batched = "deleted in batches";

    [SkippableTheory]
    [InlineData("identity", "Filled int IDENTITY(5, 3) NOT NULL", "SELECT 1", true)]
    [InlineData("identity key", "Filled bigint IDENTITY(1, 1) NOT NULL UNIQUE", "SELECT 1", true)]
    [InlineData("rowversion", "Filled rowversion NOT NULL", "SELECT 1", true)]
    [InlineData("computed", "Filled AS Number * 2", "SELECT 1", true)]
    [InlineData("computed and stored, with an index", "Filled AS Number * 2 PERSISTED", "CREATE INDEX [{1}] ON [{0}] (Filled)", true)]
    [InlineData("computed, with an index", "Filled AS CONCAT(Number, '-', Number)", "CREATE INDEX [{1}] ON [{0}] (Filled)", true)]
    [InlineData("rowguidcol", "Filled uniqueidentifier ROWGUIDCOL NOT NULL DEFAULT NEWID()", "SELECT 1", true)]
    [InlineData("all of them", "Filled int IDENTITY(1, 1) NOT NULL, Twice AS Number * 2 PERSISTED, Version rowversion, RowId uniqueidentifier ROWGUIDCOL NOT NULL DEFAULT NEWID()", "SELECT 1", true)]
    public async Task ATableWithAColumnTheServerFillsTakesTheOrdinaryPath(string name, string column, string after, bool keepsItsValue)
    {
        foreach (int staying in new[] { 0, 1 })
        {
            await using var db = await CleanupIntegrationDatabase.CreateAsync();
            string table = await CreateAsync(db, column);
            await db.SqlAsync(string.Format(after, table, db.Index));
            string before = await FirstRowAsync(db, table, "Filled");

            var result = await EmptyAsync(db, [table], staying);

            AssertDone(result);
            bool needsDelete = staying > 0 && column.Contains("rowversion", StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(staying == 0 ? Truncated : needsDelete ? Batched : Carried, await MessageAsync(db, 1), StringComparison.Ordinal);
            Assert.Equal(staying, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}]"));
            if (staying == 1)
            {
                Assert.True(keepsItsValue == (before == await FirstRowAsync(db, table, "Filled")), $"{name}: the row that stays had {before}");
            }

            await db.SqlAsync($"INSERT INTO [{table}] (Id, Number) VALUES (NEWID(), 50)");
        }
    }

    [SkippableTheory]
    [InlineData("every number used", "int IDENTITY(5, 3)", "SELECT 1")]
    [InlineData("counting down", "int IDENTITY(-1, -2)", "SELECT 1")]
    [InlineData("the counter is ahead of the rows", "int IDENTITY(1, 1)", "DBCC CHECKIDENT ([{0}], RESEED, 500) WITH NO_INFOMSGS")]
    [InlineData("the counter is behind the rows", "int IDENTITY(1, 1)", "DBCC CHECKIDENT ([{0}], RESEED, 2) WITH NO_INFOMSGS")]
    [InlineData("a number wider than decimal of the program", "numeric(38, 0) IDENTITY(10000000000000000000000000000000000000, 1)", "SELECT 1")]
    public async Task TheCounterGoesOnAsAfterADelete(string name, string type, string after)
    {
        foreach (int staying in new[] { 0, 1 })
        {
            await using var db = await CleanupIntegrationDatabase.CreateAsync();
            string table = await CreateAsync(db, $"Filled {type} NOT NULL");
            string twin = await TwinAsync(db, $"Filled {type} NOT NULL");
            foreach (string one in new[] { table, twin })
            {
                await db.SqlAsync(string.Format(after, one));
            }

            AssertDone(await EmptyAsync(db, [table], staying));
            Assert.StartsWith(staying == 0 ? Truncated : Carried, await MessageAsync(db, 1), StringComparison.Ordinal);
            await db.SqlAsync($"DELETE FROM [{twin}] WHERE Number > {staying}");

            Assert.True(await NextAsync(db, twin) == await NextAsync(db, table), $"{name}, {staying} row(s) stay: the next numbers are {await LastAsync(db, twin)} after a delete and {await LastAsync(db, table)} after the cleanup");
            Assert.Equal(await NextAsync(db, twin), await NextAsync(db, table));
        }
    }

    [SkippableTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ACounterThatGaveNoNumberYetAndOneACleanupLeftBehindGoOnToo(int staying)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        const string column = "Filled int IDENTITY(5, 3) NOT NULL";
        string table = db.Extra("filled");
        string twin = db.Extra("twin");
        foreach (string one in new[] { table, twin })
        {
            await db.SqlAsync($"CREATE TABLE [{one}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, {column})");
            await db.SqlAsync($"SET IDENTITY_INSERT [{one}] ON; INSERT INTO [{one}] (Id, Number, Filled) VALUES (NEWID(), 1, 1), (NEWID(), 2, 2), (NEWID(), 3, 3); SET IDENTITY_INSERT [{one}] OFF;");
        }

        AssertDone(await EmptyAsync(db, [table], staying));
        Assert.StartsWith(staying == 0 ? Truncated : Carried, await MessageAsync(db, 1), StringComparison.Ordinal);
        await db.SqlAsync($"DELETE FROM [{twin}] WHERE Number > {staying}");
        Assert.Equal(await IdentityAsync(db, twin), await IdentityAsync(db, table));
        foreach (string one in new[] { table, twin })
        {
            await db.SqlAsync($"INSERT INTO [{one}] (Id, Number) VALUES (NEWID(), 4), (NEWID(), 5)");
            await db.SqlAsync($"DELETE FROM [{one}] WHERE Number = 1");
        }

        AssertDone(await EmptyAsync(db, [table], 0));
        await db.SqlAsync($"DELETE FROM [{twin}]");
        foreach (string one in new[] { table, twin })
        {
            await db.SqlAsync($"SET IDENTITY_INSERT [{one}] ON; INSERT INTO [{one}] (Id, Number, Filled) VALUES (NEWID(), 1, 1), (NEWID(), 2, 2), (NEWID(), 3, 3); SET IDENTITY_INSERT [{one}] OFF;");
        }

        AssertDone(await EmptyAsync(db, [table], staying));
        await db.SqlAsync($"DELETE FROM [{twin}] WHERE Number > {staying}");

        Assert.Equal(await NextAsync(db, twin), await NextAsync(db, table));
    }

    [SkippableTheory]
    [InlineData("data", nameof(ICleanupDataRepository.PutRowsBackAsync))]
    [InlineData("journal", nameof(ICleanupJournalRepository.MarkStepAsync))]
    public async Task ACrashInTheMiddleOfACarryLeavesTheRowsAndTheCounter(string repository, string call)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string table = await CreateAsync(db, "Filled int IDENTITY(5, 3) NOT NULL");
        string before = await StateAsync(db, table);
        var breaking = repository == "data"
            ? db.Executor(data: CleanupBreakingCall<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), call, 1))
            : db.Executor(journal: CleanupBreakingCall<ICleanupJournalRepository>.Over(db.Journal, call, 1));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await EmptyAsync(db, [table], 1, breaking));

        Assert.Equal(before, await StateAsync(db, table));
        AssertDone(await EmptyAsync(db, [table], 1));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}]"));
        Assert.Equal("17", await NextAsync(db, table));
    }

    [SkippableTheory]
    [InlineData("the put back rows are refused", 1)]
    [InlineData("the counter is at the end of its type", 0)]
    public async Task ARefusalLeavesTheRowsAndTheCounterAndTheNextTableIsNotDisturbed(string why, int staying)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string table = await CreateAsync(db, staying == 0 ? "Filled tinyint IDENTITY(252, 1) NOT NULL" : "Filled int IDENTITY(5, 3) NOT NULL");
        string next = await TwinAsync(db, "Filled int IDENTITY(5, 3) NOT NULL");
        if (staying == 1)
        {
            await db.SqlAsync($"ALTER TABLE [{table}] WITH NOCHECK ADD CHECK (Number > 1)");
        }

        string before = await StateAsync(db, table);
        string? atTheFirstBatch = null;
        var data = CleanupWatchedCalls<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), (name, _) =>
        {
            if (name == nameof(ICleanupDataRepository.DeleteGoingRowsAsync))
            {
                atTheFirstBatch ??= StateAsync(db, table).GetAwaiter().GetResult();
            }
        });

        var result = await EmptyAsync(db, [table, next], staying, db.Executor(data: data));

        AssertDone(result);
        Assert.Equal(before, atTheFirstBatch);
        Assert.StartsWith(Batched, await MessageAsync(db, 1), StringComparison.Ordinal);
        Assert.StartsWith(staying == 0 ? Truncated : Carried, await MessageAsync(db, 2), StringComparison.Ordinal);
        string prefix = $"{table}: the rows are deleted in batches, because the server refused the faster way and nothing was changed by it: ";
        var refusal = Assert.Single(result.Notes, note => note.StartsWith(prefix, StringComparison.Ordinal));
        Assert.True(refusal.Length > prefix.Length + 5, refusal);
        Assert.True(await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_run_log WHERE Line LIKE '%refused by server:%'") > 0);
        Assert.Equal(staying, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}]"));
        Assert.True(staying == 1 || await IdentityAsync(db, table) == "255", why);
    }

    private static async Task<string> CreateAsync(CleanupIntegrationDatabase db, string column)
    {
        return await CreateAsync(db, db.Extra("filled"), column);
    }

    private static async Task<string> TwinAsync(CleanupIntegrationDatabase db, string column)
    {
        return await CreateAsync(db, db.Extra("twin"), column);
    }

    private static async Task<string> CreateAsync(CleanupIntegrationDatabase db, string table, string column)
    {
        await db.SqlAsync($"CREATE TABLE [{table}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, {column})");
        await db.SqlAsync($"INSERT INTO [{table}] (Id, Number) SELECT NEWID(), n FROM (VALUES (1), (2), (3), (4)) v(n) ORDER BY n");
        return table;
    }

    private static async Task<CleanupRunResult> EmptyAsync(CleanupIntegrationDatabase db, string[] tables, int staying, ICleanupExecutor? executor = null)
    {
        var kept = new Dictionary<string, IReadOnlyList<string>>();
        foreach (string table in tables.Where(_ => staying == 1))
        {
            kept[table] = [((Guid)(await db.ScalarAsync($"SELECT Id FROM [{table}] WHERE Number = 1"))!).ToString()];
        }

        return await db.ExecuteAsync(await db.PlanAsync(tables.Select((table, index) => db.Step(index + 1, table)).ToArray()), db.Profile(kept), executor: executor);
    }

    private static async Task<string> FirstRowAsync(CleanupIntegrationDatabase db, string table, string column)
    {
        return (string)(await db.ScalarAsync($"SELECT CONVERT(varchar(60), {column}, 1) FROM [{table}] WHERE Number = 1"))!;
    }

    private static async Task<string> NextAsync(CleanupIntegrationDatabase db, string table)
    {
        await db.SqlAsync($"INSERT INTO [{table}] (Id, Number) VALUES (NEWID(), 100 + (SELECT COUNT(*) FROM [{table}]))");
        return await LastAsync(db, table);
    }

    private static async Task<string> LastAsync(CleanupIntegrationDatabase db, string table)
    {
        return (string)(await db.ScalarAsync($"SELECT TOP (1) CONVERT(varchar(60), Filled) FROM [{table}] ORDER BY Number DESC"))!;
    }

    private static async Task<string> IdentityAsync(CleanupIntegrationDatabase db, string table)
    {
        return (string)(await db.ScalarAsync($"SELECT CONVERT(varchar(60), IDENT_CURRENT('{table}'))"))!;
    }

    private static async Task<string> StateAsync(CleanupIntegrationDatabase db, string table)
    {
        return (string)(await db.ScalarAsync($"SELECT CONCAT(COUNT(*), ' row(s), ', CHECKSUM_AGG(CHECKSUM(Id, Number, Filled)), ', last number ', IDENT_CURRENT('{table}')) FROM [{table}]"))!;
    }

    private static async Task<string> MessageAsync(CleanupIntegrationDatabase db, int step)
    {
        return (string)(await db.ScalarAsync($"SELECT ISNULL(Message, '') FROM _ch_cleanup_step s JOIN _ch_cleanup_run r ON r.Id = s.RunId WHERE StepNumber = {step} ORDER BY r.StartedOn DESC"))!;
    }

    private static void AssertDone(CleanupRunResult result)
    {
        Assert.True(result.Status == "done", $"{result.Status}: {string.Join("; ", result.Steps.Select(step => step.Message).Concat(result.Notes))}");
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Name + ": " + invariant.Observed));
    }
}
