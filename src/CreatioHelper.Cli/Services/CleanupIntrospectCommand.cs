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

public static class CleanupIntrospectCommand
{
    private static readonly string[] AuthorColumns = { "CreatedById", "ModifiedById" };

    public static async Task<int> RunAsync(
        IDbSchemaIntrospector introspector,
        ICleanupClassifier classifier,
        IOutputWriter output,
        string? sitePath,
        string? connectionString,
        string? outputPath,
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

        var result = await introspector.IntrospectAsync(resolved, null, cancellationToken);
        WriteSummary(result, output);
        var classes = classifier.Classify(result);
        WriteClassification(classes, output);

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            var payload = new CleanupIntrospectionReport(result, classes);
            await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(payload, CleanupReportJson.Default.CleanupIntrospectionReport), cancellationToken);
            output.WriteLine($"Report written to {outputPath}");
        }

        return 0;
    }

    private static void WriteSummary(SchemaIntrospectionResult result, IOutputWriter output)
    {
        long rows = result.Tables.Sum(t => t.Rows);
        double sizeMb = result.Tables.Sum(t => t.SizeMb);

        output.WriteLine($"Database: {result.Database} (server {result.ServerVersion})");
        if (result.Engine is not null)
        {
            output.WriteLine($"Engine: {result.Engine.Describe()}");
            foreach (string missing in result.Engine.WhatIsNotAvailable())
            {
                output.WriteLine($"  out of reach: {missing}");
            }
        }
        output.WriteLine($"Tables: {result.Tables.Count}, rows {rows:N0}, size {sizeMb:N0} MB");
        output.WriteLine($"  with schema in SysSchema: {result.Tables.Count(t => t.HasSchema)}, lookups: {result.Tables.Count(t => t.IsLookup)}");

        int disabled = result.ForeignKeys.Count(fk => fk.IsDisabled);
        int notTrusted = result.ForeignKeys.Count(fk => fk.IsNotTrusted);
        int cascade = result.ForeignKeys.Count(fk => fk.DeleteAction == "CASCADE");
        int selfRef = result.ForeignKeys.Count(fk => fk.IsSelfReference);
        output.WriteLine($"Foreign keys: {result.ForeignKeys.Count}, disabled {disabled}, not trusted {notTrusted}, cascade {cascade}, self-referencing {selfRef}");

        int onDelete = result.Triggers.Count(t => t.FiresOnDelete);
        int insteadOfDelete = result.Triggers.Count(t => t.FiresOnDelete && t.IsInsteadOf);
        int disabledTriggers = result.Triggers.Count(t => t.IsDisabled);
        output.WriteLine($"Triggers: {result.Triggers.Count}, firing on delete {onDelete}, instead-of-delete {insteadOfDelete}, disabled {disabledTriggers}");

        WriteCoverage(result.GuidColumns, output);

        output.WriteLine($"Polymorphic pairs found by structure: {result.PolymorphicPairs.Count}");
        foreach (var pair in result.PolymorphicPairs.OrderByDescending(p => p.Targets.Sum(t => t.Rows)).Take(20))
        {
            string kind = pair.SchemaColumnHoldsName ? "by schema name" : "by schema identifier";
            string targets = string.Join(", ", pair.Targets.OrderByDescending(t => t.Rows).Take(5).Select(t => t.SchemaName + " " + t.Rows.ToString("N0")));
            output.WriteLine($"  {pair.Table}.{pair.IdColumn} [{pair.SchemaColumn}, {kind}] -> {targets}");
        }
        foreach (var carrier in result.PersonalDataCarriers.OrderByDescending(c => c.Rows).Take(10))
        {
            output.WriteLine($"  PD carrier: {carrier.Table}.{carrier.Column} [{carrier.Reason}] rows {carrier.Rows:N0}");
        }
        output.WriteLine($"PD carriers total: {result.PersonalDataCarriers.Count}");

        var sweep = result.OrphanSweep;
        output.WriteLine($"Orphan sweep: {sweep.ProbedForeignKeys} of {sweep.EnabledForeignKeys} keys probed in {sweep.ProbeSeconds:N2} s, full sweep estimate {sweep.EstimatedTotalSeconds:N1} s");
    }

    private static void WriteCoverage(IReadOnlyList<CleanupGuidColumnInfo> columns, IOutputWriter output)
    {
        var withoutFk = columns.Where(c => c.Resolution != GuidColumnResolution.ForeignKey).ToList();
        var authors = withoutFk.Where(c => AuthorColumns.Contains(c.Column, StringComparer.OrdinalIgnoreCase)).ToList();
        var others = withoutFk.Except(authors).ToList();

        output.WriteLine($"Guid columns: {columns.Count}, covered by foreign keys {columns.Count - withoutFk.Count}, without foreign key {withoutFk.Count}");
        output.WriteLine($"  authors: {Resolved(authors)} of {authors.Count} resolved by SysEntitySchemaReference");
        output.WriteLine($"  others: {Resolved(others)} of {others.Count} resolved by SysEntitySchemaReference");
        output.WriteLine($"  resolved by polymorphic pair: {withoutFk.Count(c => c.Resolution == GuidColumnResolution.PolymorphicPair)}");
        output.WriteLine($"  resolved by author convention only: {withoutFk.Count(c => c.Resolution == GuidColumnResolution.AuthorConvention)}");
        output.WriteLine($"  unresolved: {withoutFk.Count(c => c.Resolution == GuidColumnResolution.Unresolved)}");
    }

    private static int Resolved(List<CleanupGuidColumnInfo> columns)
    {
        return columns.Count(c => c.Resolution == GuidColumnResolution.SchemaReference);
    }

    private static void WriteClassification(IReadOnlyList<CleanupTableClassification> classes, IOutputWriter output)
    {
        output.WriteLine("Classification:");
        foreach (var group in classes.GroupBy(c => c.Class).OrderBy(g => g.Key.ToString()))
        {
            output.WriteLine($"  {group.Key}: {group.Count()}");
        }

        foreach (var group in classes.GroupBy(c => c.Rule).OrderByDescending(g => g.Count()))
        {
            output.WriteLine($"    rule {group.Key}: {group.Count()}");
        }

        foreach (var probe in new[] { "Specification", "SysAdminUnit", "AccountType", "Contact", "SysImage", "SysProcessLog", "SysProcessData", "VwSysProcessFile" })
        {
            var hit = classes.FirstOrDefault(c => string.Equals(c.Table, probe, StringComparison.OrdinalIgnoreCase));
            output.WriteLine(hit is null
                ? $"    probe {probe}: absent"
                : $"    probe {probe}: {hit.Class} [{hit.Rule}] {hit.Reason}");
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
