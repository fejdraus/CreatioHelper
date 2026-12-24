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

public static class CleanupPlanCommand
{
    public static async Task<int> RunAsync(
        IDbSchemaIntrospector introspector,
        ICleanupClassifier classifier,
        ICleanupPlanner planner,
        ICleanupKeepResolver keepResolver,
        ICleanupKeepStore keepStore,
        ICleanupOverrideStore overrideStore,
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
        bool keepLogs,
        bool keepState,
        bool keepOrphans,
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

        var rootList = (roots ?? "Contact,Account")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var stored = await decisionStore.LoadAsync(resolved, cancellationToken);
        if (CleanupGeneralCondition.IsRefused(stored, output))
        {
            return 1;
        }

        if (stored.Roots.Count > 0 && string.IsNullOrWhiteSpace(roots))
        {
            rootList = stored.Roots.ToList();
        }

        output.WriteLine($"Decisions read from the database: {stored.Tables.Count} table(s), {stored.KeptRecords.Count} record(s) kept, {stored.ReleasedRecords.Count} released, {stored.Roots.Count} root(s)");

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
            (stored.LogTables ?? new List<string>()).ToList());
        var plan = planner.BuildPlan(introspection, classes, profile, null);

        if (!string.IsNullOrWhiteSpace(tablesOut))
        {
            await overrideStore.SaveAsync(tablesOut, introspection, classes, plan, overrides, cancellationToken);
            output.WriteLine($"Table list written to {tablesOut}: change Class or set KeepData to true, then pass it back with --tables-file");
        }

        WritePlan(plan, introspection, output);

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(plan, CleanupReportJson.Default.CleanupPlan), cancellationToken);
            output.WriteLine($"Plan written to {outputPath}");
        }

        return plan.RejectedRoots.Count > 0 && plan.AcceptedRoots.Count == 0 ? 1 : 0;
    }

    private static void WritePlan(CleanupPlan plan, SchemaIntrospectionResult introspection, IOutputWriter output)
    {
        output.WriteLine($"Plan for {plan.Database}, profile {plan.ProfileName}");
        output.WriteLine($"Product: {(introspection.Product.Product.Length == 0 ? "not recognised" : introspection.Product.Product)}, configuration {(introspection.Product.ConfigurationVersion.Length == 0 ? "unknown" : introspection.Product.ConfigurationVersion)}, primary culture {(introspection.Product.PrimaryCulture.Length == 0 ? "unknown" : introspection.Product.PrimaryCulture)}");
        output.WriteLine(introspection.ProductProfile is null
            ? "Profile: none ships for this product and version, every decision is the owner's"
            : $"Profile: {introspection.ProductProfile.Product} {introspection.ProductProfile.Version}, {introspection.ProductProfile.Entries.Count} table(s) decided for you");
        output.WriteLine($"Roots accepted: {(plan.AcceptedRoots.Count == 0 ? "none" : string.Join(", ", plan.AcceptedRoots))}");
        foreach (var rejected in plan.RejectedRoots)
        {
            output.WriteLine($"  rejected root {rejected}");
        }

        var tables = plan.Steps.Select(s => s.Table).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        output.WriteLine($"Steps: {plan.Steps.Count} over {tables} tables");
        foreach (var group in plan.Steps.GroupBy(s => s.Action).OrderByDescending(g => g.Count()))
        {
            output.WriteLine($"  action {group.Key}: {group.Count()} steps, {group.Select(s => s.Table).Distinct(StringComparer.OrdinalIgnoreCase).Count()} tables");
        }

        foreach (var group in plan.Steps.GroupBy(s => s.Strategy).OrderByDescending(g => g.Count()))
        {
            output.WriteLine($"  {group.Count()} step(s): {group.Key.Describe()}");
        }

        foreach (var group in plan.Steps.GroupBy(s => s.TableClass).OrderByDescending(g => g.Count()))
        {
            output.WriteLine($"  class {group.Key}: {group.Select(s => s.Table).Distinct(StringComparer.OrdinalIgnoreCase).Count()} tables");
        }

        int maxDepth = plan.Steps.Count == 0 ? 0 : plan.Steps.Max(s => s.Depth);
        output.WriteLine($"Closure depth: {maxDepth}");

        var heaviest = plan.Steps
            .Where(s => s.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows)
            .GroupBy(s => s.Table, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(s => s.TableRows)
            .Take(10);
        output.WriteLine("Heaviest tables in the plan:");
        foreach (var step in heaviest)
        {
            output.WriteLine($"  {step.Table}: {step.TableRows:N0} rows, {step.TableSizeMb:N0} MB, depth {step.Depth}");
        }

        output.WriteLine($"Reverse garbage collection steps: {plan.Steps.Count(s => s.Action == CleanupAction.ReverseGarbageCollect)}");
        foreach (var step in plan.Steps.Where(s => s.Action == CleanupAction.ReverseGarbageCollect))
        {
            output.WriteLine($"  {step.Table} via {step.ParentTable}.{step.Column}");
        }

        var emptied = plan.Steps
            .Where(st => st.Action == CleanupAction.DeleteAllRows)
            .Select(st => st.Table)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var thinned = plan.Steps
            .Where(st => st.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteOrphans)
            .Select(st => st.Table)
            .Where(t => !emptied.Contains(t))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var withRows = introspection.Tables.Where(t => t.Rows > 0).ToList();
        var untouched = withRows
            .Select(t => t.Name)
            .Where(t => !emptied.Contains(t) && !thinned.Contains(t))
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();
        output.WriteLine($"Tables with rows: {withRows.Count}");
        output.WriteLine($"  emptied whole: {emptied.Count}");
        output.WriteLine($"  rows removed by links or orphans: {thinned.Count}");
        output.WriteLine($"  left untouched: {untouched.Count}");
        output.WriteLine($"  of the untouched, name starts with Sys: {untouched.Count(t => t.StartsWith("Sys", StringComparison.OrdinalIgnoreCase))}");

        var rowsByTable = introspection.Tables.ToDictionary(t => t.Name, t => t, StringComparer.OrdinalIgnoreCase);
        var sections = introspection.Sections
            .Where(section => rowsByTable.TryGetValue(section.Table, out var info) && info.Rows > 0)
            .OrderByDescending(section => rowsByTable[section.Table].Rows)
            .ToList();
        output.WriteLine($"Sections registered in SysModule: {introspection.Sections.Count}, of them {sections.Count} hold rows and can be chosen as roots with --roots");
        foreach (var section in sections)
        {
            var info = rowsByTable[section.Table];
            string reach = plan.AcceptedRoots.Contains(section.Table, StringComparer.OrdinalIgnoreCase)
                ? "root of this plan"
                : emptied.Contains(section.Table)
                    ? "emptied whole"
                    : thinned.Contains(section.Table)
                        ? "reached through links"
                        : "not reached: choosing it as a root would open its chain";
            var marks = new List<string>();
            if (info.IsLookup)
            {
                marks.Add("lookup");
            }
            if (section.IsSystemModule)
            {
                marks.Add("system module");
            }
            if (section.WorkplaceEntries == 0)
            {
                marks.Add("not in any workplace");
            }
            string suffix = marks.Count == 0 ? string.Empty : " [" + string.Join(", ", marks) + "]";
            output.WriteLine($"  {section.Table}: {info.Rows:N0} rows{suffix} - {reach}");
            var shown = section.Captions
                .Where(caption => !string.Equals(caption, section.Table, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (shown.Count > 0)
            {
                output.WriteLine($"      shown as: {string.Join("; ", shown)}");
            }
        }

        output.WriteLine($"Trigger decisions: {plan.TriggerDecisions.Count}");
        foreach (var group in plan.TriggerDecisions.GroupBy(d => d.Verdict.Split(':')[0]))
        {
            output.WriteLine($"  {group.Key}: {group.Count()}");
        }

        output.WriteLine($"Stop edges recorded: {plan.StopEdges.Count}");
        foreach (var warning in plan.Warnings)
        {
            output.WriteLine($"  warning: {warning}");
        }
    }

    private static string? ReadDbConnectionString(string configPath)
    {
        var document = new XmlDocument();
        document.Load(configPath);
        return document.SelectSingleNode("/connectionStrings/add[@name='db']") is XmlElement element
            ? element.GetAttribute("connectionString")
            : null;
    }
}
