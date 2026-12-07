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
    IReadOnlyList<CleanupKeepRisk>? KeepRisks = null);

public sealed record CleanupKeepRisk(
    string Table,
    string Column,
    string ParentTable);
