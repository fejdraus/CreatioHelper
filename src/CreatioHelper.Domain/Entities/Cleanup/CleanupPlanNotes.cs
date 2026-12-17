using System.Collections.Generic;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupPlanNotes(
    IReadOnlyList<CleanupTriggerDecision> TriggerDecisions,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> StopEdges,
    IReadOnlyList<string> MissingRepointTargets,
    IReadOnlyList<CleanupDataLink>? DataLinks = null,
    IReadOnlyList<string>? KeptTables = null,
    IReadOnlyList<CleanupDataLink>? NamingLinks = null);
