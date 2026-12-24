using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupRowCountTests
{
    [SkippableFact]
    public async Task RowsAreCountedByTheNarrowestIndexAndNotByTheWholeTable()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string wide = db.Extra("wide");
        await db.SqlAsync($"""
            CREATE TABLE [{wide}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, Filler char(7000) NOT NULL DEFAULT '');
            INSERT INTO [{wide}] (Id, Number) SELECT TOP (3000) NEWID(), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            CREATE INDEX [{db.Index}] ON [{wide}] (Number);
            """);
        var stay = await db.ListStayingRowsAsync(wide, "Number <= 10");
        const string reads = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        long before = await db.NumberAsync(reads);

        var rows = await db.Data.CountTableRowsAsync(db.Session, null, stay, db.Token);

        long pages = await db.NumberAsync(reads) - before;
        Assert.Equal(new CleanupTableRows(3000, 2990), rows);
        Assert.True(pages is > 0 and < 3000, $"{pages} page(s) were read, one row a page, and the table holds 3000 row(s)");
    }

    public static TheoryData<string, string, string> TablesToCount => new()
    {
        { "primary key", "Id uniqueidentifier NOT NULL PRIMARY KEY", "" },
        { "heap with a unique index", "Id uniqueidentifier NOT NULL", "CREATE UNIQUE INDEX IX_id ON [{0}] (Id);" },
        { "unique index and one null", "Id uniqueidentifier NULL", "INSERT INTO [{0}] (Id, Number) VALUES (NULL, 901); CREATE UNIQUE INDEX IX_id ON [{0}] (Id);" },
        { "heap without an index", "Id uniqueidentifier NULL", "INSERT INTO [{0}] (Id, Number) SELECT Id, Number + 500 FROM [{0}] WHERE Number % 3 = 0; INSERT INTO [{0}] (Id, Number) VALUES (NULL, 901), (NULL, 902);" },
        { "repeated ids under an index", "Id uniqueidentifier NULL", "INSERT INTO [{0}] (Id, Number) SELECT Id, Number + 500 FROM [{0}] WHERE Number % 3 = 0; CREATE CLUSTERED INDEX IX_id ON [{0}] (Id);" },
        { "unique only with a second column", "Id uniqueidentifier NULL", "INSERT INTO [{0}] (Id, Number) SELECT Id, Number + 500 FROM [{0}] WHERE Number % 3 = 0; CREATE UNIQUE INDEX IX_id ON [{0}] (Id, Number);" },
        { "unique only under a filter", "Id uniqueidentifier NULL", "INSERT INTO [{0}] (Id, Number) SELECT Id, Number + 500 FROM [{0}] WHERE Number % 3 = 0; INSERT INTO [{0}] (Id, Number) VALUES (NULL, 901), (NULL, 902); CREATE UNIQUE INDEX IX_id ON [{0}] (Id) WHERE Number < 500;" },
        { "unique index switched off", "Id uniqueidentifier NULL", "CREATE UNIQUE INDEX IX_id ON [{0}] (Id); ALTER INDEX IX_id ON [{0}] DISABLE; INSERT INTO [{0}] (Id, Number) SELECT Id, Number + 500 FROM [{0}] WHERE Number % 3 = 0;" },
        { "narrow indexes that miss rows", "Id uniqueidentifier NOT NULL PRIMARY KEY", "CREATE INDEX IX_part ON [{0}] (Small) WHERE Small = 1; CREATE INDEX IX_off ON [{0}] (Small); ALTER INDEX IX_off ON [{0}] DISABLE; CREATE INDEX IX_not_real ON [{0}] (Small) WITH STATISTICS_ONLY = -1;" }
    };

    [SkippableTheory]
    [MemberData(nameof(TablesToCount))]
    public async Task TheNumberOfRowsIsExactWhateverTheTableLooksLike(string name, string id, string shape)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string table = db.Extra("counted");
        await db.SqlAsync($"""
            CREATE TABLE [{table}] ({id}, Number int NOT NULL, Small tinyint NOT NULL DEFAULT 0, Filler char(500) NOT NULL DEFAULT '');
            INSERT INTO [{table}] (Id, Number, Small) SELECT NEWID(), n, n % 2 FROM (SELECT TOP (300) CONVERT(int, ROW_NUMBER() OVER (ORDER BY (SELECT 1))) AS n FROM sys.all_columns) numbers;
            """);
        if (shape.Length > 0)
        {
            await db.SqlAsync(string.Format(shape, table));
        }

        foreach (string staying in new[] { "1 = 0", "Number <= 20", "Number <= 280", "Number <= 300" })
        {
            await db.SqlAsync($"""
                DROP TABLE IF EXISTS [_ch_stay_{table}];
                CREATE TABLE [_ch_stay_{table}] (Id uniqueidentifier NOT NULL PRIMARY KEY, DropsData bit NOT NULL);
                INSERT INTO [_ch_stay_{table}] SELECT DISTINCT Id, 0 FROM [{table}] WHERE Id IS NOT NULL AND {staying};
                INSERT INTO [_ch_stay_{table}] VALUES (NEWID(), 0);
                """);
            long standing = await db.NumberAsync($"SELECT COUNT(*) FROM [{table}] t WITH (INDEX(0))");
            long going = await db.NumberAsync($"SELECT COUNT(*) FROM [{table}] t WITH (INDEX(0)) WHERE t.Id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM [_ch_stay_{table}] s WHERE s.Id = t.Id)");

            var rows = await db.Data.CountTableRowsAsync(db.Session, null, new CleanupTableStay(table, CleanupStayKind.BySet), db.Token);

            Assert.True(new CleanupTableRows(standing, going) == rows, $"{name}, staying {staying}: {standing} and {going} expected, {rows}");
        }

        await db.SqlAsync($"DELETE FROM [{table}]");
        Assert.Equal(new CleanupTableRows(0, 0), await db.Data.CountTableRowsAsync(db.Session, null, new CleanupTableStay(table, CleanupStayKind.BySet), db.Token));
    }
    [SkippableTheory]
    [InlineData("clustered by Id", "Id uniqueidentifier NOT NULL PRIMARY KEY", "NEWID()", 0)]
    [InlineData("a heap", "Id uniqueidentifier NOT NULL PRIMARY KEY NONCLUSTERED", "NEWID()", 0)]
    [InlineData("rows without an Id", "Id uniqueidentifier NULL INDEX IX CLUSTERED", "IIF(n % 8 = 1, NULL, NEWID())", 1)]
    public async Task RowsATriggerWritesAreNotCountedAsDeleted(string shape, string column, string value, int withoutId)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        db.BatchSize = 100;
        string table = db.Extra("plain");
        await db.SqlAsync($"CREATE TABLE [{table}] ({column}, Number int NOT NULL, Goes int NOT NULL)");
        await db.SqlAsync($"INSERT INTO [{table}] (Id, Number, Goes) SELECT {value}, n, IIF(n % 4 = 1, 1, 0) FROM (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_columns) numbers");
        await AddTriggerAsync(db, table, "DELETE");
        Assert.Equal(withoutId * 125, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}] WHERE Id IS NULL"));

        var result = await db.ExecuteAsync(await db.PlanAsync(withoutId == 1
            ? db.Step(1, table)
            : db.Step(1, table) with { FilterColumn = "Goes", FilterValue = "1" }));

        int gone = withoutId == 1 ? 1000 : 250;
        Assert.Equal("done", result.Status);
        Assert.Equal(1000 - gone, await db.NumberAsync($"SELECT COUNT(*) FROM [{table}]"));
        Assert.True(result.RowsAffected == gone, $"{shape}: {result.RowsAffected} row(s) reported, {gone} are gone");
        Assert.Equal(gone, await db.NumberAsync("SELECT AffectedRows FROM _ch_cleanup_step WHERE StepNumber = 1"));
        Assert.Equal(gone, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Audit}]"));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RowsATriggerWritesAreNotCountedWhileLoopsGo(bool isProtected)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string chain = db.Extra("chain");
        await db.SqlAsync($"CREATE TABLE [{chain}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, UpperId uniqueidentifier NULL)");
        await db.SqlAsync($"INSERT INTO [{chain}] (Id, Number) SELECT NEWID(), n FROM (VALUES (1), (2), (3), (4), (5), (6)) v(n); UPDATE [{chain}] SET UpperId = Id; ALTER TABLE [{chain}] ALTER COLUMN UpperId uniqueidentifier NOT NULL;");
        await db.SqlAsync($"ALTER TABLE [{chain}] WITH CHECK ADD FOREIGN KEY (UpperId) REFERENCES [{chain}](Id)");
        await AddTriggerAsync(db, chain, "DELETE");
        if (isProtected)
        {
            await db.SqlAsync($"CREATE TRIGGER [{db.Extra("guard")}] ON [{chain}] AFTER UPDATE AS BEGIN IF UPDATE(UpperId) BEGIN ROLLBACK; THROW 51000, 'UpperId is protected', 1; END END");
            db.GuidColumns = [new CleanupGuidColumnInfo(chain, "UpperId", false, chain, GuidColumnResolution.ForeignKey)];
        }

        var result = await db.ExecuteAsync(await db.PlanAsync(db.Step(1, chain) with { SelfReferenceColumn = "UpperId" }));

        Assert.Equal("done", result.Status);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{chain}]"));
        Assert.Equal(6, result.RowsAffected);
        Assert.Equal(6, await db.NumberAsync("SELECT AffectedRows FROM _ch_cleanup_step WHERE StepNumber = 1"));
    }

    [SkippableFact]
    public async Task RowsATriggerWritesAreNotCountedWhenRowsGoWithTheRecordTheyPointAt()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(nullable: false);
        await db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, Flag, ParentId) SELECT NEWID(), p.Number, f.Flag, p.Id FROM [{db.Parent}] p CROSS JOIN (VALUES (0), (1)) f(Flag)");
        await AddTriggerAsync(db, db.Child, "DELETE");

        var result = await db.ExecuteAsync(
            await db.PlanAsync(
                db.Step(1, db.Child) with { FilterColumn = "Flag", FilterValue = "1" },
                db.Step(2, db.Child, CleanupAction.DeleteLinkedRows),
                db.Step(3, db.Parent)),
            nullable: false);

        Assert.Equal("done", result.Status);
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Observed));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}]"));
        Assert.Equal(6, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Audit}]"));
        Assert.Equal(6, result.Steps.Single(step => step.StepNumber == 1).AffectedRows);
        Assert.Equal(9, result.RowsAffected);
    }

    [SkippableTheory]
    [InlineData(CleanupAction.SetNull)]
    [InlineData(CleanupAction.ClearOrphanReference)]
    public async Task RowsATriggerWritesAreNotCountedAsChangedLinks(CleanupAction action)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"ALTER TABLE [{db.Child}] NOCHECK CONSTRAINT ALL");
        await db.SqlAsync($"INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), Number, {(action == CleanupAction.SetNull ? "Id" : "NEWID()")} FROM [{db.Parent}]");
        await AddTriggerAsync(db, db.Child, "UPDATE");
        var link = db.Step(1, db.Child, action) with { Column = "ParentId", ParentTable = db.Parent };

        var result = await db.ExecuteAsync(await db.PlanAsync(action == CleanupAction.SetNull ? [link, db.Step(2, db.Parent)] : [link]));

        Assert.Equal("done", result.Status);
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Child}] WHERE ParentId IS NOT NULL"));
        Assert.Equal(3, result.Steps.Single(step => step.StepNumber == 1).AffectedRows);
        Assert.Equal(3, await db.NumberAsync("SELECT AffectedRows FROM _ch_cleanup_step WHERE StepNumber = 1"));
    }

    [SkippableFact]
    public async Task RowsATriggerWritesAreNotCountedAsUnusedFiles()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        await AddTriggerAsync(db, db.Child, "DELETE");

        Assert.Equal(7, await db.Data.DeleteBatchMatchingFilterAsync(db.Session, db.Child, "WHERE t.Number > 0", 100, db.Token));
    }

    private static async Task AddTriggerAsync(CleanupIntegrationDatabase db, string table, string change)
    {
        await db.SqlAsync($"CREATE TRIGGER [{db.Trigger}] ON [{table}] AFTER {change} AS INSERT INTO [{db.Audit}] (Changed) SELECT 1 FROM deleted");
    }
}
