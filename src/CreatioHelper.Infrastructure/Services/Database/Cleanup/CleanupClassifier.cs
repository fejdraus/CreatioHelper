using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class CleanupClassifier : ICleanupClassifier
{
    private static readonly string[] PlatformPrefixes =
    {
        "QRTZ_",
        "SysAdminUnit",
        "SysSchema",
        "SysPackage",
        "SysEntitySchema",
        "SysWorkspace",
        "SysLic"
    };

    private static readonly string[] StateSeeds =
    {
        "SysUserSession",
        "SysProcessData",
        "SysPrcParameterData",
        "SysPrcCollectionStore",
        "SysProcessElementToDo",
        "SysStartTimerInProcess"
    };

    private static readonly string[] TempMarkers = { "_backup", "_back", "_bac", "_tmp", "_old", "_copy" };
    private static readonly Regex LogNamePattern = new("Log(?![a-z])|Audit(?![a-z])", RegexOptions.Compiled);
    private static readonly Regex DateSuffixPattern = new("_[0-9]{6,8}$|_[0-9]{4}_[0-9]{2}_[0-9]{2}$", RegexOptions.Compiled);
    private static readonly Regex RightsPattern = new("^Sys.*Right$", RegexOptions.Compiled);
    private static readonly Regex ChangeLogPattern = new("^Sys(?<entity>.+)Log$", RegexOptions.Compiled);
    private static readonly string[] ProcessStateTables = { "SysProcessLog", "SysProcessData" };
    private static readonly string[] ProcessStateColumns = { "SysProcessId", "SysProcessDataId" };
    private const string ImageTable = "SysImage";

    internal static bool NamesTheRecord(string column)
    {
        return string.Equals(column, "RecordId", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HoldsRights(string table)
    {
        return RightsPattern.IsMatch(table);
    }

    public IReadOnlyList<CleanupTableClassification> Classify(SchemaIntrospectionResult introspection)
    {
        var tableNames = new HashSet<string>(introspection.Tables.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        var outgoing = introspection.ForeignKeys
            .GroupBy(fk => fk.ParentTable, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(fk => fk.ReferencedTable).ToList(), StringComparer.OrdinalIgnoreCase);
        var incoming = new HashSet<string>(introspection.ForeignKeys.Select(fk => fk.ReferencedTable), StringComparer.OrdinalIgnoreCase);
        var triggered = new HashSet<string>(introspection.Triggers.Select(t => t.Table), StringComparer.OrdinalIgnoreCase);
        var processScoped = new HashSet<string>(
            introspection.GuidColumns
                .Where(c => ProcessStateTables.Contains(c.ReferencedTable ?? string.Empty, StringComparer.OrdinalIgnoreCase))
                .Select(c => c.Table),
            StringComparer.OrdinalIgnoreCase);
        foreach (var fk in introspection.ForeignKeys
            .Where(fk => ProcessStateTables.Contains(fk.ReferencedTable, StringComparer.OrdinalIgnoreCase)))
        {
            processScoped.Add(fk.ParentTable);
        }

        foreach (var column in introspection.GuidColumns
            .Where(c => ProcessStateColumns.Contains(c.Column, StringComparer.OrdinalIgnoreCase)))
        {
            processScoped.Add(column.Table);
        }

        var first = new List<CleanupTableClassification>(introspection.Tables.Count);
        foreach (var table in introspection.Tables)
        {
            first.Add(ClassifyTable(table, introspection, tableNames, outgoing, incoming, triggered, processScoped));
        }

        var byTable = first.ToDictionary(c => c.Table, c => c, StringComparer.OrdinalIgnoreCase);
        var result = new List<CleanupTableClassification>(first.Count);
        foreach (var classification in first)
        {
            if (classification.Class != CleanupTableClass.Config)
            {
                result.Add(classification);
                continue;
            }

            if (!outgoing.TryGetValue(classification.Table, out var targets))
            {
                result.Add(classification);
                continue;
            }

            var businessTargets = targets
                .Where(t => !string.Equals(t, classification.Table, StringComparison.OrdinalIgnoreCase))
                .Where(t => byTable.TryGetValue(t, out var target) && target.Class == CleanupTableClass.Business)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (businessTargets.Count == 0)
            {
                result.Add(classification);
                continue;
            }

            result.Add(classification with
            {
                Rule = "lookup-with-business-refs",
                Reason = "kept as configuration; rows linked to deleted records are removed by closure over " + string.Join(", ", businessTargets.Take(5))
            });
        }

        return result;
    }

    private static CleanupTableClassification ClassifyTable(
        CleanupTableInfo table,
        SchemaIntrospectionResult introspection,
        HashSet<string> tableNames,
        Dictionary<string, List<string>> outgoing,
        HashSet<string> incoming,
        HashSet<string> triggered,
        HashSet<string> processScoped)
    {
        string name = table.Name;

        if (name.EndsWith("Lcz", StringComparison.OrdinalIgnoreCase) || name.EndsWith("LczOld", StringComparison.OrdinalIgnoreCase))
        {
            return new CleanupTableClassification(name, CleanupTableClass.Platform, "localization", "localization table");
        }

        if (HoldsRights(name))
        {
            return new CleanupTableClassification(name, CleanupTableClass.Platform, "rights", "record or operation permission table");
        }

        if (StateSeeds.Any(seed => string.Equals(name, seed, StringComparison.OrdinalIgnoreCase)))
        {
            return new CleanupTableClassification(name, CleanupTableClass.State, "state-seed", "process engine payload or live session state, listed explicitly because no reference in metadata points at the process log");
        }

        if (PlatformPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return new CleanupTableClassification(name, CleanupTableClass.Platform, "platform-seed", "administration, metadata, licensing or scheduler subsystem");
        }

        bool temporaryName = TempMarkers.Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase)) || DateSuffixPattern.IsMatch(name);
        if (!table.HasSchema && table.MentionedInModules && (temporaryName || !LogNamePattern.IsMatch(name)))
        {
            return new CleanupTableClassification(name, CleanupTableClass.Platform, "service-table-in-modules", "no entity schema, but the name is used by a stored module");
        }

        if (table.IsLookup)
        {
            return new CleanupTableClassification(name, CleanupTableClass.Config, "lookup", "descends from BaseLookup, which the platform itself declares in SysSchema: a word in the name cannot outweigh that, and a lookup serving a log is still a lookup");
        }

        var changeLog = ChangeLogPattern.Match(name);
        if (changeLog.Success && tableNames.Contains(changeLog.Groups["entity"].Value))
        {
            return new CleanupTableClassification(name, CleanupTableClass.Log, "change-log", "change log of " + changeLog.Groups["entity"].Value);
        }

        if (LogNamePattern.IsMatch(name))
        {
            return new CleanupTableClassification(name, CleanupTableClass.Log, "log-by-name", "the name carries Log or Audit as a whole word");
        }

        if (!table.HasSchema)
        {
            if (TempMarkers.Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase)) || DateSuffixPattern.IsMatch(name))
            {
                return new CleanupTableClassification(name, CleanupTableClass.Unknown, "temp-or-backup", "the name marks a temporary or backup copy and no stored module uses it; created " + table.CreatedOn.ToString("yyyy-MM-dd"));
            }

            bool linked = outgoing.ContainsKey(name) || incoming.Contains(name) || triggered.Contains(name);
            if (!linked)
            {
                return new CleanupTableClassification(name, CleanupTableClass.Unknown, "leftover-candidate", "no entity schema, no foreign keys, no triggers, not used by modules; created " + table.CreatedOn.ToString("yyyy-MM-dd"));
            }

            return new CleanupTableClassification(name, CleanupTableClass.Unknown, "no-schema-with-links", "no entity schema, but foreign keys or triggers exist");
        }

        if (string.Equals(name, ImageTable, StringComparison.OrdinalIgnoreCase))
        {
            var images = introspection.Images;
            return new CleanupTableClassification(
                name,
                CleanupTableClass.Unknown,
                "mixed-reference-sources",
                $"rows come from different sources: {images.BoundToPackages} bound to packages, {images.ReferencedByForeignKeys} referenced by foreign keys, {images.WithoutAnyReference} without any foreign key reference");
        }

        if (processScoped.Contains(name))
        {
            return new CleanupTableClassification(name, CleanupTableClass.State, "process-scoped", "a column of this table points at a process instance, by a reference to " + string.Join(" or ", ProcessStateTables) + " or by a column named " + string.Join(" or ", ProcessStateColumns));
        }



        return new CleanupTableClassification(name, CleanupTableClass.Business, "entity-default", "entity schema that is neither lookup, log, state nor platform");
    }
}
