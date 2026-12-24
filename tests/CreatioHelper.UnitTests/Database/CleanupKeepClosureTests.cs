using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupKeepClosureTests
{
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TheKeptDataIsWhatTheLinksLeadToAndTablesAtTheEndOfTheWalkAreWrittenOnce(bool byDate, bool emptyIds)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        string loop = db.Extra("loop");
        string leaf = db.Extra("leaf");
        string twins = db.Extra("twins");
        string lonely = db.Extra("lonely");
        await db.SqlAsync($"""
            CREATE TABLE [{loop}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, ChildId uniqueidentifier NULL REFERENCES [{db.Child}](Id));
            ALTER TABLE [{db.Child}] ADD SecondId uniqueidentifier NULL REFERENCES [{db.Parent}](Id), UpperId uniqueidentifier NULL REFERENCES [{db.Child}](Id), LoopId uniqueidentifier NULL REFERENCES [{loop}](Id);
            CREATE TABLE [{leaf}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, CreatedOn datetime2 NULL, ChildId uniqueidentifier NULL REFERENCES [{db.Child}](Id), ParentId uniqueidentifier NULL REFERENCES [{db.Parent}](Id), LoopId uniqueidentifier NULL REFERENCES [{loop}](Id), Kind int NULL);
            CREATE TABLE [{twins}] (Id uniqueidentifier NULL, Number int NOT NULL, ChildId uniqueidentifier NULL REFERENCES [{db.Child}](Id));
            CREATE TABLE [{lonely}] (Id uniqueidentifier NOT NULL PRIMARY KEY, Number int NOT NULL, CreatedOn datetime2 NULL);
            """);
        await db.SqlAsync($"""
            SELECT TOP (400) CONVERT(int, ROW_NUMBER() OVER (ORDER BY (SELECT 1))) AS n INTO #n FROM sys.all_columns;
            DELETE FROM [{db.Parent}];
            INSERT INTO [{db.Parent}] (Id, Number, CreatedOn) SELECT NEWID(), n, DATEADD(day, n, '20200101') FROM #n WHERE n <= 60;
            INSERT INTO [{db.Child}] (Id, Number, ParentId, SecondId) SELECT NEWID(), n, (SELECT Id FROM [{db.Parent}] WHERE Number = n % 70), (SELECT Id FROM [{db.Parent}] WHERE Number = n % 91) FROM #n;
            INSERT INTO [{loop}] SELECT NEWID(), n, (SELECT Id FROM [{db.Child}] WHERE Number = n * 3) FROM #n WHERE n <= 130;
            UPDATE [{db.Child}] SET UpperId = (SELECT u.Id FROM [{db.Child}] u WHERE u.Number = [{db.Child}].Number / 2) WHERE Number % 9 = 0;
            UPDATE [{db.Child}] SET LoopId = (SELECT l.Id FROM [{loop}] l WHERE l.Number = [{db.Child}].Number / 5) WHERE Number % 11 = 0;
            INSERT INTO [{leaf}] SELECT NEWID(), n, DATEADD(day, n, '20200101'), (SELECT Id FROM [{db.Child}] WHERE Number = n + 7), (SELECT Id FROM [{db.Parent}] WHERE Number = n % 83), (SELECT Id FROM [{loop}] WHERE Number = n - 200), n % 4 FROM #n;
            INSERT INTO [{twins}] SELECT NEWID(), n, (SELECT Id FROM [{db.Child}] WHERE Number = n) FROM #n;
            INSERT INTO [{twins}] SELECT Id, 1000 + Number, ChildId FROM [{twins}] WHERE Number % 2 = 0;
            INSERT INTO [{lonely}] SELECT NEWID(), n, DATEADD(day, n, '20200101') FROM #n WHERE n <= 30;
            """);
        if (emptyIds)
        {
            await db.SqlAsync($"INSERT INTO [{twins}] SELECT NULL, 2000 + Number, ChildId FROM [{twins}] WHERE Number < 200;");
        }

        var top = byDate ? new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2020, 2, 25)) : new CleanupRowFilter(KeepNewest: 6);
        var few = new CleanupRowFilter(KeepNewest: 5);
        CleanupPlanStep Link(int order, string table, string column, string parent)
        {
            return db.Step(order, table, CleanupAction.DeleteLinkedRows) with { Column = column, ParentTable = parent };
        }

        CleanupPlanStep[] steps =
        [
            Link(1, leaf, "ChildId", db.Child) with { RowFilter = few, HasCreatedOnColumn = true },
            Link(2, leaf, "ParentId", db.Parent) with { FilterColumn = "Kind", FilterValue = "2", RowFilter = few, HasCreatedOnColumn = true },
            Link(3, leaf, "LoopId", loop) with { RowFilter = few, HasCreatedOnColumn = true },
            Link(4, twins, "ChildId", db.Child),
            Link(5, loop, "ChildId", db.Child),
            Link(6, db.Child, "ParentId", db.Parent),
            Link(7, db.Child, "SecondId", db.Parent),
            Link(8, db.Child, "UpperId", db.Child),
            Link(9, db.Child, "LoopId", loop),
            db.Step(10, db.Parent) with { RowFilter = top, HasCreatedOnColumn = true },
            db.Step(11, lonely) with { RowFilter = few, HasCreatedOnColumn = true }
        ];
        async Task<HashSet<string>> IdsAsync(string query)
        {
            string ids = (string)(await db.ScalarAsync($"SELECT ISNULL(STRING_AGG(CONVERT(varchar(max), q.Id), ','), '') FROM ({query}) q"))!;
            return ids.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        var kept = new Dictionary<string, IReadOnlyList<string>>
        {
            [db.Parent] = [.. await IdsAsync($"SELECT Id FROM [{db.Parent}] WHERE Number IN (1, 2)")],
            [leaf] = [.. await IdsAsync($"SELECT Id FROM [{leaf}] WHERE Number IN (3, 9, 100)")],
            [twins] = [.. await IdsAsync($"SELECT DISTINCT Id FROM [{twins}] WHERE Number IN (4, 5)")]
        };
        var dropped = new Dictionary<string, IReadOnlyList<string>> { [db.Parent] = [.. await IdsAsync($"SELECT Id FROM [{db.Parent}] WHERE Number = 2")] };
        var expected = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [db.Parent] = await IdsAsync($"SELECT Id FROM [{db.Parent}] WHERE Number = 1 OR Number >= 55"),
            [db.Child] = [],
            [loop] = [],
            [leaf] = await IdsAsync($"SELECT Id FROM [{leaf}] WHERE Number IN (3, 9, 100) OR Number > 395"),
            [twins] = await IdsAsync($"SELECT DISTINCT Id FROM [{twins}] WHERE Number IN (4, 5)"),
            [lonely] = await IdsAsync($"SELECT Id FROM [{lonely}] WHERE Number > 25")
        };
        var links = new List<(string Table, string Parent, HashSet<string> Pairs)>();
        foreach (var step in steps.Where(step => step.Column is not null))
        {
            string filter = step.FilterColumn is null ? string.Empty : $" AND {step.FilterColumn} = {step.FilterValue}";
            links.Add((step.Table, step.ParentTable!, await IdsAsync($"SELECT DISTINCT CONVERT(varchar(36), Id) + '>' + CONVERT(varchar(36), {step.Column}) AS Id FROM [{step.Table}] WHERE Id IS NOT NULL AND {step.Column} IS NOT NULL{filter}")));
        }

        bool grown = true;
        while (grown)
        {
            grown = false;
            foreach (var (table, parent, pairs) in links)
            {
                foreach (string[] pair in pairs.Select(pair => pair.Split('>')))
                {
                    grown |= expected[parent].Contains(pair[1]) && expected[table].Add(pair[0]);
                }
            }
        }

        var found = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var copied = new List<string>();
        var sets = CleanupWatchedCalls<ICleanupWorkingSetRepository>.Over(db.Sets, (call, args) =>
        {
            if (call == nameof(ICleanupWorkingSetRepository.PromoteAsync))
            {
                copied.Add((string)args[1]!);
            }

            if (call == nameof(ICleanupWorkingSetRepository.CreateSetAsync) && args[1] is CleanupSetKind.KeepFrontier or CleanupSetKind.KeepPending)
            {
                copied.Add((string)args[2]!);
            }

            if (call == nameof(ICleanupWorkingSetRepository.ReadNonEmptySetsAsync) && args[1] is CleanupSetKind.Keep)
            {
                foreach (string table in expected.Keys)
                {
                    found[table] = IdsAsync($"SELECT Id FROM [_ch_keep_{table}]").GetAwaiter().GetResult();
                }
            }
        });
        var profile = db.Profile(kept, dropped);
        var plan = await db.PlanAsync(steps);
        var run = Guid.NewGuid();
        await db.Journal.InsertRunAsync(db.Session, run, plan, profile, false, db.Token);

        var result = await new CleanupSurvivors(db.Journal, db.Schema, sets, new CleanupSyntheticDataRepository())
            .ResolveAsync(db.Session, run, plan, profile, await db.IntrospectionAsync(), false, db.Token);

        Assert.Null(result.Refusal);
        foreach (string table in expected.Keys)
        {
            Assert.True(expected[table].SetEquals(found[table]), $"{table}: {expected[table].Count} expected, {found[table].Count} kept");
            Assert.True(expected[table].Count > 0, $"{table} is not exercised");
        }

        Assert.Contains(result.Notes, note => note.StartsWith($"{expected.Values.Sum(ids => ids.Count):N0} row(s) are held back because they belong", StringComparison.Ordinal));
        Assert.Contains(db.Child, copied);
        Assert.DoesNotContain(leaf, copied);
        Assert.DoesNotContain(twins, copied);
        Assert.DoesNotContain(lonely, copied);
    }
}
