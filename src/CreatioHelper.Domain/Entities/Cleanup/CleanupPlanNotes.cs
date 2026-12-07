using System.Collections.Generic;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupPlanNotes(
    IReadOnlyList<CleanupTriggerDecision> TriggerDecisions,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> StopEdges,
    IReadOnlyList<string> MissingRepointTargets,
    IReadOnlyList<CleanupKeepRisk> KeepRisks);
