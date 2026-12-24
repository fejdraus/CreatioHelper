using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Shared.Interfaces;

namespace CreatioHelper.Cli.Services;

public static class CleanupRunCommand
{
    public static async Task<int> RunAsync(
        IDbSchemaIntrospector introspector,
        ICleanupClassifier classifier,
        ICleanupPlanner planner,
        ICleanupKeepResolver keepResolver,
        ICleanupKeepStore keepStore,
        ICleanupOverrideStore overrideStore,
        ICleanupExecutor executor,
        ICleanupDecisionStore decisionStore,
        IOutputWriter output,
        string? sitePath,
        string? connectionString,
        string? roots,
        string? outputPath,
        string? keepFile,
        string? keepOut,
        string? tablesFile,
        string? tablesOut,
        bool execute,
        bool cancelOpenRun,
        bool removeJournal,
        bool resume,
        bool keepLogs,
        bool keepState,
        bool keepOrphans,
        string? afterRunText,
        string? brokerText,
        CancellationToken cancellationToken)
    {
        string? resolved = connectionString;
        if (string.IsNullOrWhiteSpace(resolved) && !string.IsNullOrWhiteSpace(sitePath))
        {
            var configPath = Path.Combine(sitePath, "ConnectionStrings.config");
            if (!File.Exists(configPath))
            {
                output.WriteLine($"[ERROR] ConnectionStrings.config not found at '{configPath}'.");
                return 2;
            }
            resolved = ReadDbConnectionString(configPath);
        }

        if (string.IsNullOrWhiteSpace(resolved))
        {
            output.WriteLine("[ERROR] Provide --site <path> or --connection <connection string>.");
            return 2;
        }

        if (cancelOpenRun)
        {
            output.WriteLine(await executor.CancelOpenRunAsync(resolved, cancellationToken));
            return 0;
        }

        var rootList = (roots ?? "Contact,Account")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var stored = await decisionStore.LoadAsync(resolved, cancellationToken);
        if (!(execute && await CarriesOnAsync(executor, resolved, cancellationToken)) && CleanupGeneralCondition.IsRefused(stored, output))
        {
            return 1;
        }

        if (stored.Roots.Count > 0 && string.IsNullOrWhiteSpace(roots))
        {
            rootList = stored.Roots.ToList();
        }

        output.WriteLine($"Decisions read from the database: {stored.Tables.Count} table(s), {stored.KeptRecords.Count} record(s) kept, {stored.ReleasedRecords.Count} released, {stored.Roots.Count} root(s)");

        if (CleanupMaintenanceArgs.Resolve(afterRunText, brokerText, stored.Options, output) is not { } choices)
        {
            return 2;
        }

        var (afterRun, broker) = choices;

        var introspection = await introspector.IntrospectAsync(resolved, null, cancellationToken);
        var classes = classifier.Classify(introspection);
        IReadOnlyList<CleanupKeepEntry> keepEntries;
        if (!string.IsNullOrWhiteSpace(keepFile) && File.Exists(keepFile))
        {
            keepEntries = CleanupKeepSurvival.WithMandatory(
                await keepStore.LoadAsync(keepFile, cancellationToken),
                await keepResolver.ResolveAsync(resolved, introspection, classes, cancellationToken));
            output.WriteLine($"Keep list loaded from {keepFile}");
        }
        else
        {
            var resolvedKeeps = await keepResolver.ResolveAsync(resolved, introspection, classes, cancellationToken);
            var decided = stored.KeptRecords.ToDictionary(entry => entry.Table + "|" + entry.Id, entry => entry, StringComparer.OrdinalIgnoreCase);
            var released = stored.ReleasedRecords.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var candidates = resolvedKeeps
                .Select(known => decided.TryGetValue(known.Table + "|" + known.Id, out var mine)
                    ? known with { KeepLinkedData = mine.KeepLinkedData, RepointTarget = mine.RepointTarget }
                    : known)
                .Concat(stored.KeptRecords.Where(mine => !resolvedKeeps.Any(known => known.Id == mine.Id && string.Equals(known.Table, mine.Table, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            keepEntries = CleanupKeepSurvival.Keep(candidates, released);
        }

        if (!string.IsNullOrWhiteSpace(keepOut))
        {
            await keepStore.SaveAsync(keepOut, keepEntries, cancellationToken);
            output.WriteLine($"Keep list written to {keepOut}: edit it and pass it back with --keep-file to decide what survives");
        }
        var keepIds = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var keepRecordDropDataIds = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in keepEntries.GroupBy(e => e.Table, StringComparer.OrdinalIgnoreCase))
        {
            keepIds[group.Key] = group.Select(e => e.Id.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var dropData = group.Where(e => !e.KeepLinkedData).Select(e => e.Id.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (dropData.Count > 0)
            {
                keepRecordDropDataIds[group.Key] = dropData;
            }
        }

        output.WriteLine($"Keep list resolved: {keepEntries.Select(e => e.Table + e.Id).Distinct().Count()} records");
        foreach (var entry in keepEntries.GroupBy(e => e.Table + "|" + e.Id).Select(g => g.First()))
        {
            output.WriteLine($"  keep {entry.Table} {entry.Name}: {entry.Reason}");
        }

        var overrides = new Dictionary<string, CleanupTableOverride>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in stored.Tables)
        {
            overrides[item.Table] = item;
        }

        if (!string.IsNullOrWhiteSpace(tablesFile) && File.Exists(tablesFile))
        {
            foreach (var item in await overrideStore.LoadAsync(tablesFile, cancellationToken))
            {
                overrides[item.Table] = item;
            }
            output.WriteLine($"Table overrides loaded from {tablesFile}: {overrides.Count} tables, {overrides.Values.Count(o => o.Action == CleanupOverrideAction.Keep)} kept, {overrides.Values.Count(o => o.Action == CleanupOverrideAction.Empty)} emptied whole by request");
        }

        var profile = new CleanupProfile(
            "clean-configuration",
            rootList,
            keepIds,
            keepRecordDropDataIds,
            overrides,
            !keepLogs,
            !keepState,
            !keepOrphans,
            1_048_576,
            keepEntries
                .Where(entry => entry.RepointTarget)
                .GroupBy(entry => entry.Table, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Id.ToString(), StringComparer.OrdinalIgnoreCase),
            (stored.LogTables ?? new List<string>()).ToList(),
            null,
            afterRun,
            broker);
        var plan = planner.BuildPlan(introspection, classes, profile, null);

        if (!string.IsNullOrWhiteSpace(tablesOut))
        {
            await overrideStore.SaveAsync(tablesOut, introspection, classes, plan, overrides, cancellationToken);
            output.WriteLine($"Table list written to {tablesOut}: change Class or set KeepData to true, then pass it back with --tables-file");
        }

        if (plan.AcceptedRoots.Count == 0)
        {
            output.WriteLine("[ERROR] No root was accepted, nothing to run.");
            foreach (var rejected in plan.RejectedRoots)
            {
                output.WriteLine($"  {rejected}");
            }
            return 1;
        }

        foreach (var warning in plan.Warnings)
        {
            output.WriteLine($"  warning: {warning}");
        }

        output.WriteLine(execute
            ? $"Executing the plan on {introspection.Database}: {plan.Steps.Count} steps, roots {string.Join(", ", plan.AcceptedRoots)}"
            : $"Dry run on {introspection.Database}: {plan.Steps.Count} steps, roots {string.Join(", ", plan.AcceptedRoots)}");

        var result = await executor.ExecuteAsync(resolved, introspection, plan, profile, !execute, removeJournal, resume, cancellationToken,
            line => output.WriteLine($"  {DateTime.Now:HH:mm:ss} {line}"));
        WriteResult(result, output);

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(result, CleanupReportJson.Default.CleanupRunResult), cancellationToken);
            output.WriteLine($"Run report written to {outputPath}");
        }

        return result.Status is CleanupRunStatus.Done or CleanupRunStatus.DryRun ? 0 : 1;
    }

    private static async Task<bool> CarriesOnAsync(ICleanupExecutor executor, string connectionString, CancellationToken cancellationToken)
    {
        var open = await executor.ReadOpenRunAsync(connectionString, cancellationToken);
        return open is { DryRun: false } && await executor.WhyRunCannotContinueAsync(connectionString, open.RunId, cancellationToken) is null;
    }

    private static void WriteResult(CleanupRunResult result, IOutputWriter output)
    {
        output.WriteLine($"Run {result.RunId} on {result.Database}: {result.Status}, took {(result.FinishedAt - result.StartedAt).TotalSeconds:N1} s");
        output.WriteLine($"Rows listed to stay: {result.RowsMaterialized:N0}");
        output.WriteLine($"Rows affected: {result.RowsAffected:N0}");

        foreach (var group in result.Steps.GroupBy(s => s.Status))
        {
            output.WriteLine($"  steps {group.Key}: {group.Count()}");
        }

        var heaviest = result.Steps.Where(s => s.AffectedRows > 0).OrderByDescending(s => s.AffectedRows).Take(10).ToList();
        if (heaviest.Count > 0)
        {
            output.WriteLine("Heaviest steps by rows affected:");
            foreach (var step in heaviest)
            {
                output.WriteLine($"  {step.StepNumber} {step.Table} {step.Action}: {step.AffectedRows:N0}");
            }
        }

        var planned = result.Steps.Where(s => s.PlannedRows > 0).OrderByDescending(s => s.PlannedRows).Take(10).ToList();
        if (planned.Count > 0)
        {
            output.WriteLine("Heaviest steps by planned rows:");
            foreach (var step in planned)
            {
                output.WriteLine($"  {step.StepNumber} {step.Table} {step.Action}: {step.PlannedRows:N0}");
            }
        }

        foreach (var failed in result.Steps.Where(s => s.Status == "failed"))
        {
            output.WriteLine($"  FAILED step {failed.StepNumber} {failed.Table}: {failed.Message}");
        }

        long clearedRows = DistinctRowsTouched(result, "ClearOrphanReference");
        long repointedRows = DistinctRowsTouched(result, "RepointToSupervisor", "RepointOrphanAuthor");
        long clearedStatements = result.Steps.Count(s => s.Action == "ClearOrphanReference" && s.AffectedRows > 0);
        long repointedStatements = result.Steps.Count(s => s.Action is "RepointToSupervisor" or "RepointOrphanAuthor" && s.AffectedRows > 0);
        if (clearedRows > 0 || repointedRows > 0)
        {
            output.WriteLine($"Rows changed rather than deleted, summed over statements, so a row changed by several statements counts more than once: at most {clearedRows:N0} had a dangling reference cleared over {clearedStatements:N0} statement(s), at most {repointedRows:N0} had their author moved to Supervisor over {repointedStatements:N0} statement(s)");
        }

        output.WriteLine("Invariants:");
        foreach (var invariant in result.Invariants)
        {
            output.WriteLine($"  [{(invariant.Passed ? "pass" : "FAIL")}] {invariant.Name}: expected {invariant.Expectation}; observed {invariant.Observed}");
        }

        foreach (var note in result.Notes)
        {
            output.WriteLine($"  note: {note}");
        }
    }

    private static long DistinctRowsTouched(CleanupRunResult result, params string[] actions)
    {
        return result.Steps
            .Where(s => actions.Contains(s.Action) && s.AffectedRows > 0)
            .Sum(s => s.AffectedRows);
    }

    internal static string? ReadDbConnectionString(string configPath)
    {
        var document = new XmlDocument();
        document.Load(configPath);
        return document.SelectSingleNode("/connectionStrings/add[@name='db']") is XmlElement element
            ? element.GetAttribute("connectionString")
            : null;
    }
}
