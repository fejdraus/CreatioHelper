using System.Text.RegularExpressions;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupStaySearchTests
{
    private const int WideRows = 5000;

    [SkippableFact]
    public async Task FewStayingParentsDoNotMakeThePreparationReadTheWholeChildTable()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string wide = db.Extra("wide");
        await db.SeedParentsAsync(WideRows);
        await db.SqlAsync($"""
            CREATE TABLE [{wide}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ParentId uniqueidentifier NULL REFERENCES [{db.Parent}](Id), Filler char(7000) NOT NULL DEFAULT '');
            INSERT INTO [{wide}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}] WHERE Number > 1000;
            INSERT INTO [{wide}] (Id, Number) VALUES (NEWID(), 1);
            CREATE INDEX [{db.Index}] ON [{wide}] (ParentId) INCLUDE (Filler);
            """);
        Assert.True(await db.NumberAsync($"SELECT used_page_count FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID('{wide}') AND index_id = 2") > WideRows);
        var read = new List<string>();
        db.Session.Connection.InfoMessage += (_, message) => read.AddRange(message.Message.Split('\n'));
        await db.SqlAsync("SET STATISTICS IO ON;");

        var result = await ResolveAsync(db,
        [
            db.Step(1, wide, CleanupAction.DeleteLinkedRows),
            db.Step(2, db.Parent) with { RowFilter = new CleanupRowFilter(KeepNewest: 10), HasCreatedOnColumn = true }
        ]);

        await db.SqlAsync("SET STATISTICS IO OFF;");
        Assert.True(result.Tables[wide].StayingRows is >= 9 and <= 11, $"{result.Tables[wide].StayingRows} row(s) stay");
        long pages = read.Where(line => line.Contains($"'{wide}'", StringComparison.Ordinal) || line.Contains($"\"{wide}\"", StringComparison.Ordinal))
            .Sum(line =>
            {
                var count = Regex.Match(line, @"(?:logical reads\s+|логических операций чтения:\s*)(\d+)");
                Assert.True(count.Success, line);
                return long.Parse(count.Groups[1].Value);
            });
        Assert.True(pages is > 0 and < WideRows / 10, $"{pages} page(s) of the child table were read, one row a page, and it holds {WideRows} row(s)");
    }

    public static IEnumerable<object[]> Worlds()
    {
        return from link in new[] { "ready", "both ready", "disabled key", "untrusted key", "no key", "no index", "filtered index", "disabled index", "second in the index" }
               from topStays in new[] { true, false }
               from filter in new[] { "none", "date", "date without data", "newest", "newest without data" }
               where link is "ready" or "both ready" || filter == "newest"
               select new object[] { link, topStays, filter };
    }

    [SkippableTheory]
    [MemberData(nameof(Worlds))]
    public async Task TheSameRowsStayFromWhicheverSideTheyAreSearched(string link, bool topStays, string filter)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "SysItLink");
        string top = db.Extra("top");
        string other = db.Extra("other");
        string loop = db.Extra("loop");
        string grandchild = db.Extra("grandchild");
        string twins = db.Extra("twins");
        string key = db.Extra("key");
        string index = link switch
        {
            "no index" => string.Empty,
            "filtered index" => $"CREATE INDEX [{db.Index}] ON [{db.Child}] (TopId) WHERE TopId IS NOT NULL;",
            "second in the index" => $"CREATE INDEX [{db.Index}] ON [{db.Child}] (Number, TopId);",
            _ => $"CREATE INDEX [{db.Index}] ON [{db.Child}] (TopId);"
        };
        string after = link switch
        {
            "both ready" => $"CREATE INDEX [IX_other] ON [{db.Child}] (OtherId);",
            "disabled key" => $"ALTER TABLE [{db.Child}] NOCHECK CONSTRAINT [{key}]; UPDATE [{db.Child}] SET TopId = NEWID() WHERE Number % 50 = 1;",
            "untrusted key" => $"ALTER TABLE [{db.Child}] NOCHECK CONSTRAINT [{key}]; UPDATE [{db.Child}] SET TopId = NEWID() WHERE Number % 50 = 1; ALTER TABLE [{db.Child}] WITH NOCHECK CHECK CONSTRAINT [{key}];",
            "no key" => $"ALTER TABLE [{db.Child}] DROP CONSTRAINT [{key}]; UPDATE [{db.Child}] SET TopId = NEWID() WHERE Number % 50 = 1;",
            "disabled index" => $"ALTER INDEX [{db.Index}] ON [{db.Child}] DISABLE;",
            _ => string.Empty
        };
        await db.SqlAsync($"""
            CREATE TABLE [{top}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, CreatedOn datetime2 NULL);
            CREATE TABLE [{other}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, CreatedOn datetime2 NULL);
            CREATE TABLE [{loop}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ChildId uniqueidentifier NULL REFERENCES [{db.Child}](Id));
            CREATE TABLE [{grandchild}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ChildId uniqueidentifier NULL REFERENCES [{db.Child}](Id));
            CREATE TABLE [{twins}] (Id uniqueidentifier NOT NULL, Number int NOT NULL, TopId uniqueidentifier NULL REFERENCES [{top}](Id));
            ALTER TABLE [{db.Child}] ADD TopId uniqueidentifier NULL CONSTRAINT [{key}] REFERENCES [{top}](Id), OtherId uniqueidentifier NULL REFERENCES [{other}](Id),
                UpperId uniqueidentifier NULL REFERENCES [{db.Child}](Id), LoopId uniqueidentifier NULL REFERENCES [{loop}](Id);
            ALTER TABLE [{db.Parent}] ADD TopId uniqueidentifier NULL REFERENCES [{top}](Id);
            """);
        await db.SqlAsync($"""
            SELECT TOP (600) CONVERT(int, ROW_NUMBER() OVER (ORDER BY (SELECT 1))) AS n INTO #n FROM sys.all_columns;
            DELETE FROM [{db.Parent}];
            INSERT INTO [{top}] SELECT NEWID(), n, DATEADD(day, n, '20200101') FROM #n WHERE n <= 40;
            INSERT INTO [{other}] SELECT NEWID(), n, DATEADD(day, n, '20200101') FROM #n WHERE n <= 30;
            INSERT INTO [{db.Child}] (Id, Number, CreatedOn, TopId, OtherId)
            SELECT NEWID(), n, IIF(n % 97 = 0, NULL, DATEADD(day, n, '20200101')), (SELECT Id FROM [{top}] WHERE Number = n % 47), (SELECT Id FROM [{other}] WHERE Number = IIF(n % 3 = 0, n % 31, 0)) FROM #n;
            INSERT INTO [{loop}] SELECT NEWID(), n, (SELECT Id FROM [{db.Child}] WHERE Number = IIF(n % 7 = 0, 0, n * 2)) FROM #n WHERE n <= 250;
            UPDATE [{db.Child}] SET UpperId = (SELECT u.Id FROM [{db.Child}] u WHERE u.Number = [{db.Child}].Number - 90) WHERE Number % 5 = 0;
            UPDATE [{db.Child}] SET LoopId = (SELECT l.Id FROM [{loop}] l WHERE l.Number = [{db.Child}].Number - 100) WHERE Number % 4 = 0;
            INSERT INTO [{grandchild}] SELECT NEWID(), n, (SELECT Id FROM [{db.Child}] WHERE Number = n - 10) FROM #n;
            INSERT INTO [{twins}] SELECT NEWID(), n, (SELECT Id FROM [{top}] WHERE Number = n % 45) FROM #n WHERE n <= 200;
            INSERT INTO [{twins}] SELECT Id, 1000 + Number, IIF(Number % 2 = 0, NULL, TopId) FROM [{twins}] WHERE Number <= 100;
            INSERT INTO [{db.Parent}] (Id, Number, TopId) SELECT NEWID(), n, (SELECT Id FROM [{top}] WHERE Number = n % 45) FROM #n WHERE n <= 200;
            CREATE INDEX IX_loop ON [{loop}] (ChildId);
            CREATE INDEX IX_grandchild ON [{grandchild}] (ChildId);
            CREATE INDEX IX_twins ON [{twins}] (TopId);
            CREATE INDEX IX_system ON [{db.Parent}] (TopId);
            {index}
            """);
        var introspection = await db.IntrospectionAsync();
        if (after.Length > 0)
        {
            await db.SqlAsync(after);
        }

        async Task<IReadOnlyList<string>> IdsAsync(string table, string numbers)
        {
            return ((string)(await db.ScalarAsync($"SELECT STRING_AGG(CONVERT(varchar(36), Id), ',') FROM [{table}] WHERE Number IN ({numbers})"))!).Split(',');
        }

        var kept = new Dictionary<string, IReadOnlyList<string>> { [db.Child] = await IdsAsync(db.Child, "5, 6, 50, 60, 151") };
        var dropped = new Dictionary<string, IReadOnlyList<string>> { [db.Child] = await IdsAsync(db.Child, "6, 60, 151") };
        if (topStays)
        {
            kept[top] = await IdsAsync(top, "1, 2");
            dropped[top] = await IdsAsync(top, "2");
        }

        var held = filter switch
        {
            "date" => new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2021, 6, 1)),
            "date without data" => new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2021, 6, 1), DropData: true),
            "newest" => new CleanupRowFilter(KeepNewest: 20),
            "newest without data" => new CleanupRowFilter(KeepNewest: 20, DropData: true),
            _ => null
        };
        var root = db.Step(8, top);
        CleanupPlanStep Link(int order, string table, string column, string parent)
        {
            var step = db.Step(order, table, CleanupAction.DeleteLinkedRows) with { Column = column, ParentTable = parent };
            return table == db.Child ? step with { RowFilter = held, HasCreatedOnColumn = true } : step;
        }

        CleanupPlanStep[] steps =
        [
            Link(1, grandchild, "ChildId", db.Child),
            Link(2, db.Child, "TopId", top),
            Link(3, db.Child, "OtherId", other),
            Link(4, db.Child, "UpperId", db.Child),
            Link(5, db.Child, "LoopId", loop),
            Link(6, loop, "ChildId", db.Child),
            Link(7, db.Parent, "TopId", top),
            topStays ? root with { RowFilter = new CleanupRowFilter(KeepNewest: 12), HasCreatedOnColumn = true } : root,
            db.Step(9, other) with { RowFilter = new CleanupRowFilter(KeepNewest: 4, DropData: true), HasCreatedOnColumn = true },
            Link(10, twins, "TopId", top)
        ];

        var expected = await StaysAsync(db, steps, db.Profile(kept, dropped), false, introspection);
        var actual = await StaysAsync(db, steps, db.Profile(kept, dropped), true, introspection);

        Assert.Equal(expected.Sets, actual.Sets);
        Assert.Empty(expected.SearchedFrom);
        Assert.Equal(link switch { "ready" => "TopId", "both ready" => topStays ? "OtherId" : "TopId", _ => null }, actual.SearchedFrom.GetValueOrDefault(db.Child));
        Assert.Equal("ChildId", actual.SearchedFrom.GetValueOrDefault(loop));
        Assert.Equal("ChildId", actual.SearchedFrom.GetValueOrDefault(grandchild));
        Assert.Equal("TopId", actual.SearchedFrom.GetValueOrDefault(db.Parent));
        Assert.DoesNotContain(twins, actual.SearchedFrom.Keys);
    }

    [SkippableFact]
    public async Task ATableThatLosesNothingKeepsEveryRowWithoutAList()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"""
            CREATE INDEX [{db.Index}] ON [{db.Child}] (ParentId);
            INSERT INTO [{db.Child}] (Id, Number, ParentId) SELECT NEWID(), Number, Id FROM [{db.Parent}] WHERE Number > 1;
            INSERT INTO [{db.Child}] (Id, Number) VALUES (NEWID(), 9);
            """);

        var result = await ResolveAsync(db,
            [db.Step(1, db.Child, CleanupAction.DeleteLinkedRows), db.Step(2, db.Parent) with { RowFilter = new CleanupRowFilter(KeepNewest: 2), HasCreatedOnColumn = true }]);

        Assert.Equal(CleanupStayKind.EverythingStays, result.Tables[db.Child].Kind);
        Assert.DoesNotContain(result.Notes, note => note.Contains("were searched", StringComparison.Ordinal));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM sys.tables WHERE name = '_ch_stay_{db.Child}'"));
    }

    [SkippableFact]
    public async Task AccountsOfTypesThatStayAreNotSearchedFromTheirParent()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "SysAdminUnit");
        string owner = db.Extra("owner");
        await db.SqlAsync($"""
            CREATE TABLE [{owner}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL);
            INSERT INTO [{owner}] (Id, Number) VALUES (NEWID(), 1);
            ALTER TABLE [SysAdminUnit] ADD SysAdminUnitTypeValue int NULL, OwnerId uniqueidentifier NULL REFERENCES [{owner}](Id);
            """);
        await db.SqlAsync($"UPDATE [SysAdminUnit] SET SysAdminUnitTypeValue = Number + 1, OwnerId = (SELECT Id FROM [{owner}]); CREATE INDEX IX_owner ON [SysAdminUnit] (OwnerId);");

        var found = await StaysAsync(db, [db.Step(1, db.Parent, CleanupAction.DeleteLinkedRows) with { Column = "OwnerId", ParentTable = owner }, db.Step(2, owner)], db.Profile(), true);

        Assert.Empty(found.SearchedFrom);
        Assert.Equal(2, await db.NumberAsync("SELECT COUNT(*) FROM [_ch_stay_SysAdminUnit]"));
    }

    private static async Task<(string Sets, Dictionary<string, string> SearchedFrom)> StaysAsync(CleanupIntegrationDatabase db, CleanupPlanStep[] steps, CleanupProfile profile, bool fromParents, SchemaIntrospectionResult? introspection = null)
    {
        var searched = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sets = CleanupWatchedCalls<ICleanupWorkingSetRepository>.Over(db.Sets, (call, args) =>
        {
            if (call != nameof(ICleanupWorkingSetRepository.FillStaySetAsync))
            {
                return;
            }

            if (!fromParents)
            {
                args[2] = null;
            }
            else if (args[2] is CleanupStayLink link)
            {
                searched[((CleanupStayRules)args[1]!).Table] = link.Column;
            }
        });
        var result = await ResolveAsync(db, steps, profile, sets, introspection);
        Assert.Null(result.Refusal);
        var found = new List<string>();
        foreach (var stay in result.Tables.Values.OrderBy(stay => stay.Table, StringComparer.Ordinal))
        {
            string listed = stay.Kind == CleanupStayKind.BySet
                ? (string)(await db.ScalarAsync($"SELECT STRING_AGG(CONVERT(varchar(max), CONCAT(t.Number, IIF(s.DropsData = 1, '-', ''))), ',') WITHIN GROUP (ORDER BY t.Number) FROM [_ch_stay_{stay.Table}] s JOIN [{stay.Table}] t ON t.Id = s.Id"))!
                : string.Empty;
            found.Add($"{stay.Table} {stay.Kind} {stay.StayingRows}: {listed}");
        }

        return (string.Join(Environment.NewLine, found), searched);
    }

    private static async Task<CleanupSurvivorsResult> ResolveAsync(CleanupIntegrationDatabase db, CleanupPlanStep[] steps, CleanupProfile? profile = null, ICleanupWorkingSetRepository? sets = null, SchemaIntrospectionResult? introspection = null)
    {
        profile ??= db.Profile();
        var plan = await db.PlanAsync(steps);
        var run = Guid.NewGuid();
        await db.Journal.InsertRunAsync(db.Session, run, plan, profile, false, db.Token);
        return await new CleanupSurvivors(db.Journal, db.Schema, sets ?? db.Sets, new CleanupSyntheticDataRepository { OwnCompany = db.OwnCompany })
            .ResolveAsync(db.Session, run, plan, profile, introspection ?? await db.IntrospectionAsync(), false, db.Token);
    }
}
