using System;
using System.Collections.Generic;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupOpenRun(
    Guid RunId,
    CleanupPlan Plan,
    CleanupProfile Profile,
    int FinishedSteps,
    bool StillOpen,
    CleanupRunOutcome? Outcome,
    bool DryRun = false);

public sealed record CleanupRunOutcome(
    string Status,
    DateTimeOffset StartedOn,
    DateTimeOffset? FinishedOn,
    long RowsBefore,
    long RowsAfter,
    long RowsAffected,
    long RowsMaterialized,
    int StepsDone,
    int StepsSkipped,
    IReadOnlyList<string> FailedSteps,
    IReadOnlyList<CleanupInvariantResult> Invariants);
