using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class CleanupPlanner : ICleanupPlanner
{
    private static int StepPhase(CleanupPlanStep step)
    {
        return step.Action switch
        {
            CleanupAction.CollectUnusedBlobs => 0,
            CleanupAction.ReverseGarbageCollect
                or CleanupAction.CollectOwnedRows or CleanupAction.CollectOwnedHolderRows => 3,
            CleanupAction.SetNull or CleanupAction.ClearOrphanReference
                or CleanupAction.RepointToSupervisor or CleanupAction.RepointOrphanAuthor => 1,
            _ => 2
        };
    }

    private const string SystemTablePrefix = "Sys";
    private const string AccountTable = "Account";
    private const string ImageStoreTable = "SysImage";

    private static Dictionary<string, CleanupTableOverride> ApplyProductProfile(
        SchemaIntrospectionResult introspection,
        IReadOnlyDictionary<string, CleanupTableOverride> owner,
        HashSet<string> tableNames,
        List<string> warnings)
    {
        var decisions = new Dictionary<string, CleanupTableOverride>(owner, StringComparer.OrdinalIgnoreCase);
        if (introspection.ProductProfile is null)
        {
            return decisions;
        }

        int applied = 0;
        int overridden = 0;
        foreach (var entry in introspection.ProductProfile.Entries)
        {
            if (!tableNames.Contains(entry.Table))
            {
                continue;
            }

            if (owner.TryGetValue(entry.Table, out var chosen) && chosen.Action != CleanupOverrideAction.Auto)
            {
                if (chosen.Action != entry.Action)
                {
                    overridden++;
                }

                continue;
            }

            decisions[entry.Table] = new CleanupTableOverride(
                entry.Table,
                null,
                entry.Action,
                owner.TryGetValue(entry.Table, out var carried) ? carried.RowFilter : null);
            applied++;
        }

        warnings.Add($"profile '{introspection.ProductProfile.Product} {introspection.ProductProfile.Version}' decided {applied} table(s) that ship with the product; the owner decided {overridden} of them differently and the owner wins");
        return decisions;
    }

    private static bool HasDecision(IReadOnlyDictionary<string, CleanupTableOverride> overrides, string table)
    {
        return overrides.TryGetValue(table, out var found) && found.Action != CleanupOverrideAction.Auto;
    }

    private static Dictionary<string, CleanupOverrideAction> InheritLocalizationDecisions(
        HashSet<string> tableNames,
        IReadOnlyDictionary<string, CleanupTableOverride> overrides,
        List<string> warnings)
    {
        var inherited = new Dictionary<string, CleanupOverrideAction>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in tableNames)
        {
            if (!IsSystemTable(name) || HasDecision(overrides, name))
            {
                continue;
            }

            string? source = ResolveLocalizationSource(name, tableNames);
            if (source is null)
            {
                continue;
            }

            if (HasDecision(overrides, source))
            {
                inherited[name] = overrides[source].Action;
                continue;
            }

            if (!IsSystemTable(source))
            {
                inherited[name] = CleanupOverrideAction.Clean;
            }
        }

        if (inherited.Count > 0)
        {
            warnings.Add($"{inherited.Count} localization table(s) follow the table they translate instead of the Sys rule, so the owner decides once for both: " + string.Join(", ", inherited.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Take(5)));
        }

        return inherited;
    }

    private static string? ResolveLocalizationSource(string name, HashSet<string> tableNames)
    {
        string trimmed;
        if (name.EndsWith("LczOld", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = name[..^"LczOld".Length];
        }
        else if (name.EndsWith("Lcz", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = name[..^"Lcz".Length];
        }
        else
        {
            return null;
        }

        if (trimmed.Length == 0)
        {
            return null;
        }

        if (tableNames.Contains(trimmed))
        {
            return trimmed;
        }

        if (trimmed.StartsWith(SystemTablePrefix, StringComparison.OrdinalIgnoreCase))
        {
            string withoutPrefix = trimmed[SystemTablePrefix.Length..];
            if (withoutPrefix.Length > 0 && tableNames.Contains(withoutPrefix))
            {
                return withoutPrefix;
            }
        }

        return null;
    }

    private static bool IsSystemTable(string table)
    {
        return table.StartsWith(SystemTablePrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCleanableByClass(CleanupTableClassification? classification)
    {
        if (classification is null)
        {
            return false;
        }

        return classification.Class is CleanupTableClass.Log or CleanupTableClass.State
            || (classification.Class == CleanupTableClass.Platform && classification.Rule == "rights");
    }

    private static readonly string[] AuthorColumns = { "CreatedById", "ModifiedById" };
    private const string AdminUnitTable = "SysAdminUnit";
    private const string AdminUnitTypeColumn = "SysAdminUnitTypeValue";
    private static readonly string[] RemovableUserTypes = ["4", "5"];
    private static readonly Regex GuardPattern = new(@"(RAISERROR|THROW)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public CleanupPlan BuildPlan(
        SchemaIntrospectionResult introspection,
        IReadOnlyList<CleanupTableClassification> classes,
        CleanupProfile profile,
        IProgress<double>? progress)
    {
        var engine = introspection.Engine ?? CleanupEngineCapabilities.Unknown;
        var repointTargets = profile.RepointTargets is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(profile.RepointTargets, StringComparer.OrdinalIgnoreCase);
        var missingRepointTargets = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        bool anyAccountIsKept = profile.KeepIds.TryGetValue(AccountTable, out var keptAccounts) && keptAccounts.Count > 0;

        bool HasReplacement(string parentTable)
        {
            return CleanupExecutor.RepointTarget(profile, parentTable) is not null || CleanupKeepProtection.ParentHasReplacement(parentTable, anyAccountIsKept);
        }

        CleanupAction KeepReferenceAction(string parentTable)
        {
            if (repointTargets.ContainsKey(parentTable) || CleanupKeepProtection.HasBuiltInTarget(parentTable))
            {
                return CleanupAction.RepointToSupervisor;
            }

            if (profile.KeepIds.TryGetValue(parentTable, out var keptIds) && keptIds.Count > 0)
            {
                missingRepointTargets.Add(parentTable);
            }

            return CleanupAction.SetNull;
        }

        string KeepReferenceOutcome(string parentTable)
        {
            return KeepReferenceAction(parentTable) == CleanupAction.RepointToSupervisor
                ? repointTargets.ContainsKey(parentTable)
                    ? $"its reference to the deleted record is moved to the {parentTable} record chosen as the target"
                    : "its reference to the deleted record is moved to Supervisor"
                : "only its reference to the deleted record is cleared";
        }

        var classByTable = classes.ToDictionary(c => c.Table, c => c, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in profile.Overrides)
        {
            if (!classByTable.TryGetValue(pair.Key, out var current))
            {
                continue;
            }
            if (pair.Value.Class is not null && pair.Value.Class != current.Class)
            {
                classByTable[pair.Key] = current with
                {
                    Class = pair.Value.Class.Value,
                    Rule = "owner-override",
                    Reason = $"class set by the owner in the table override file, the classifier said {current.Class} by rule {current.Rule}"
                };
            }
        }

        var guardNames = GuardsOf(introspection);
        var guardedColumns = guardNames.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var warnings = new List<string>();
        var allTableNames = new HashSet<string>(introspection.Tables.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        var decisions = ApplyProductProfile(introspection, profile.Overrides, allTableNames, warnings);
        var inheritedByLocalization = InheritLocalizationDecisions(allTableNames, decisions, warnings);
        var keptTables = new HashSet<string>(
            decisions.Where(p => p.Value.Action == CleanupOverrideAction.Keep).Select(p => p.Key)
                .Concat(inheritedByLocalization.Where(p => p.Value == CleanupOverrideAction.Keep).Select(p => p.Key)),
            StringComparer.OrdinalIgnoreCase);
        var declaredLogs = new HashSet<string>(profile.DeclaredLogTables ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var allowedSystemTables = new HashSet<string>(
            decisions
                .Where(p => p.Value.Action is CleanupOverrideAction.Clean or CleanupOverrideAction.Empty)
                .Select(p => p.Key)
                .Concat(inheritedByLocalization
                    .Where(p => p.Value is CleanupOverrideAction.Clean or CleanupOverrideAction.Empty)
                    .Select(p => p.Key))
                .Concat(profile.EmptyLogTables
                    ? declaredLogs.Where(t => !keptTables.Contains(t))
                    : Enumerable.Empty<string>()),
            StringComparer.OrdinalIgnoreCase);
        var classLookup = classes.ToDictionary(c => c.Table, c => c, StringComparer.OrdinalIgnoreCase);
        var systemTables = introspection.Tables
            .Select(t => t.Name)
            .Where(IsSystemTable)
            .ToList();
        var protectedTables = new List<string>();
        var cleanableSystemTables = new List<string>();
        var systemProtected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in systemTables)
        {
            bool allowedByName = allowedSystemTables.Contains(name);
            bool allowedByClass = IsCleanableByClass(classLookup.TryGetValue(name, out var cls) ? cls : null);
            if (allowedByName || allowedByClass)
            {
                cleanableSystemTables.Add(name);
                continue;
            }

            protectedTables.Add(name);
            systemProtected.Add(name);
        }

        var conflicting = allowedSystemTables
            .Where(n => keptTables.Contains(n))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (conflicting.Count > 0)
        {
            throw new InvalidOperationException($"{conflicting.Count} table(s) are listed both as kept and as allowed to be cleaned, so the plan cannot be built: {string.Join(", ", conflicting)}");
        }

        warnings.Add($"system tables: {protectedTables.Count} are never touched because their name starts with Sys, {cleanableSystemTables.Count} are cleaned because they hold logs, process state or rights, or because the owner allowed them by name");
        var forcedEmpty = new HashSet<string>(
            decisions.Where(p => p.Value.Action == CleanupOverrideAction.Empty).Select(p => p.Key)
                .Concat(inheritedByLocalization.Where(p => p.Value == CleanupOverrideAction.Empty).Select(p => p.Key)),
            StringComparer.OrdinalIgnoreCase);
        var tableByName = introspection.Tables.ToDictionary(t => t.Name, t => t, StringComparer.OrdinalIgnoreCase);
        var knownColumns = new HashSet<string>(
            introspection.GuidColumns.Select(c => c.Table + "." + c.Column),
            StringComparer.OrdinalIgnoreCase);
        progress?.Report(10);
        var edges = BuildEdges(introspection, knownColumns, out int skippedEdges, out int byNameEdges);
        var triggerLinks = BuildTriggerLinks(introspection, tableByName, knownColumns);
        edges.AddRange(triggerLinks.Forward);
        var edgesByParent = edges
            .GroupBy(e => e.ParentTable, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var stopEdges = new List<string>();
        var accepted = new List<string>();
        var rejected = new List<string>();
        var sectionByTable = introspection.Sections.ToDictionary(s => s.Table, s => s, StringComparer.OrdinalIgnoreCase);

        foreach (var root in profile.Roots)
        {
            if (!tableByName.ContainsKey(root))
            {
                rejected.Add($"{root}: no such table in this database");
                continue;
            }

            if (keptTables.Contains(root))
            {
                rejected.Add($"{root}: the owner decided to keep this table whole, so it cannot be a root at the same time");
                continue;
            }

            if (!classByTable.TryGetValue(root, out var rootClass))
            {
                rejected.Add($"{root}: not classified");
                continue;
            }

            bool isSection = sectionByTable.TryGetValue(root, out var rootSection);
            if (rootClass.Class != CleanupTableClass.Business && !isSection)
            {
                rejected.Add($"{root}: classified as {rootClass.Class} by rule {rootClass.Rule} and it is not registered as a section, only business tables and sections may be roots");
                continue;
            }

            if (rootClass.Class != CleanupTableClass.Business)
            {
                warnings.Add($"{root}: classified as {rootClass.Class} by rule {rootClass.Rule}, but SysModule registers it as the section {string.Join(", ", rootSection!.Captions)}, which the owner chose as a root, so the registration decides");
            }

            accepted.Add(root);
        }

        var wholesaleClasses = new List<CleanupTableClass>();
        if (profile.EmptyLogTables)
        {
            wholesaleClasses.Add(CleanupTableClass.Log);
        }
        if (profile.EmptyStateTables)
        {
            wholesaleClasses.Add(CleanupTableClass.State);
        }

        var logTables = classByTable.Values
            .Where(c => wholesaleClasses.Contains(c.Class)
                || forcedEmpty.Contains(c.Table)
                || (profile.EmptyLogTables && declaredLogs.Contains(c.Table)))
            .Where(c => !keptTables.Contains(c.Table) && !systemProtected.Contains(c.Table))
            .Select(c => c.Table)
            .Where(t => tableByName.TryGetValue(t, out var info) && info.Rows > 0)
            .ToList();

        var protectedSelfReference = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var orphanRoots = new List<PendingStep>();
        var clearSteps = new List<PendingStep>();
        if (profile.CollectOrphans)
        {
            var seenOrphan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var edge in edges.Where(edge => !keptTables.Contains(edge.ChildTable)))
            {
                if (AuthorColumns.Contains(edge.ChildColumn, StringComparer.OrdinalIgnoreCase))
                {
                    var authorFix = new PendingStep(edge.ChildTable, edge.ChildColumn, edge.ParentTable, CleanupAction.RepointOrphanAuthor,
                        "the author of this row does not exist, often deleted long before this run, so the author is moved to Supervisor");
                    if (!IsGuarded(guardedColumns, authorFix))
                    {
                        clearSteps.Add(authorFix);
                    }
                    continue;
                }

                if (string.Equals(edge.ChildTable, edge.ParentTable, StringComparison.OrdinalIgnoreCase)
                    || systemProtected.Contains(edge.ChildTable)
                    || accepted.Contains(edge.ChildTable, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!tableByName.TryGetValue(edge.ChildTable, out var childInfo) || childInfo.Rows == 0 || !childInfo.HasIdColumn)
                {
                    continue;
                }
                if (!tableByName.ContainsKey(edge.ParentTable))
                {
                    continue;
                }

                var orphanClass = classByTable.TryGetValue(edge.ChildTable, out var oc) ? oc : null;
                if (orphanClass is null || orphanClass.Class == CleanupTableClass.Config)
                {
                    continue;
                }
                bool orphanParentIsBusiness = classByTable.TryGetValue(edge.ParentTable, out var orphanParentClass)
                    && orphanParentClass.Class == CleanupTableClass.Business;
                if (orphanClass.Class == CleanupTableClass.Platform
                    && orphanClass.Rule is not ("rights" or "localization")
                    && !orphanParentIsBusiness)
                {
                    continue;
                }
                if (!seenOrphan.Add(edge.ChildTable + "." + edge.ChildColumn + "|" + (edge.FilterValue ?? string.Empty)))
                {
                    continue;
                }

                bool targetIsRoot = accepted.Contains(edge.ParentTable, StringComparer.OrdinalIgnoreCase);
                var filters = string.Equals(edge.ChildColumn, "ContactId", StringComparison.OrdinalIgnoreCase)
                    ? FiltersOf(edge)
                    : [(edge.FilterColumn, edge.FilterValue)];
                bool rowIsAnEntity = tableByName.TryGetValue(edge.ChildTable, out var entityInfo) && entityInfo.HasSchema && entityInfo.HasOwnContent;
                if (edge.IsNullable && !targetIsRoot && rowIsAnEntity && edge.FilterColumn is null)
                {
                    foreach (var (filterColumn, filterValue) in filters)
                    {
                        clearSteps.Add(new PendingStep(edge.ChildTable, edge.ChildColumn, edge.ParentTable, CleanupAction.ClearOrphanReference,
                            "the reference points at a record that does not exist, but the column allows null and the target is not a root of the profile, so only the reference is cleared",
                            filterColumn, filterValue));
                    }
                    continue;
                }

                string orphanReason;
                if (edge.FilterColumn is not null)
                {
                    orphanReason = "the row points at a record that does not exist through a reference that carries its target in " + edge.FilterColumn
                        + ": clearing it would leave a row naming a target it can no longer identify, so the row is deleted rather than cleared";
                }
                else if (rowIsAnEntity)
                {
                    orphanReason = "the row points at a record that does not exist: garbage left by earlier deletions, not linked to this run";
                }
                else
                {
                    orphanReason = "the row points at a record that does not exist and this table is not an entity of the system, so the row has no meaning without the reference and is deleted rather than cleared";
                }

                foreach (var (filterColumn, filterValue) in filters)
                {
                    orphanRoots.Add(new PendingStep(edge.ChildTable, edge.ChildColumn, edge.ParentTable, CleanupAction.DeleteOrphans,
                        orphanReason,
                        filterColumn, filterValue));
                }
            }
        }

        var deleteSet = new HashSet<string>(
            accepted.Concat(logTables).Concat(orphanRoots.Select(o => o.Table)),
            StringComparer.OrdinalIgnoreCase);
        var depth = deleteSet.ToDictionary(r => r, _ => 0, StringComparer.OrdinalIgnoreCase);
        var linkSteps = new List<PendingStep>();
        var repointSteps = new List<PendingStep>();
        var keepSteps = new List<PendingStep>();
        var reverseSteps = new List<PendingStep>();
        var keptRights = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(deleteSet.OrderBy(t => t, StringComparer.OrdinalIgnoreCase));
        int authorStops = 0;

        bool IsAnEntryOfALookup(ReferenceEdge edge)
        {
            return tableByName.TryGetValue(edge.ChildTable, out var child) && child.IsLookup && !accepted.Contains(edge.ParentTable, StringComparer.OrdinalIgnoreCase);
        }

        bool IsARowOfThePlatform(ReferenceEdge edge)
        {
            return classByTable.TryGetValue(edge.ChildTable, out var child)
                && child.Class == CleanupTableClass.Platform
                && child.Rule is not ("rights" or "localization")
                && !(classByTable.TryGetValue(edge.ParentTable, out var above) && above.Class == CleanupTableClass.Business);
        }

        bool HasOwnContent(string table)
        {
            return tableByName.TryGetValue(table, out var info) && info.HasOwnContent;
        }

        bool IsDataOfItsParent(ReferenceEdge edge)
        {
            return !AuthorColumns.Contains(edge.ChildColumn, StringComparer.OrdinalIgnoreCase)
                && !string.Equals(edge.ChildTable, edge.ParentTable, StringComparison.OrdinalIgnoreCase)
                && (!systemProtected.Contains(edge.ChildTable) || keptTables.Contains(edge.ChildTable))
                && !IsAnEntryOfALookup(edge)
                && !(IsARowOfThePlatform(edge) && (!IsEnforced(edge) || (edge.IsNullable && HasOwnContent(edge.ChildTable))));
        }

        while (queue.Count > 0)
        {
            string parent = queue.Dequeue();
            if (!edgesByParent.TryGetValue(parent, out var incoming))
            {
                continue;
            }

            foreach (var edge in incoming)
            {
                if (AuthorColumns.Contains(edge.ChildColumn, StringComparer.OrdinalIgnoreCase))
                {
                    authorStops++;
                    repointSteps.Add(new PendingStep(edge.ChildTable, edge.ChildColumn, parent, CleanupAction.RepointToSupervisor,
                        "author reference: surviving rows keep a valid author instead of being deleted"));
                    continue;
                }

                if (string.Equals(edge.ChildTable, parent, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isRightOnTheRecord = CleanupClassifier.NamesTheRecord(edge.ChildColumn)
                    && classByTable.TryGetValue(edge.ChildTable, out var rightsClass)
                    && rightsClass is { Class: CleanupTableClass.Platform, Rule: "rights" };
                if (isRightOnTheRecord && keptTables.Contains(edge.ChildTable))
                {
                    keptRights.Add(edge.ChildTable);
                }
                else if (keptTables.Contains(edge.ChildTable))
                {
                    stopEdges.Add($"{edge.ChildTable}.{edge.ChildColumn} -> {parent}: the owner marked this table as data to keep");
                    if (edge.IsNullable || HasReplacement(parent))
                    {
                        keepSteps.Add(new PendingStep(edge.ChildTable, edge.ChildColumn, parent, KeepReferenceAction(parent),
                            $"the owner keeps this table, so the row survives and {KeepReferenceOutcome(parent)}",
                            edge.FilterColumn, edge.FilterValue));
                        continue;
                    }

                    continue;
                }

                if (systemProtected.Contains(edge.ChildTable))
                {
                    stopEdges.Add($"{edge.ChildTable}.{edge.ChildColumn} -> {parent}: a system table keeps its rows, so only the reference to the deleted record is cleared");
                    if (edge.IsNullable)
                    {
                        keepSteps.Add(new PendingStep(edge.ChildTable, edge.ChildColumn, parent, KeepReferenceAction(parent),
                            $"a system table is never emptied by this tool, so the row survives and {KeepReferenceOutcome(parent)}"));
                    }
                    continue;
                }

                var childClass = classByTable.TryGetValue(edge.ChildTable, out var found) ? found : null;
                if (IsAnEntryOfALookup(edge))
                {
                    stopEdges.Add($"{edge.ChildTable}.{edge.ChildColumn} -> {parent}: a lookup is entered only from a root of the cleanup, and {parent} is not one, so the entry stays and only the reference is cleared");
                    if (edge.IsNullable)
                    {
                        keepSteps.Add(new PendingStep(edge.ChildTable, edge.ChildColumn, parent, KeepReferenceAction(parent),
                            $"a lookup descends from BaseLookup and is configuration, not data: it is emptied only through a root of the cleanup, so the entry survives {parent} and {KeepReferenceOutcome(parent)}"));
                    }
                    continue;
                }
                if (childClass is not null && IsARowOfThePlatform(edge))
                {
                    if (!IsEnforced(edge))
                    {
                        stopEdges.Add($"{edge.ChildTable}.{edge.ChildColumn} -> {parent}: platform table by rule {childClass.Rule}, and no enabled foreign key holds the reference, so the rows are left alone");
                        continue;
                    }

                    if (edge.IsNullable && HasOwnContent(edge.ChildTable))
                    {
                        stopEdges.Add($"{edge.ChildTable}.{edge.ChildColumn} -> {parent}: platform table by rule {childClass.Rule}, the row has content of its own so it stays and only the reference is cleared");
                        keepSteps.Add(new PendingStep(edge.ChildTable, edge.ChildColumn, parent, KeepReferenceAction(parent),
                            $"platform table by rule {childClass.Rule}: the row has content of its own, so it stays and {KeepReferenceOutcome(parent)}"));
                        continue;
                    }

                    if (edge.IsNullable)
                    {
                        warnings.Add($"{edge.ChildTable} has no content of its own beyond references, so its rows pointing at deleted records are deleted rather than cleared");
                    }

                    warnings.Add($"{edge.ChildTable}.{edge.ChildColumn} points at {parent} through an enabled foreign key that forbids null, so rows of this platform table ({childClass.Rule}) are deleted even though the table is platform");
                }

                if (string.Equals(edge.ChildTable, AdminUnitTable, StringComparison.OrdinalIgnoreCase) && edge.IsNullable)
                {
                    foreach (string userType in RemovableUserTypes)
                    {
                        linkSteps.Add(new PendingStep(edge.ChildTable, edge.ChildColumn, parent, CleanupAction.DeleteLinkedRows,
                            "a user exists because of its contact, so the user row goes with it; roles and organisational units are kept",
                            AdminUnitTypeColumn, userType));
                    }
                    keepSteps.Add(new PendingStep(edge.ChildTable, edge.ChildColumn, parent, KeepReferenceAction(parent),
                        $"roles and organisational units survive the deletion of the record they pointed at, {KeepReferenceOutcome(parent)}"));
                    if (deleteSet.Add(edge.ChildTable))
                    {
                        depth[edge.ChildTable] = depth.TryGetValue(parent, out var adminDepth) ? adminDepth + 1 : 1;
                        queue.Enqueue(edge.ChildTable);
                    }
                    continue;
                }

                linkSteps.Add(new PendingStep(edge.ChildTable, edge.ChildColumn, parent, CleanupAction.DeleteLinkedRows,
                    isRightOnTheRecord && keptTables.Contains(edge.ChildTable)
                        ? "the owner keeps this table, but rights on a deleted record go with it; every other row stays"
                        : BuildLinkReason(edge, childClass),
                    edge.FilterColumn, edge.FilterValue));

                if (edge.IsNullable
                    && !isRightOnTheRecord
                    && profile.KeepIds.TryGetValue(edge.ChildTable, out var survivingRows)
                    && survivingRows.Count > 0)
                {
                    keepSteps.Add(new PendingStep(edge.ChildTable, edge.ChildColumn, parent, KeepReferenceAction(parent),
                        $"the owner keeps records of {edge.ChildTable}, so such a row survives the deletion of the record it pointed at and {KeepReferenceOutcome(parent)}",
                        edge.FilterColumn, edge.FilterValue));
                }

                if (deleteSet.Add(edge.ChildTable))
                {
                    depth[edge.ChildTable] = depth.TryGetValue(parent, out var parentDepth) ? parentDepth + 1 : 1;
                    queue.Enqueue(edge.ChildTable);
                }
            }
        }

        if (keptRights.Count > 0)
        {
            warnings.Add($"{keptRights.Count} table(s) of access rights are marked to keep: only rights on deleted records are deleted from them, every other row stays: " + string.Join(", ", keptRights.Take(10)));
        }

        var ownedSteps = new List<PendingStep>();
        foreach (var owned in introspection.ProductProfile?.OwnedReferences ?? new List<CleanupProfileOwnedReference>())
        {
            if (!deleteSet.Contains(owned.Table) || deleteSet.Contains(owned.Target))
            {
                continue;
            }

            if (keptTables.Contains(owned.Target) || !tableByName.TryGetValue(owned.Target, out var ownedInfo) || ownedInfo.Rows == 0)
            {
                continue;
            }

            if (!edges.Any(edge => string.Equals(edge.ChildTable, owned.Table, StringComparison.OrdinalIgnoreCase)
                && string.Equals(edge.ChildColumn, owned.Column, StringComparison.OrdinalIgnoreCase)
                && string.Equals(edge.ParentTable, owned.Target, StringComparison.OrdinalIgnoreCase)))
            {
                warnings.Add($"the profile owns {owned.Target} through {owned.Table}.{owned.Column}, but this database has no such reference, so the rule is skipped");
                continue;
            }

            foreach (var holder in edges
                .Where(edge => string.Equals(edge.ParentTable, owned.Target, StringComparison.OrdinalIgnoreCase))
                .Where(edge => !string.Equals(edge.ChildTable, owned.Target, StringComparison.OrdinalIgnoreCase))
                .Where(edge => !string.Equals(edge.ChildTable, owned.Table, StringComparison.OrdinalIgnoreCase))
                .GroupBy(edge => edge.ChildTable + "." + edge.ChildColumn, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderBy(edge => edge.ChildTable + "." + edge.ChildColumn, StringComparer.OrdinalIgnoreCase))
            {
                ownedSteps.Add(new PendingStep(holder.ChildTable, holder.ChildColumn, owned.Target, CleanupAction.CollectOwnedHolderRows,
                    $"{holder.ChildTable}.{holder.ChildColumn} points at the {owned.Target} rows that go with their owner, so these rows go first"));
            }

            ownedSteps.Add(new PendingStep(owned.Target, owned.Column, owned.Table, CleanupAction.CollectOwnedRows, owned.Reason));
        }

        foreach (var reverse in triggerLinks.Reverse)
        {
            if (!deleteSet.Contains(reverse.ParentTable) || deleteSet.Contains(reverse.Target))
            {
                continue;
            }
            reverseSteps.Add(new PendingStep(reverse.Target, reverse.Column, reverse.ParentTable, CleanupAction.ReverseGarbageCollect,
                $"trigger {reverse.Trigger} removes rows of {reverse.Target} pointed at by {reverse.ParentTable}.{reverse.Column} without asking who else points at them, so the trigger is held back while {reverse.ParentTable} is deleted and this step collects the rows nobody else holds",
                null,
                null,
                reverse.Trigger));
        }

        if (profile.UnusedBlobMinBytes > 0)
        {
            foreach (var store in introspection.BlobStores)
            {
                if (!tableByName.TryGetValue(store, out var storeInfo) || storeInfo.Rows == 0)
                {
                    continue;
                }

                if (string.Equals(store, ImageStoreTable, StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"{store} is left to the steps built from the delete triggers: an image belongs to the row that points at it, and the application can also name one from its own code, so size and HasRef are not enough to call it unused");
                    continue;
                }

                reverseSteps.Add(new PendingStep(store, null, null, CleanupAction.CollectUnusedBlobs,
                    $"rows of {store} larger than {profile.UnusedBlobMinBytes:N0} bytes that no enabled foreign key holds and that the platform itself marks as unreferenced through HasRef: a stored file of that size is uploaded content, not a shipped icon"));
            }
        }

        var dataLinks = LinksDownToThePlan(edges.Where(IsDataOfItsParent), deleteSet, tableByName, SeedsOfKeptData(profile, decisions));
        var namingLinks = edges
            .Where(edge => deleteSet.Contains(edge.ParentTable) && (guardNames.ContainsKey(edge.ChildTable + "." + edge.ChildColumn) || (!edge.IsNullable && !HasReplacement(edge.ParentTable))))
            .Where(edge => !(CleanupClassifier.NamesTheRecord(edge.ChildColumn) && classByTable.TryGetValue(edge.ChildTable, out var named) && named is { Class: CleanupTableClass.Platform, Rule: "rights" }))
            .Select(edge => new CleanupDataLink(edge.ChildTable, edge.ChildColumn, edge.ParentTable, edge.FilterColumn, edge.FilterValue))
            .Distinct()
            .ToList();
        var naming = Reach(
            keptTables.Concat(SeedsOfKeptData(profile, decisions)).Concat(dataLinks.Select(link => link.Table)),
            namingLinks.ToLookup(link => link.Table, link => link.ParentTable, StringComparer.OrdinalIgnoreCase));
        namingLinks = namingLinks.Where(link => naming.Contains(link.Table)).ToList();
        foreach (var link in namingLinks.Where(link => !string.Equals(link.Table, link.ParentTable, StringComparison.OrdinalIgnoreCase)))
        {
            warnings.Add($"records of {link.ParentTable} that kept rows of {link.Table} point at stay too, without their data: {WhyTheLinkStays(link, guardNames)}. A dry run says how many");
        }

        if (triggerLinks.Unparsed.Count > 0)
        {
            warnings.Add($"{triggerLinks.Unparsed.Count} delete trigger(s) delete from another table in a shape this planner does not parse, so their rows are not covered: {string.Join(", ", triggerLinks.Unparsed.Take(5))}");
        }
        progress?.Report(45);
        var order = TopologicalOrder(deleteSet, edges, warnings, out var cycleBreaks);
        var steps = new List<CleanupPlanStep>();
        int number = 1;

        foreach (var step in reverseSteps)
        {
            steps.Add(Materialize(number++, step, tableByName, classByTable, depth, protectedSelfReference));
        }

        foreach (var step in ownedSteps)
        {
            steps.Add(Materialize(number++, step, tableByName, classByTable, depth, protectedSelfReference));
        }

        foreach (var step in keepSteps.GroupBy(s => s.Table + "." + s.Column + "<-" + s.ParentTable, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
        {
            if (IsGuarded(guardedColumns, step))
            {
                warnings.Add($"{step.Table}.{step.Column} is protected by trigger {guardNames[step.Table + "." + step.Column]}: the reference is left as it is");
                continue;
            }
            steps.Add(Materialize(number++, step, tableByName, classByTable, depth, protectedSelfReference));
        }

        var selfEdges = edges
            .Where(e => string.Equals(e.ChildTable, e.ParentTable, StringComparison.OrdinalIgnoreCase))
            .Where(e => e.FromForeignKey && (!e.IsDisabled || e.IsNullable))
            .GroupBy(e => e.ChildTable + "." + e.ChildColumn, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .GroupBy(e => e.ChildTable, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var table in order)
        {
            if (selfEdges.TryGetValue(table, out var loops))
            {
                foreach (var loop in loops)
                {
                    if (!loop.IsNullable)
                    {
                        protectedSelfReference[loop.ChildTable] = loop.ChildColumn;
                        warnings.Add($"{loop.ChildTable}.{loop.ChildColumn} points at the same table and forbids null: the rows of this table that go are deleted from the leaves of the hierarchy up");
                        continue;
                    }
                    var selfStep = new PendingStep(loop.ChildTable, loop.ChildColumn, loop.ChildTable, KeepReferenceAction(loop.ChildTable),
                        $"the column points at the same table: rows that survive keep a valid reference, so {KeepReferenceOutcome(loop.ChildTable)}");
                    if (IsGuarded(guardedColumns, selfStep))
                    {
                        protectedSelfReference[selfStep.Table] = selfStep.Column!;
                        warnings.Add($"{selfStep.Table}.{selfStep.Column} is protected by trigger {guardNames[selfStep.Table + "." + selfStep.Column]}: the self reference cannot be cleared, so the rows of this table that go are deleted from the leaves of the hierarchy up");
                        continue;
                    }
                    steps.Add(Materialize(number++, selfStep, tableByName, classByTable, depth, protectedSelfReference));
                }
            }

            if (cycleBreaks.TryGetValue(table, out var breaking))
            {
                foreach (var edge in breaking)
                {
                    var breakStep = new PendingStep(edge.ChildTable, edge.ChildColumn, table, KeepReferenceAction(table),
                        $"cycle broken: {edge.ChildTable}.{edge.ChildColumn} points at {table}, which is deleted earlier, so before that a row that stays is let go: {KeepReferenceOutcome(table)}",
                        edge.FilterColumn, edge.FilterValue);
                    if (IsGuarded(guardedColumns, breakStep))
                    {
                        warnings.Add($"{breakStep.Table}.{breakStep.Column} is protected by trigger {guardNames[breakStep.Table + "." + breakStep.Column]}: the cycle cannot be broken by clearing it");
                        continue;
                    }
                    steps.Add(Materialize(number++, breakStep, tableByName, classByTable, depth, protectedSelfReference));
                }
            }

            foreach (var step in orphanRoots.Where(s => string.Equals(s.Table, table, StringComparison.OrdinalIgnoreCase)))
            {
                steps.Add(Materialize(number++, step, tableByName, classByTable, depth, protectedSelfReference));
            }

            foreach (var step in linkSteps.Where(s => string.Equals(s.Table, table, StringComparison.OrdinalIgnoreCase)))
            {
                steps.Add(Materialize(number++, step, tableByName, classByTable, depth, protectedSelfReference));
            }

            if (protectedSelfReference.ContainsKey(table))
            {
                foreach (var edge in edges.Where(e => string.Equals(e.ChildTable, table, StringComparison.OrdinalIgnoreCase))
                    .Where(e => e.IsNullable && !string.Equals(e.ChildTable, e.ParentTable, StringComparison.OrdinalIgnoreCase))
                    .Where(e => deleteSet.Contains(e.ParentTable))
                    .GroupBy(e => e.ChildColumn, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First()))
                {
                    bool isAuthor = AuthorColumns.Contains(edge.ChildColumn, StringComparer.OrdinalIgnoreCase);
                    var clearStep = new PendingStep(table, edge.ChildColumn, edge.ParentTable,
                        isAuthor ? CleanupAction.RepointToSupervisor : KeepReferenceAction(edge.ParentTable),
                        isAuthor
                            ? "this row survives because it is a parent in a hierarchy the platform protects, so its author is moved to Supervisor"
                            : $"this row could not be deleted because it is a parent in a hierarchy the platform protects, so {KeepReferenceOutcome(edge.ParentTable)}");
                    if (IsGuarded(guardedColumns, clearStep))
                    {
                        continue;
                    }
                    steps.Add(Materialize(number++, clearStep, tableByName, classByTable, depth, protectedSelfReference));
                }
            }

            if (string.Equals(table, AdminUnitTable, StringComparison.OrdinalIgnoreCase) && profile.KeepIds.ContainsKey(table) && !keptTables.Contains(table))
            {
                foreach (string userType in RemovableUserTypes)
                {
                    var userStep = new PendingStep(table, null, null, CleanupAction.DeleteAllRows,
                        "every user except the ones the owner listed: accounts of deleted contacts and accounts that nothing in the configuration points at",
                        AdminUnitTypeColumn, userType);
                    steps.Add(Materialize(number++, userStep, tableByName, classByTable, depth, protectedSelfReference));
                }
            }

            if (accepted.Contains(table, StringComparer.OrdinalIgnoreCase) || logTables.Contains(table, StringComparer.OrdinalIgnoreCase))
            {
                string why = accepted.Contains(table, StringComparer.OrdinalIgnoreCase)
                    ? "root of the profile: every row except the keep list"
                    : forcedEmpty.Contains(table)
                        ? "the owner marked this table to be emptied whole in the table override file"
                        : "the profile empties this class whole: journals and the state of process instances are not traced to a record";
                var rootStep = new PendingStep(table, null, null, CleanupAction.DeleteAllRows, why);
                steps.Add(Materialize(number++, rootStep, tableByName, classByTable, depth, protectedSelfReference));
            }
        }

        progress?.Report(70);
        foreach (var step in clearSteps.GroupBy(s => s.Table + "." + s.Column + "|" + (s.FilterValue ?? string.Empty), StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
        {
            if (IsGuarded(guardedColumns, step))
            {
                warnings.Add($"{step.Table}.{step.Column} is protected by trigger {guardNames[step.Table + "." + step.Column]}: the reference is left as it is, clearing it would be rolled back by the platform");
                continue;
            }
            steps.Add(Materialize(number++, step, tableByName, classByTable, depth, protectedSelfReference));
        }

        foreach (var step in repointSteps.GroupBy(s => s.Table + "." + s.Column, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
        {
            if (IsGuarded(guardedColumns, step))
            {
                continue;
            }

            var authorStep = deleteSet.Contains(step.Table)
                ? step with { Reason = "rows of this table that survive the deletion keep a valid author: the reference is moved to Supervisor before the deletes, so no key can hold a delete back" }
                : step;
            steps.Add(Materialize(number++, authorStep, tableByName, classByTable, depth, protectedSelfReference));
        }

        var changedLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        steps = steps
            .OrderBy(StepPhase)
            .Where(step => step.Action is not (CleanupAction.SetNull or CleanupAction.RepointToSupervisor)
                || changedLinks.Add($"{step.Table}.{step.Column}>{step.ParentTable}|{step.FilterValue}"))
            .Select((step, index) => step with { Order = index + 1 })
            .ToList();
        number = steps.Count + 1;

        var journalTables = new HashSet<string>(
            classByTable.Values.Where(c => c.Class == CleanupTableClass.Log).Select(c => c.Table),
            StringComparer.OrdinalIgnoreCase);
        if (journalTables.Count > 0)
        {
            var sweepUp = steps
                .Where(step => journalTables.Contains(step.Table))
                .Where(step => step.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows or CleanupAction.DeleteOrphans)
                .GroupBy(step => step.Table + "|" + step.Action + "|" + (step.Column ?? string.Empty), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
            if (sweepUp.Count > 0)
            {
                foreach (var step in sweepUp)
                {
                    steps.Add(step with
                    {
                        Order = number++,
                        Reason = "a second pass over a journal table, after every delete and repoint: its own triggers write a new row for each of them, and those rows reuse the identifier of the record they describe, so the first pass cannot have removed them"
                    });
                }
                warnings.Add($"{sweepUp.Count} journal step(s) over {sweepUp.Select(s => s.Table).Distinct(StringComparer.OrdinalIgnoreCase).Count()} table(s) are repeated at the end of the plan: the first pass keeps the order the foreign keys require, the second removes what the triggers wrote afterwards");
            }
        }

        var covered = CleanupCoveredKeys.Of(steps);
        var compositeKeys = introspection.ForeignKeys
            .GroupBy(fk => fk.ParentTable + "|" + fk.Name, StringComparer.OrdinalIgnoreCase)
            .Where(columns => columns.Count() > 1)
            .Select(columns => columns.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var uncovered = new List<string>();
        var notChecked = new List<string>();
        foreach (var edge in edges)
        {
            if (!edge.FromForeignKey || edge.IsDisabled)
            {
                continue;
            }
            if (!deleteSet.Contains(edge.ParentTable) || string.Equals(edge.ChildTable, edge.ParentTable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (covered.Contains(CleanupCoveredKeys.Key(edge.ChildTable, edge.ChildColumn, edge.ParentTable)))
            {
                continue;
            }
            var refusing = introspection.ForeignKeys
                .Where(fk => !fk.IsDisabled
                    && string.Equals(fk.DeleteAction, "NO_ACTION", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(fk.ParentTable, edge.ChildTable, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(fk.ParentColumn, edge.ChildColumn, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(fk.ReferencedTable, edge.ParentTable, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (refusing.Count == 0)
            {
                continue;
            }
            string named = $"{edge.ChildTable}.{edge.ChildColumn} -> {edge.ParentTable}";
            if (refusing.Any(fk => !compositeKeys.Contains(fk.ParentTable + "|" + fk.Name)))
            {
                uncovered.Add(named);
            }
            else
            {
                notChecked.Add(named);
            }
        }

        if (uncovered.Count > 0)
        {
            warnings.Add($"{uncovered.Count:N0} enabled foreign key(s) point at records this run deletes and no step of the plan covers them. The run checks them against the data before anything is deleted: if rows that stay point at records that go, nothing is deleted and the run is refused with {CleanupRunStatus.KeyBlocksDelete}: {string.Join("; ", uncovered.Take(10))}");
        }

        if (notChecked.Count > 0)
        {
            warnings.Add($"WARNING: {notChecked.Count:N0} enabled foreign key column(s) point at records this run deletes and no step of the plan covers them, and they are not checked before the run because the key has several columns: if rows that stay point at records that go, the server refuses the delete during the run and the run stops halfway. Keep the records these rows point at, or mark the tables these rows are in to be cleaned, then build the plan again: {string.Join("; ", notChecked.Take(10))}");
        }

        var ambiguous = steps
            .Where(s => s.Action == CleanupAction.DeleteLinkedRows && s.UsesStaging)
            .Select(s => s.Table)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(t => tableByName.TryGetValue(t, out var info) && info.HasIdColumn && !info.HasUniqueId)
            .ToList();
        if (ambiguous.Count > 0)
        {
            warnings.Add($"{ambiguous.Count} table(s) in the plan have an Id column that is not unique, so a scoped delete by Id also removes rows that share the same Id: {string.Join(", ", ambiguous.Take(8))}");
        }

        int updateTriggers = introspection.Triggers.Count(t => !t.IsDisabled && t.FiresOnUpdate);
        warnings.Add($"guard triggers protect {guardedColumns.Count} column(s) from being updated out of {updateTriggers} enabled update triggers: {string.Join(", ", guardedColumns.Take(10))}");

        var inGraph = new HashSet<string>(
            steps.Where(s => s.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteOrphans or CleanupAction.DeleteAllRows)
                .Select(s => s.Table),
            StringComparer.OrdinalIgnoreCase);

        var unclassified = classByTable.Values
            .Where(c => c.Class == CleanupTableClass.Unknown)
            .Where(c => !IsDecided(decisions, c))
            .Where(c => tableByName.TryGetValue(c.Table, out var info) && info.Rows > 0)
            .OrderByDescending(c => tableByName[c.Table].Rows)
            .ToList();

        var cleanedByLinks = unclassified.Where(c => inGraph.Contains(c.Table)).ToList();
        var awaitingDecision = unclassified.Where(c => !inGraph.Contains(c.Table)).ToList();

        if (cleanedByLinks.Count > 0)
        {
            long linkedRows = cleanedByLinks.Sum(c => tableByName[c.Table].Rows);
            warnings.Add($"{cleanedByLinks.Count} table(s) holding {linkedRows:N0} rows have no entity schema, so their class is unknown, but they take part in the reference graph and are already cleaned through it. Their class only decides whether they are emptied whole, and they are not: "
                + string.Join(", ", cleanedByLinks.Take(8).Select(c => $"{c.Table} ({tableByName[c.Table].Rows:N0})")));
        }

        if (awaitingDecision.Count > 0)
        {
            long rows = awaitingDecision.Sum(c => tableByName[c.Table].Rows);
            warnings.Add($"DECISION NEEDED: {awaitingDecision.Count} table(s) holding {rows:N0} rows are not classified, nothing in the database refers to them, and they are left untouched. Set Class or Action for them in the table override file: "
                + string.Join(", ", awaitingDecision.Take(10).Select(c => $"{c.Table} ({tableByName[c.Table].Rows:N0}, {c.Rule})")));
        }

        var deletedTables = new HashSet<string>(
            steps.Where(step => step.Action is CleanupAction.DeleteLinkedRows or CleanupAction.DeleteAllRows or CleanupAction.DeleteOrphans)
                .Select(step => step.Table),
            StringComparer.OrdinalIgnoreCase);
        var outOfReach = classByTable.Values
            .Where(c => c.Class == CleanupTableClass.Business)
            .Where(c => !deletedTables.Contains(c.Table))
            .Where(c => !IsDecided(decisions, c))
            .Where(c => tableByName.TryGetValue(c.Table, out var info) && info.Rows > 0)
            .OrderByDescending(c => tableByName[c.Table].Rows)
            .ToList();
        if (outOfReach.Count > 0)
        {
            long rows = outOfReach.Sum(c => tableByName[c.Table].Rows);
            warnings.Add($"DECISION NEEDED: {outOfReach.Count} table(s) holding {rows:N0} rows carry business data the closure never reaches: nothing links them to the roots, so no step deletes them and they survive whole. Their author columns were repointed, which is why the plan still shows work against them. Decide each in the table override file: "
                + string.Join(", ", outOfReach.Take(10).Select(c => $"{c.Table} ({tableByName[c.Table].Rows:N0})")));
        }

        if (byNameEdges > 0)
        {
            warnings.Add($"{byNameEdges} reference(s) are taken from the column name alone: there is no foreign key and no metadata for them, so steps built on these are a guess and are marked as such in their reason");
        }

        if (skippedEdges > 0)
        {
            warnings.Add($"{skippedEdges} foreign key(s) are outside the plan because they do not join on a guid Id column: the identity server tables use integer keys and the scheduler uses composite string keys");
        }

        warnings.Add($"author references stopped the closure {authorStops} times; without that stop every table carrying CreatedById would enter the plan");
        var unresolved = introspection.GuidColumns.Count(c => c.Resolution == GuidColumnResolution.Unresolved);
        if (unresolved > 0)
        {
            warnings.Add($"{unresolved} guid columns have no resolved target: rows referenced only through them stay unreachable for the plan");
        }

        var filtered = ApplyRowFilters(steps, profile, decisions, keptTables, namingLinks, tableByName, warnings);
        var triggerDecisions = BuildTriggerDecisions(introspection, filtered, warnings);
        if (!anyAccountIsKept)
        {
            warnings.Add("no account is kept, so a row that must point at an account has nothing to be moved to: such rows are deleted with their account, and where such a row is kept, the account it names stays too, without its data");
        }
        warnings.Add($"the plan is built for {engine.Describe()}");
        foreach (var tool in CleanupToolCatalog.Tools)
        {
            warnings.Add($"cleanup tool {tool.Name}: {tool.Requirements}. Cost: {tool.Cost}");
        }
        if (CleanupToolCatalog.WhyUnsupported(engine) is { } unsupported)
        {
            warnings.Add($"cleanup tools unavailable: {unsupported}");
        }

        return new CleanupPlan(
            introspection.Database,
            profile.Name,
            DateTimeOffset.Now,
            introspection.SchemaFingerprint,
            accepted,
            rejected,
            filtered,
            triggerDecisions,
            warnings,
            stopEdges.Distinct().Take(200).ToList(),
            missingRepointTargets.ToList(),
            dataLinks,
            keptTables.ToList(),
            namingLinks);
    }

    private static List<CleanupPlanStep> ApplyRowFilters(
        List<CleanupPlanStep> steps,
        CleanupProfile profile,
        IReadOnlyDictionary<string, CleanupTableOverride> decided,
        HashSet<string> keptTables,
        List<CleanupDataLink> namingLinks,
        IReadOnlyDictionary<string, CleanupTableInfo> tableByName,
        List<string> warnings)
    {
        var decisions = decided.Where(pair => !keptTables.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        if (!decided.Values.Any(decision => decision.RowFilter is { IsSet: true }))
        {
            return steps;
        }

        var limitCarriers = new HashSet<string>(
            steps.Where(step => step.Action == CleanupAction.DeleteAllRows
                && step.UsesStaging
                && tableByName.TryGetValue(step.Table, out var carrier)
                && carrier.HasUniqueId)
                .Select(step => step.Table),
            StringComparer.OrdinalIgnoreCase);
        var dateCarriers = new HashSet<string>(
            steps.Where(step => step.UsesStaging
                && step.Action is CleanupAction.DeleteAllRows or CleanupAction.DeleteLinkedRows or CleanupAction.DeleteOrphans)
                .Select(step => step.Table),
            StringComparer.OrdinalIgnoreCase);
        var losingData = new HashSet<string>(
            profile.KeepRecordDropDataIds.Where(pair => pair.Value.Count > 0).Select(pair => pair.Key)
                .Concat(namingLinks.Select(link => link.ParentTable))
                .Concat(dateCarriers.Where(table => ResolveRowFilter(table, decisions, tableByName, new SortedSet<string>(StringComparer.OrdinalIgnoreCase)) is { HoldsRowsBack: true, DropData: true })),
            StringComparer.OrdinalIgnoreCase);
        bool SharesTheLimit(CleanupPlanStep step)
        {
            return step is { Action: CleanupAction.DeleteLinkedRows, UsesStaging: true, ParentTable: not null }
                && losingData.Contains(step.ParentTable)
                && tableByName.TryGetValue(step.Table, out var child)
                && child.HasUniqueId;
        }

        limitCarriers.UnionWith(steps.Where(SharesTheLimit).Select(step => step.Table));
        var effective = new Dictionary<string, CleanupRowFilter?>(StringComparer.OrdinalIgnoreCase);
        var withoutColumn = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var outOfScope = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var unfilterable = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var beyondTheCondition = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<CleanupPlanStep>(steps.Count);
        foreach (var step in steps)
        {
            if (TakesRowsOfItsOwn(step.Action) && RequestedRowFilter(step.Table, decided) is not null)
            {
                beyondTheCondition.Add(step.Table);
            }

            if (DeletesRows(step.Action) && RequestedRowFilter(step.Table, decisions) is { } asked)
            {
                if (!dateCarriers.Contains(step.Table) && (asked.HoldsRowsBack || asked.HasLimit))
                {
                    unfilterable.Add(step.Table);
                }

                if (asked.HoldsRowsBack && !(tableByName.TryGetValue(step.Table, out var reach) && reach.HasCreatedOnColumn))
                {
                    withoutColumn.Add(step.Table);
                }
            }

            if (!effective.TryGetValue(step.Table, out var filter))
            {
                filter = dateCarriers.Contains(step.Table)
                    ? ResolveRowFilter(step.Table, decisions, tableByName, withoutColumn)
                    : null;
                if (filter is not null && filter.HasLimit && !limitCarriers.Contains(step.Table))
                {
                    outOfScope.Add(step.Table);
                    var withoutLimit = filter with { MaxRows = null };
                    filter = withoutLimit.IsSet ? withoutLimit : null;
                }

                effective[step.Table] = filter;
            }

            bool hasColumn = tableByName.TryGetValue(step.Table, out var info) && info.HasCreatedOnColumn;
            var stepFilter = filter;
            if (stepFilter is not null
                && stepFilter.HasLimit
                && !(step.Action == CleanupAction.DeleteAllRows && limitCarriers.Contains(step.Table))
                && !SharesTheLimit(step))
            {
                var cascade = stepFilter with { MaxRows = null };
                stepFilter = cascade.IsSet ? cascade : null;
            }

            result.Add(stepFilter is null ? step : step with { RowFilter = stepFilter, HasCreatedOnColumn = hasColumn });
        }

        if (beyondTheCondition.Count > 0)
        {
            throw new InvalidOperationException(
                $"the plan cannot be built with this row condition: {beyondTheCondition.Count} table(s) also lose rows the plan picks by its own rules, such as files no record holds and rows owned by deleted records, and those rules cannot tell the dates apart, so rows outside the condition would go. Take the condition off these tables, or keep them out of the plan by deciding them as kept: "
                + string.Join(", ", beyondTheCondition.Take(10)));
        }

        if (withoutColumn.Count > 0)
        {
            warnings.Add($"the condition by date or by the newest rows does not reach {withoutColumn.Count} table(s) the plan deletes from because they have no CreatedOn column, so every row of theirs the plan reaches goes: "
                + string.Join(", ", withoutColumn.Take(10)));
        }

        if (unfilterable.Count > 0)
        {
            throw new InvalidOperationException(
                $"the plan cannot be built with this row condition: {unfilterable.Count} table(s) the plan deletes have no Id column, so their rows go by one statement that cannot tell the dates apart. Leaving them out would strand rows that point at deleted records and the server would refuse those deletes. Take the condition off these tables, or keep them out of the plan by deciding them as kept: "
                + string.Join(", ", unfilterable.Take(10)));
        }

        if (outOfScope.Count > 0)
        {
            warnings.Add($"a row limit reaches {outOfScope.Count} table(s) the plan does not empty whole, and the limit is dropped there: rows of these tables go because the record they belong to goes, so there is no selection to limit. A date condition still holds on them. A limit works on a table the plan empties whole, and on the rows of records that stay without their data: "
                + string.Join(", ", outOfScope.Take(10)));
        }

        return result;
    }

    private static bool DeletesRows(CleanupAction action)
    {
        return action is CleanupAction.DeleteAllRows or CleanupAction.DeleteLinkedRows or CleanupAction.DeleteOrphans;
    }

    private static bool TakesRowsOfItsOwn(CleanupAction action)
    {
        return action is CleanupAction.CollectOwnedRows
            or CleanupAction.CollectOwnedHolderRows
            or CleanupAction.ReverseGarbageCollect
            or CleanupAction.CollectUnusedBlobs;
    }

    private static CleanupRowFilter? RequestedRowFilter(
        string table,
        IReadOnlyDictionary<string, CleanupTableOverride> decisions)
    {
        return decisions.TryGetValue(table, out var decision) && decision.RowFilter is { IsSet: true } filter ? filter : null;
    }

    private static CleanupRowFilter? ResolveRowFilter(
        string table,
        IReadOnlyDictionary<string, CleanupTableOverride> decisions,
        IReadOnlyDictionary<string, CleanupTableInfo> tableByName,
        SortedSet<string> withoutColumn)
    {
        var chosen = RequestedRowFilter(table, decisions);
        if (chosen is null)
        {
            return null;
        }

        bool hasColumn = tableByName.TryGetValue(table, out var info) && info.HasCreatedOnColumn;
        if (chosen.HoldsRowsBack && !hasColumn)
        {
            withoutColumn.Add(table);
            var withoutDate = chosen with { DateOperator = CleanupDateOperator.None, Date = null, KeepNewest = null };
            return withoutDate.IsEmpty ? null : withoutDate;
        }

        return chosen;
    }

    private static IReadOnlyList<(string? Column, string? Value)> FiltersOf(ReferenceEdge edge)
    {
        return string.Equals(edge.ChildTable, AdminUnitTable, StringComparison.OrdinalIgnoreCase) && edge.IsNullable
            ? RemovableUserTypes.Select(userType => ((string?)AdminUnitTypeColumn, (string?)userType)).ToList()
            : [(edge.FilterColumn, edge.FilterValue)];
    }

    private static HashSet<string> SeedsOfKeptData(CleanupProfile profile, IReadOnlyDictionary<string, CleanupTableOverride> decisions)
    {
        return profile.KeepIds.Where(pair => pair.Value.Count > 0).Select(pair => pair.Key)
            .Concat(decisions.Values.Where(decision => decision.RowFilter is { HoldsRowsBack: true }).Select(decision => decision.Table))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static List<CleanupDataLink> LinksDownToThePlan(
        IEnumerable<ReferenceEdge> edges,
        HashSet<string> deleteSet,
        Dictionary<string, CleanupTableInfo> tableByName,
        HashSet<string> seeds)
    {
        bool HasId(string table)
        {
            return tableByName.TryGetValue(table, out var info) && info.HasIdColumn;
        }

        var links = edges
            .Where(edge => HasId(edge.ParentTable) && (HasId(edge.ChildTable) || deleteSet.Contains(edge.ChildTable)))
            .SelectMany(edge => FiltersOf(edge).Select(filter => new CleanupDataLink(edge.ChildTable, edge.ChildColumn, edge.ParentTable, filter.Column, filter.Value)))
            .Distinct()
            .ToList();
        var leading = Reach(deleteSet, links.ToLookup(link => link.Table, link => link.ParentTable, StringComparer.OrdinalIgnoreCase));
        var holding = Reach(seeds, links.ToLookup(link => link.ParentTable, link => link.Table, StringComparer.OrdinalIgnoreCase));
        return links.Where(link => leading.Contains(link.Table) && holding.Contains(link.ParentTable)).ToList();
    }

    private static HashSet<string> Reach(IEnumerable<string> from, ILookup<string, string> next)
    {
        var reached = new HashSet<string>(from, StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(reached);
        while (queue.Count > 0)
        {
            foreach (string table in next[queue.Dequeue()].Where(reached.Add))
            {
                queue.Enqueue(table);
            }
        }

        return reached;
    }

    internal static string WhyTheLinkStays(CleanupDataLink link, IReadOnlyDictionary<string, string> guards)
    {
        string column = link.Table + "." + link.Column;
        return guards.TryGetValue(column, out string? trigger)
            ? $"trigger {trigger} does not let {column} be changed"
            : $"{column} cannot be empty and no record of {link.ParentTable} is kept and marked as the target, which would let the references move to it";
    }

    internal static HashSet<string> NullableColumns(SchemaIntrospectionResult introspection)
    {
        return introspection.ForeignKeys
            .Where(key => key.IsParentColumnNullable)
            .Select(key => key.ParentTable + "." + key.ParentColumn)
            .Concat(introspection.GuidColumns.Where(column => column.IsNullable).Select(column => column.Table + "." + column.Column))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string BuildLinkReason(ReferenceEdge edge, CleanupTableClassification? childClass)
    {
        string origin = edge.FromForeignKey
            ? (edge.IsDisabled ? "foreign key, disabled" : "foreign key")
            : edge.ByNameConvention
                ? "reference guessed from the column name, there is no foreign key and no metadata for it"
                : edge.FilterColumn is not null
                    ? $"polymorphic reference, rows where {edge.FilterColumn} names this schema"
                    : "reference from platform metadata";
        string cls = childClass is null ? "unclassified" : childClass.Class.ToString().ToLowerInvariant();
        return $"{cls} child linked by {origin}; rows pointing at deleted parents go with them";
    }

    private static bool IsDecided(IReadOnlyDictionary<string, CleanupTableOverride> decisions, CleanupTableClassification classification)
    {
        if (!decisions.TryGetValue(classification.Table, out var over))
        {
            return false;
        }
        return over.Action != CleanupOverrideAction.Auto
            || (over.Class is not null && over.Class != classification.Class);
    }

    internal static Dictionary<string, string> GuardsOf(SchemaIntrospectionResult introspection)
    {
        var guards = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var trigger in introspection.Triggers)
        {
            if (trigger.IsDisabled || !trigger.FiresOnUpdate)
            {
                continue;
            }
            if (!trigger.Definition.Contains("RAISERROR", StringComparison.OrdinalIgnoreCase)
                && !trigger.Definition.Contains("THROW", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            foreach (var column in introspection.GuidColumns.Where(c => string.Equals(c.Table, trigger.Table, StringComparison.OrdinalIgnoreCase)))
            {
                if (trigger.Definition.Contains(column.Column, StringComparison.OrdinalIgnoreCase))
                {
                    guards[column.Table + "." + column.Column] = trigger.Name;
                }
            }
        }

        return guards;
    }

    private static bool IsEnforced(ReferenceEdge edge)
    {
        return edge.FromForeignKey && !edge.IsDisabled;
    }

    private static bool IsGuarded(HashSet<string> guarded, PendingStep step)
    {
        return step.Action is CleanupAction.SetNull or CleanupAction.ClearOrphanReference or CleanupAction.RepointToSupervisor
            && step.Column is not null
            && guarded.Contains(step.Table + "." + step.Column);
    }

    private static CleanupPlanStep Materialize(
        int number,
        PendingStep step,
        Dictionary<string, CleanupTableInfo> tableByName,
        Dictionary<string, CleanupTableClassification> classByTable,
        Dictionary<string, int> depth,
        Dictionary<string, string> protectedSelf)
    {
        var info = tableByName.TryGetValue(step.Table, out var table) ? table : null;
        var cls = classByTable.TryGetValue(step.Table, out var found) ? found.Class : CleanupTableClass.Unknown;
        long rows = info?.Rows ?? 0;
        double sizeMb = info?.SizeMb ?? 0;
        var strategy = CleanupTableEmptier.PlannedWay(step.Action);
        int tableDepth = depth.TryGetValue(step.Table, out var d) ? d : 0;
        bool usesStaging = info?.HasIdColumn ?? false;
        return new CleanupPlanStep(
            number,
            step.Table,
            cls,
            step.Action,
            strategy,
            step.Column,
            step.ParentTable,
            rows,
            sizeMb,
            tableDepth,
            usesStaging,
            step.FilterColumn,
            step.FilterValue,
            protectedSelf.TryGetValue(step.Table, out var selfColumn) ? selfColumn : null,
            step.Reason + "; " + strategy.Describe() + (usesStaging ? string.Empty : "; the table has no Id column, so the rows that go are found by their links"),
            step.Trigger);
    }

    private static List<CleanupTriggerDecision> BuildTriggerDecisions(
        SchemaIntrospectionResult introspection,
        IReadOnlyList<CleanupPlanStep> steps,
        List<string> warnings)
    {
        var decisions = new List<CleanupTriggerDecision>();
        var tables = steps.Where(step => CleanupSurvivors.DecidesWhatGoes(step.Action)).Select(step => step.Table).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var trigger in introspection.Triggers.Where(t => t.FiresOnDelete && tables.Contains(t.Table)))
        {
            var body = CleanupTriggerSql.Read(trigger.Definition);
            var targets = body.Links.Select(link => link.Table).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            if (trigger.IsInsteadOf)
            {
                decisions.Add(new CleanupTriggerDecision(trigger.Name, trigger.Table, !trigger.IsDisabled, true, false,
                    "never disable: an instead-of trigger performs the delete itself, disabling it silently leaves children behind",
                    string.Join(", ", targets)));
                continue;
            }

            if (trigger.IsDisabled)
            {
                decisions.Add(new CleanupTriggerDecision(trigger.Name, trigger.Table, false, false, false,
                    "already disabled on this database: its action must not be reproduced, otherwise the plan would do what the database never did",
                    string.Empty));
                continue;
            }

            if (body.Refusal is not null)
            {
                decisions.Add(new CleanupTriggerDecision(trigger.Name, trigger.Table, true, false, false,
                    "never disable: " + body.Refusal,
                    string.Empty));
                continue;
            }

            var missing = body.Links.Where(link => !CleanupTriggerSql.Covers(trigger, link, steps))
                .Select(link => $"{link.Table}.{link.Column} <- {trigger.Table}").ToList();
            if (missing.Count > 0)
            {
                decisions.Add(new CleanupTriggerDecision(trigger.Name, trigger.Table, true, false, false,
                    "disabling refused: no replacing step covers " + string.Join(", ", missing),
                    string.Empty));
                continue;
            }

            decisions.Add(new CleanupTriggerDecision(trigger.Name, trigger.Table, true, false, true,
                "every DELETE predicate is covered by the same column and parent link in this plan",
                string.Join(", ", targets)));
        }

        int readable = decisions.Count(d => d.MayBeDisabled);
        warnings.Add($"{decisions.Count} delete triggers sit on tables of this plan, {readable} of them may be disabled under the rule, the rest must stay enabled");
        return decisions;
    }

    private static List<string> TopologicalOrder(
        HashSet<string> deleteSet,
        List<ReferenceEdge> edges,
        List<string> warnings,
        out Dictionary<string, List<ReferenceEdge>> cycleBreaks)
    {
        cycleBreaks = new Dictionary<string, List<ReferenceEdge>>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in deleteSet)
        {
            dependents[table] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            inDegree[table] = 0;
        }

        foreach (var edge in edges)
        {
            if (!deleteSet.Contains(edge.ChildTable) || !deleteSet.Contains(edge.ParentTable))
            {
                continue;
            }
            if (string.Equals(edge.ChildTable, edge.ParentTable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (dependents[edge.ChildTable].Add(edge.ParentTable))
            {
                inDegree[edge.ParentTable]++;
            }
        }

        var ready = new Queue<string>(inDegree.Where(p => p.Value == 0).Select(p => p.Key).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        var order = new List<string>();
        var remaining = new HashSet<string>(deleteSet, StringComparer.OrdinalIgnoreCase);

        while (remaining.Count > 0)
        {
            while (ready.Count > 0)
            {
                string table = ready.Dequeue();
                if (!remaining.Remove(table))
                {
                    continue;
                }
                order.Add(table);
                foreach (var parent in dependents[table].OrderBy(t => t, StringComparer.OrdinalIgnoreCase))
                {
                    if (!remaining.Contains(parent))
                    {
                        continue;
                    }
                    inDegree[parent]--;
                    if (inDegree[parent] == 0)
                    {
                        ready.Enqueue(parent);
                    }
                }
            }

            if (remaining.Count == 0)
            {
                break;
            }

            string broken = remaining.OrderBy(t => inDegree[t]).ThenBy(t => t, StringComparer.OrdinalIgnoreCase).First();
            var blocking = edges
                .Where(e => string.Equals(e.ParentTable, broken, StringComparison.OrdinalIgnoreCase))
                .Where(e => remaining.Contains(e.ChildTable) && !string.Equals(e.ChildTable, broken, StringComparison.OrdinalIgnoreCase))
                .GroupBy(e => e.ChildTable + "." + e.ChildColumn, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
            var nullable = blocking.Where(e => e.IsNullable).ToList();
            var mandatory = blocking.Where(e => !e.IsNullable).ToList();
            if (nullable.Count > 0)
            {
                cycleBreaks[broken] = nullable;
            }

            if (mandatory.Count > 0)
            {
                warnings.Add($"reference cycle at {broken} cannot be cleared for {mandatory.Count} reference(s) that forbid null ({string.Join(", ", mandatory.Take(3).Select(e => e.ChildTable + "." + e.ChildColumn))}): those child rows have to be deleted in the same statement as the parent");
            }
            else
            {
                warnings.Add($"reference cycle at {broken} broken by clearing {nullable.Count} nullable reference(s) before the delete");
            }

            ready.Enqueue(broken);
        }

        return order;
    }

    private static TriggerLinks BuildTriggerLinks(
        SchemaIntrospectionResult introspection,
        Dictionary<string, CleanupTableInfo> tableByName,
        HashSet<string> knownColumns)
    {
        var forward = new List<ReferenceEdge>();
        var reverse = new List<ReverseLink>();
        var unparsed = new List<string>();
        var nullable = NullableColumns(introspection);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var trigger in introspection.Triggers.Where(t => t.FiresOnDelete))
        {
            var body = CleanupTriggerSql.Read(trigger.Definition);
            if (body.Refusal is not null && body.HasDelete)
            {
                unparsed.Add(trigger.Name + ": " + body.Refusal);
            }
            foreach (var link in body.Links)
            {
                string target = link.Table;
                string column = link.Column;
                if (!tableByName.ContainsKey(target) || string.Equals(target, trigger.Table, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string holder = link.Reverse ? trigger.Table : target;
                if ((!link.Reverse && string.Equals(column, "Id", StringComparison.OrdinalIgnoreCase))
                    || !knownColumns.Contains(holder + "." + column))
                {
                    unparsed.Add(trigger.Name + " -> " + holder + "." + column + " (not a known reference column)");
                    continue;
                }
                if (!link.Reverse && seen.Add("f:" + target + "." + column + "->" + trigger.Table))
                {
                    forward.Add(new ReferenceEdge(target, column, trigger.Table, nullable.Contains(target + "." + column), false, false));
                }
                if (link.Reverse && seen.Add("r:" + target + "<-" + trigger.Table + "." + column))
                {
                    reverse.Add(new ReverseLink(target, column, trigger.Table, trigger.Name));
                }
            }
        }

        return new TriggerLinks(forward, reverse, unparsed);
    }

    private static List<ReferenceEdge> BuildEdges(
        SchemaIntrospectionResult introspection,
        HashSet<string> knownColumns,
        out int skipped,
        out int byName)
    {
        skipped = 0;
        byName = 0;
        var edges = new List<ReferenceEdge>();
        var nullable = NullableColumns(introspection);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fk in introspection.ForeignKeys)
        {
            if (!string.Equals(fk.ReferencedColumn, "Id", StringComparison.OrdinalIgnoreCase)
                || !knownColumns.Contains(fk.ParentTable + "." + fk.ParentColumn))
            {
                skipped++;
                continue;
            }

            string key = fk.ParentTable + "." + fk.ParentColumn + "->" + fk.ReferencedTable;
            if (!seen.Add(key))
            {
                continue;
            }
            edges.Add(new ReferenceEdge(fk.ParentTable, fk.ParentColumn, fk.ReferencedTable, fk.IsParentColumnNullable, true, fk.IsDisabled));
        }

        foreach (var pair in introspection.PolymorphicPairs)
        {
            foreach (var target in pair.Targets)
            {
                string discriminator = pair.SchemaColumnHoldsName ? target.SchemaName : target.SchemaUId;
                string key = pair.Table + "." + pair.IdColumn + "[" + discriminator + "]->" + target.SchemaName;
                if (!seen.Add(key))
                {
                    continue;
                }
                edges.Add(new ReferenceEdge(pair.Table, pair.IdColumn, target.SchemaName, nullable.Contains(pair.Table + "." + pair.IdColumn), false, false, pair.SchemaColumn, discriminator));
            }
        }

        var tableNames = new HashSet<string>(introspection.Tables.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        var withId = new HashSet<string>(introspection.Tables.Where(t => t.HasIdColumn).Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var column in introspection.GuidColumns)
        {
            if (column.Resolution != GuidColumnResolution.Unresolved
                || !column.Column.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string candidate = column.Column[..^2];
            if (candidate.Length == 0
                || !tableNames.Contains(candidate)
                || !withId.Contains(candidate)
                || string.Equals(candidate, column.Table, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string nameKey = column.Table + "." + column.Column + "->" + candidate;
            if (!seen.Add(nameKey))
            {
                continue;
            }
            edges.Add(new ReferenceEdge(column.Table, column.Column, candidate, column.IsNullable, false, false, null, null, true));
            byName++;
        }

        foreach (var column in introspection.GuidColumns)
        {
            if (column.Resolution is GuidColumnResolution.ForeignKey or GuidColumnResolution.Unresolved or GuidColumnResolution.PolymorphicPair)
            {
                continue;
            }
            if (column.ReferencedTable is null)
            {
                continue;
            }
            string key = column.Table + "." + column.Column + "->" + column.ReferencedTable;
            if (!seen.Add(key))
            {
                continue;
            }
            edges.Add(new ReferenceEdge(column.Table, column.Column, column.ReferencedTable, column.IsNullable, false, false));
        }

        return edges;
    }

    private sealed record ReverseLink(string Target, string Column, string ParentTable, string Trigger);

    private sealed record TriggerLinks(List<ReferenceEdge> Forward, List<ReverseLink> Reverse, List<string> Unparsed);

    private sealed record ReferenceEdge(
        string ChildTable,
        string ChildColumn,
        string ParentTable,
        bool IsNullable,
        bool FromForeignKey,
        bool IsDisabled,
        string? FilterColumn = null,
        string? FilterValue = null,
        bool ByNameConvention = false);

    private sealed record PendingStep(
        string Table,
        string? Column,
        string? ParentTable,
        CleanupAction Action,
        string Reason,
        string? FilterColumn = null,
        string? FilterValue = null,
        string? Trigger = null);
}
