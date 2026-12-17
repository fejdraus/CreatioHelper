namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupSnapshot(string Fingerprint, long ProcessStateRows, long Orphans, long TotalRows);

public sealed record CleanupResumeState(
    string Fingerprint,
    int StepCount,
    CleanupSnapshot Before,
    HashSet<int> FinishedSteps,
    long Materialized,
    CleanupPlan Plan,
    CleanupProfile Profile,
    bool MaterializationFinished,
    bool DryRun = false,
    string? Mechanism = null);
