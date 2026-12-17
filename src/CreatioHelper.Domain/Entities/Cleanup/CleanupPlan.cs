using System;
using System.Collections.Generic;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupPlan(
    string Database,
    string ProfileName,
    DateTimeOffset CreatedAt,
    string SchemaFingerprint,
    IReadOnlyList<string> AcceptedRoots,
    IReadOnlyList<string> RejectedRoots,
    IReadOnlyList<CleanupPlanStep> Steps,
    IReadOnlyList<CleanupTriggerDecision> TriggerDecisions,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> StopEdges,
    IReadOnlyList<string>? MissingRepointTargets = null,
    IReadOnlyList<CleanupDataLink>? DataLinks = null,
    IReadOnlyList<string>? KeptTables = null,
    IReadOnlyList<CleanupDataLink>? NamingLinks = null);

public sealed record CleanupDataLink(
    string Table,
    string Column,
    string ParentTable,
    string? FilterColumn = null,
    string? FilterValue = null);
