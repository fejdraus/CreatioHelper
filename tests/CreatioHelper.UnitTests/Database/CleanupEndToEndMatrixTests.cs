using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;
using Xunit;
using Xunit.Abstractions;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupEndToEndMatrixTests(ITestOutputHelper output)
{
    private const string Variable = "CH_CLEANUP_MATRIX";
    private const string Stopped = "the run is stopped here by the test";

    private static readonly string[] OrdinarySets =
    [
        "every switch on",
        "kept rights table, condition and kept user",
        "keep newest on a parent without data and its child with data",
        "shared limits down a chain",
        "date and a mandatory link",
        "users with a limit",
        "loops between tables held without data",
        "temporal and triggered tables keep most rows",
        "orphans and kept tables",
        "data of a kept record that names another one without a key",
        "data of a kept record in a table without identifiers",
        "rows with an empty identifier",
        "rights table with a mandatory user kept",
        "a kept table whose rows must point at a deleted record",
        "a kept table with nowhere to move a mandatory link",
        "targets chosen by hand and kept tables",
        "targets chosen by hand and held rows",
        "data of a kept record whose table is outside the plan",
        "orphans beside a record kept by hand",
        "a condition on a table outside the plan",
        "kept by hand and a mandatory link",
        "links of records kept by hand that name nothing",
        "a target chosen by hand and the data of a kept record",
        "a limit beside a record kept by hand without its data",
        "no target for contacts and users"
    ];

    private static readonly string[] OrdinarySetsToStop = ["every switch on"];

    private static readonly string[] SetsToStop =
    [
        "nothing but the roots",
        "every switch on",
        "drop, max rows and conditions of the other tables",
        "drop, max rows on every child",
        "kept without data by hand, with data by the condition, the second parent goes",
        "kept rights table, condition and kept user",
        "keep newest on a parent without data and its child with data",
        "data of a kept record and a mandatory link",
        "repoint and drop",
        "kept chart row under deleted ones",
        "users with conditions",
        "a limit inside a cycle of tables",
        "shared limits down a chain",
        "not unique identifiers under a condition",
        "logs held by a condition",
        "temporal and triggered tables keep most rows"
    ];

    public static TheoryData<string> Sets => [.. CleanupMatrixSettings.Sets.Select(settings => settings.Name)];

    public static TheoryData<string, string> Stops
    {
        get
        {
            var stops = new TheoryData<string, string>();
            foreach (string set in SetsToStop)
            {
                foreach (string place in new[] { "in the preparation", "in the middle of the deletes", "before the schema is put back" })
                {
                    stops.Add(set, place);
                }
            }

            return stops;
        }
    }

    [Fact]
    public void EveryPairOfSettingsIsMetAndTheSetsHaveDifferentNames()
    {
        output.WriteLine(CleanupMatrixSettings.Coverage);
        var (expected, met) = CleanupMatrixSettings.CountPairs();

        Assert.Equal(expected, met);
        Assert.Equal(CleanupMatrixSettings.Sets.Count, CleanupMatrixSettings.Sets.Select(settings => settings.Name).Distinct().Count());
        Assert.Subset(CleanupMatrixSettings.Sets.Select(settings => settings.Name).ToHashSet(), SetsToStop.Concat(OrdinarySets).ToHashSet());
        Assert.Subset(SetsToStop.ToHashSet(), OrdinarySetsToStop.ToHashSet());
        var outcomes = CleanupMatrixSettings.Sets.GroupBy(settings => MatrixExpectation.Of(settings, MatrixSchema.Rows(settings.Beside)).Outcome).ToDictionary(group => group.Key, group => group.Count());
        output.WriteLine(string.Join(", ", outcomes.Select(pair => $"{pair.Key} {pair.Value}")));
        Assert.Equal(Enum.GetValues<MatrixOutcome>().ToHashSet(), outcomes.Keys.ToHashSet());
    }

    [SkippableTheory]
    [MemberData(nameof(Sets))]
    public async Task ThePlanAndTheRunDoWhatTheRulesSay(string set)
    {
        SkipUnlessChosen(set, OrdinarySets);
        var watch = Stopwatch.StartNew();
        var settings = CleanupMatrixSettings.Sets.Single(settings => settings.Name == set);
        var rows = MatrixSchema.Rows(settings.Beside);
        var expected = MatrixExpectation.Of(settings, rows);
        output.WriteLine(settings.Describe());
        await using var db = await MatrixDatabase.OpenAsync();
        await db.FillAsync(rows);
        var facts = await RunAsync(db, settings.Profile(rows));
        var found = FindDifferences(settings, rows, expected, facts);
        Record(settings, expected, facts, found, watch.Elapsed);
        Assert.True(found.Count == 0, $"{settings.Describe()}{Environment.NewLine}{found.Count} difference(s):{Environment.NewLine}{string.Join(Environment.NewLine, found.Take(60))}");
    }

    [SkippableTheory]
    [MemberData(nameof(Stops))]
    public async Task AStoppedRunCarriesOnAndEndsTheSame(string set, string place)
    {
        SkipUnlessChosen(set, OrdinarySetsToStop);
        var settings = CleanupMatrixSettings.Sets.Single(settings => settings.Name == set);
        var rows = MatrixSchema.Rows(settings.Beside);
        var profile = settings.Profile(rows);
        await using var db = await MatrixDatabase.OpenAsync();

        await db.FillAsync(rows);
        var schema = await db.SchemaAsync();
        var (introspection, plan) = await db.PlanAsync(profile);
        var whole = await MatrixDatabase.Executor().ExecuteAsync(db.ConnectionString, introspection, plan, profile, false, false, false, CancellationToken.None);
        var left = await db.ReadAsync();

        await db.FillAsync(rows);
        (introspection, plan) = await db.PlanAsync(profile);
        var breaking = place switch
        {
            "in the preparation" => MatrixDatabase.Executor(sets: CleanupBreakingCall<ICleanupWorkingSetRepository>.Over(new MsSqlCleanupWorkingSetRepository(), nameof(ICleanupWorkingSetRepository.FillStaySetAsync), 2)),
            "in the middle of the deletes" => MatrixDatabase.Executor(journal: StopAt<ICleanupJournalRepository>(new MsSqlCleanupJournalRepository(), nameof(ICleanupJournalRepository.MarkStepsAsync), args => args[4] is "done", 6)),
            _ => MatrixDatabase.Executor(schema: StopAt<ICleanupSchemaRepository>(new MsSqlCleanupSchemaRepository(), nameof(ICleanupSchemaRepository.RunSchemaScriptAsync), args => args[1] is string script && script.Contains("ADD CONSTRAINT", StringComparison.Ordinal), 1))
        };
        var stop = await Assert.ThrowsAsync<InvalidOperationException>(() => breaking.ExecuteAsync(db.ConnectionString, introspection, plan, profile, false, false, false, CancellationToken.None));
        Assert.Equal(Stopped, stop.Message);

        var otherProfile = CleanupMatrixSettings.Sets.Single(other => other.Name == (set == "every switch on" ? "nothing but the roots" : "every switch on")).Profile(rows);
        (introspection, var otherPlan) = await db.PlanAsync(otherProfile);
        var result = await MatrixDatabase.Executor().ExecuteAsync(db.ConnectionString, introspection, otherPlan, otherProfile, false, false, true, CancellationToken.None);

        Assert.Equal(whole.Status, result.Status);
        Assert.Contains(result.Notes, note => note.StartsWith("the cleanup carries on", StringComparison.Ordinal));
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Name + ": " + invariant.Observed));
        var found = new List<string>();
        Compare(left, await db.ReadAsync(), found);
        Assert.True(found.Count == 0, string.Join(Environment.NewLine, found.Take(40)));
        Assert.Equal(schema, await db.SchemaAsync());
        Assert.Equal(rows["OrderProduct"].Count + 1, await db.ReadNextNumberAsync());
    }

    private static void SkipUnlessChosen(string set, string[] ordinary)
    {
        string chosen = Environment.GetEnvironmentVariable(Variable) ?? string.Empty;
        Skip.IfNot(chosen.Length == 0 ? ordinary.Contains(set) : chosen == "all" || chosen.Split(';').Contains(set), $"Set {Variable} to all to run every set of the matrix.");
    }

    private static T StopAt<T>(T inner, string call, Func<object?[], bool> matches, int onCall)
        where T : class
    {
        int seen = 0;
        return CleanupWatchedCalls<T>.Over(inner, (name, args) =>
        {
            if (name == call && matches(args) && ++seen == onCall)
            {
                throw new InvalidOperationException(Stopped);
            }
        });
    }

    private sealed record Facts(
        CleanupPlan? Plan,
        string? WhyThePlanWasRefused,
        CleanupRunResult? Dry,
        CleanupRunResult? Run,
        Dictionary<string, Dictionary<int, MatrixRow>> Before,
        Dictionary<string, Dictionary<int, MatrixRow>> After,
        IReadOnlyList<string> SchemaBefore,
        IReadOnlyList<string> SchemaAfter,
        IReadOnlyList<string> ChangedByTheDryRun,
        IReadOnlyList<string> LeftBehind,
        IReadOnlyDictionary<string, int> WrittenByTheTrigger,
        int NextNumber)
    {
        public string Outcome => Run?.Status ?? "plan refused";
    }

    private static async Task<Facts> RunAsync(MatrixDatabase db, CleanupProfile profile)
    {
        var schema = await db.SchemaAsync();
        var before = await db.ReadAsync();
        SchemaIntrospectionResult introspection;
        CleanupPlan plan;
        try
        {
            (introspection, plan) = await db.PlanAsync(profile);
        }
        catch (InvalidOperationException refused)
        {
            return new Facts(null, refused.Message, null, null, before, before, schema, schema, [], [], new Dictionary<string, int>(), 0);
        }

        var dry = await MatrixDatabase.Executor().ExecuteAsync(db.ConnectionString, introspection, plan, profile, true, false, false, CancellationToken.None);
        var changed = new List<string>();
        Compare(before, await db.ReadAsync(), changed);
        if (!schema.SequenceEqual(await db.SchemaAsync()))
        {
            changed.Add("the schema");
        }

        var result = await MatrixDatabase.Executor().ExecuteAsync(db.ConnectionString, introspection, plan, profile, false, false, false, CancellationToken.None);
        var left = await db.TextsAsync("SELECT name FROM sys.tables WHERE name LIKE '[_]ch[_]s%' OR name LIKE '[_]ch[_]k%' OR name LIKE '[_]ch[_]del%' OR name LIKE '[_]ch[_]pnd%' OR name LIKE '[_]ch[_]frn%' OR name LIKE '[_]ch[_]rgc%'");
        return new Facts(plan, null, dry, result, before, await db.ReadAsync(), schema, await db.SchemaAsync(), changed, left,
            new Dictionary<string, int>
            {
                ["SysOpportunityLog"] = await db.NumberAsync("SELECT COUNT(*) FROM [SysOpportunityLog] WHERE Number = -1"),
                ["IntegrationLog"] = await db.NumberAsync("SELECT COUNT(*) FROM [IntegrationLog] WHERE Number = -1")
            },
            await db.ReadNextNumberAsync());
    }

    private static List<string> FindDifferences(MatrixSettings settings, Dictionary<string, List<MatrixRow>> rows, MatrixExpectation expected, Facts facts)
    {
        var found = new List<string>();
        string wanted = expected.Outcome switch
        {
            MatrixOutcome.PlanRefused => "plan refused",
            MatrixOutcome.NoRepointTarget => "no-repoint-target",
            _ => "done"
        };
        if (facts.Plan is null || facts.Dry is null || facts.Run is null)
        {
            if (facts.Outcome != wanted)
            {
                found.Add($"outcome: expected {wanted} {expected.OutcomeReason}, the plan was refused: {Shorten(facts.WhyThePlanWasRefused)}");
            }

            return found;
        }

        bool runs = expected.Outcome == MatrixOutcome.Done;
        if (facts.Outcome != wanted || facts.Dry.Status != (runs ? "dry-run" : wanted))
        {
            var why = facts.Run.Steps.Where(step => step.Status == "failed").Select(step => step.Table + ": " + step.Message)
                .Concat(facts.Run.Notes.Where(note => note.StartsWith("The run was stopped", StringComparison.Ordinal) || note.StartsWith("WARNING", StringComparison.Ordinal)))
                .DefaultIfEmpty(facts.Run.Notes.LastOrDefault());
            found.Add($"outcome: expected {wanted} {expected.OutcomeReason}, the dry run ended as {facts.Dry.Status} and the run as {facts.Outcome}: {Shorten(string.Join(" | ", why))}");
        }

        found.AddRange(facts.ChangedByTheDryRun.Select(line => "dry run changed " + line));
        if (!runs || facts.Outcome is "keep-conflict" or "no-repoint-target")
        {
            Compare(facts.Before, facts.After, found);
            return found;
        }

        ComparePlan(settings, facts.Plan, expected, found);
        found.AddRange(facts.Run.Invariants.Where(invariant => !invariant.Passed).Select(invariant => $"check {invariant.Name}: {invariant.Observed}"));
        CompareRows(expected, facts.After, found);
        FindNewDanglingLinks(rows, facts.Before, facts.After, found);
        CompareWays(expected, facts.Run, found);
        CompareDryRun(expected, facts.Plan, facts.Dry, facts.Run, found);
        foreach (var (log, rowsOfTheTrigger) in facts.WrittenByTheTrigger.Where(pair => settings.FilterOf(pair.Key) is null))
        {
            int written = expected.Rows[log].Any(row => row.Goes) ? 0 : facts.Before["Opportunity"].Count - facts.After["Opportunity"].Count;
            if (rowsOfTheTrigger != written)
            {
                found.Add($"TRIGGER {log} holds {rowsOfTheTrigger} row(s) of the delete trigger, expected {written}");
            }
        }

        int next = rows["OrderProduct"].Count + 1;
        if (facts.NextNumber != next)
        {
            found.Add($"NUMBER OrderProduct continues with {facts.NextNumber}, expected {next}");
        }

        found.AddRange(facts.SchemaBefore.Except(facts.SchemaAfter).Select(line => "schema lost: " + line));
        found.AddRange(facts.SchemaAfter.Except(facts.SchemaBefore).Select(line => "schema gained: " + line));
        if (facts.Outcome == "done")
        {
            found.AddRange(facts.LeftBehind.Select(name => "left behind: " + name));
        }

        return found;
    }

    private static void ComparePlan(MatrixSettings settings, CleanupPlan plan, MatrixExpectation expected, List<string> found)
    {
        SortedSet<string> Links(params CleanupAction[] actions) => new(plan.Steps
            .Where(step => actions.Contains(step.Action) && step.ParentTable is not null && MatrixSchema.ByName.ContainsKey(step.ParentTable))
            .Select(step => $"{step.Table}.{step.Column} -> {step.ParentTable}"), StringComparer.Ordinal);
        void Same(string what, IEnumerable<string> wanted, IEnumerable<string> planned)
        {
            var missing = wanted.Except(planned).ToList();
            var extra = planned.Except(wanted).ToList();
            if (missing.Count + extra.Count > 0)
            {
                found.Add($"plan, {what}: missing [{string.Join(", ", missing)}], not called for [{string.Join(", ", extra)}]");
            }
        }

        Same("rows that go with their record", expected.Belonging, Links(CleanupAction.DeleteLinkedRows));
        Same("tables emptied whole", expected.EmptiedWhole, plan.Steps.Where(step => step.Action == CleanupAction.DeleteAllRows).Select(step => step.Table).Distinct());
        Same("orphans deleted", expected.OrphansDeleted, Links(CleanupAction.DeleteOrphans));
        Same("orphans cleared", expected.OrphansCleared, Links(CleanupAction.ClearOrphanReference));
        Same("links of rows that stay", expected.Released, expected.Released.Intersect(Links(CleanupAction.SetNull, CleanupAction.RepointToSupervisor)));
        var kept = settings.Actions.Where(pair => pair.Value == CleanupOverrideAction.Keep).Select(pair => pair.Key).ToHashSet();
        found.AddRange(expected.Naming
            .Where(naming => !plan.Warnings.Any(warning => Names(warning, naming)))
            .Select(naming => $"plan: nothing says that {naming.Holder}.{naming.Column} keeps records of {naming.Parent}"));
        foreach (string table in kept)
        {
            found.AddRange(plan.Steps
                .Where(step => step.Action is CleanupAction.DeleteAllRows or CleanupAction.DeleteOrphans or CleanupAction.ClearOrphanReference or CleanupAction.RepointOrphanAuthor)
                .Where(step => step.Table == table)
                .Select(step => $"plan, kept table {table}: {step.Action} by {step.Column}"));
        }
    }

    private static bool Names(string text, MatrixNaming naming)
    {
        return new[] { naming.Holder, naming.Column, naming.Parent }.All(name => Regex.IsMatch(text, $@"\b{name}\b"));
    }

    private static void CompareRows(MatrixExpectation expected, Dictionary<string, Dictionary<int, MatrixRow>> after, List<string> found)
    {
        foreach (var (table, rows) in expected.Rows)
        {
            foreach (var row in rows)
            {
                bool stays = after[table].TryGetValue(row.Source.Number, out var actual);
                if (stays == row.Goes)
                {
                    found.Add($"{(row.Goes ? "LEFT" : "LOST")} {table}#{row.Source.Number}: expected to {(row.Goes ? "go" : "stay")}, {row.Reason}");
                }
                else if (stays)
                {
                    CompareRow(table, row.Source, row.Links, actual!, found);
                }
            }
        }
    }

    private static void CompareRow(string table, MatrixRow wanted, IReadOnlyDictionary<string, Guid?> links, MatrixRow actual, List<string> found)
    {
        foreach (var (column, value) in links)
        {
            if (actual.Links[column] != value)
            {
                found.Add($"LINK {table}#{wanted.Number}.{column}: was {NameOf(wanted.Links[column])}, expected {NameOf(value)}, found {NameOf(actual.Links[column])}");
            }
        }

        if (actual.Id != wanted.Id || actual.Name != wanted.Name || actual.CreatedOn != wanted.CreatedOn)
        {
            found.Add($"VALUES {table}#{wanted.Number} changed");
        }
    }

    private static void Compare(Dictionary<string, Dictionary<int, MatrixRow>> wanted, Dictionary<string, Dictionary<int, MatrixRow>> actual, List<string> found)
    {
        foreach (var (table, rows) in wanted)
        {
            foreach (var row in rows.Values)
            {
                if (actual[table].TryGetValue(row.Number, out var other))
                {
                    CompareRow(table, row, row.Links, other, found);
                }
                else
                {
                    found.Add($"LOST {table}#{row.Number}");
                }
            }

            found.AddRange(actual[table].Keys.Except(rows.Keys).Select(number => $"LEFT {table}#{number}"));
        }
    }

    private static void FindNewDanglingLinks(Dictionary<string, List<MatrixRow>> rows, Dictionary<string, Dictionary<int, MatrixRow>> before, Dictionary<string, Dictionary<int, MatrixRow>> after, List<string> found)
    {
        foreach (var table in MatrixSchema.Tables)
        {
            foreach (var link in table.Links)
            {
                var known = before[link.Parent].Values.Select(row => row.Id).ToHashSet();
                var left = after[link.Parent].Values.Select(row => row.Id).ToHashSet();
                foreach (var row in after[table.Name].Values)
                {
                    var value = row.Links[link.Column];
                    if (value is not null && known.Contains(value) && !left.Contains(value)
                        && (link.KindColumn is null || (string?)rows[table.Name].Single(source => source.Number == row.Number).Extra[link.KindColumn] == link.Parent))
                    {
                        found.Add($"DANGLING {table.Name}#{row.Number}.{link.Column} points at deleted {NameOf(value)}");
                    }
                }
            }
        }
    }

    private static void CompareWays(MatrixExpectation expected, CleanupRunResult result, List<string> found)
    {
        foreach (string table in expected.Rows.Keys)
        {
            var wanted = expected.WayOf(table);
            var step = result.Steps.FirstOrDefault(step => step.Table == table && step.Status == "done" && step.PlannedRows > 0
                && step.Action is nameof(CleanupAction.DeleteAllRows) or nameof(CleanupAction.DeleteLinkedRows) or nameof(CleanupAction.DeleteOrphans) or nameof(CleanupAction.ReverseGarbageCollect) or nameof(CleanupAction.CollectOwnedRows) or nameof(CleanupAction.CollectOwnedHolderRows));
            if (wanted?.ToString() != step?.Strategy)
            {
                int going = expected.Rows[table].Count(row => row.Goes);
                found.Add($"WAY {table}: expected {wanted?.ToString() ?? "nothing to do"} with {going} going of {expected.Rows[table].Count}, found {step?.Strategy ?? "nothing to do"}");
            }
        }
    }

    private static void CompareDryRun(MatrixExpectation expected, CleanupPlan plan, CleanupRunResult dry, CleanupRunResult result, List<string> found)
    {
        static bool Deletes(CleanupStepResult step) => step.Action is nameof(CleanupAction.DeleteAllRows) or nameof(CleanupAction.DeleteLinkedRows) or nameof(CleanupAction.DeleteOrphans)
            or nameof(CleanupAction.ReverseGarbageCollect) or nameof(CleanupAction.CollectOwnedRows) or nameof(CleanupAction.CollectOwnedHolderRows);
        var announced = dry.Steps.Where(Deletes).GroupBy(step => step.Table).ToDictionary(group => group.Key, group => group.Sum(step => step.PlannedRows));
        var removed = result.Steps.Where(Deletes).GroupBy(step => step.Table).ToDictionary(group => group.Key, group => group.Sum(step => step.AffectedRows));
        foreach (string table in expected.Rows.Keys.Where(table => table is not ("SysOpportunityLog" or "IntegrationLog")))
        {
            long rows = announced.GetValueOrDefault(table);
            int going = expected.Rows[table].Count(row => row.Goes);
            long gone = removed.GetValueOrDefault(table);
            if (rows != gone || rows != going)
            {
                found.Add($"DRY {table}: the dry run announces {rows}, the run reports {gone}, expected {going}");
            }
        }

        found.AddRange(expected.Naming
            .Where(naming => !dry.Notes.Any(note => Names(note, naming) && naming.Numbers.Any(number => Regex.IsMatch(note, $@"\b{number}\b"))))
            .Select(naming => $"DRY nothing says that {naming.Holder}.{naming.Column} keeps {string.Join(" or ", naming.Numbers)} record(s) of {naming.Parent}"));
        var done = result.Steps.ToDictionary(step => step.StepNumber);
        foreach (var step in dry.Steps.Where(step => !Deletes(step)))
        {
            long changed = done.TryGetValue(step.StepNumber, out var real) ? real.AffectedRows : 0;
            if (changed != step.PlannedRows)
            {
                var planned = plan.Steps.Single(other => other.Order == step.StepNumber);
                found.Add($"DRY {step.Action} {step.Table}.{planned.Column} -> {planned.ParentTable}: the dry run announces {step.PlannedRows}, the run changed {changed}");
            }
        }
    }

    private static readonly Lazy<Dictionary<Guid, string>> KnownRows = new(() => MatrixSchema.Rows(MatrixRowsBeside.Contracts)
        .SelectMany(pair => pair.Value.Where(row => row.Id is not null).Select(row => (Id: row.Id!.Value, Name: $"{pair.Key}#{row.Number}")))
        .GroupBy(pair => pair.Id)
        .ToDictionary(group => group.Key, group => group.First().Name));

    private static string NameOf(Guid? id)
    {
        return id is null ? "empty" : KnownRows.Value.GetValueOrDefault(id.Value, "a record that was never there");
    }

    private static string Shorten(string? text)
    {
        return text is null ? string.Empty : text.Length > 400 ? text[..400] : text;
    }

    private static void Record(MatrixSettings settings, MatrixExpectation expected, Facts facts, List<string> found, TimeSpan elapsed)
    {
        string? path = Environment.GetEnvironmentVariable("CH_CLEANUP_MATRIX_LOG");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        File.AppendAllText(path, JsonSerializer.Serialize(new
        {
            settings.Name,
            Settings = settings.Describe(),
            settings.Labels,
            Expected = expected.Outcome.ToString(),
            facts.Outcome,
            Goes = expected.Rows.Sum(pair => pair.Value.Count(row => row.Goes)),
            Stays = expected.Rows.Sum(pair => pair.Value.Count(row => !row.Goes)),
            Seconds = Math.Round(elapsed.TotalSeconds, 1),
            Ways = facts.Run?.Steps.Where(step => step.Status == "done" && step.AffectedRows > 0 && step.Strategy is "Truncate" or "Carry" or "Batches").DistinctBy(step => step.Table).ToDictionary(step => step.Table, step => step.Strategy),
            Notes = facts.Run?.Notes,
            Found = found
        }) + Environment.NewLine);
    }
}
