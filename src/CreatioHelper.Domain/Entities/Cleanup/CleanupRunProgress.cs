using System.Collections.Generic;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupRunProgress(
    bool RunInProgress,
    bool RunIsAlive,
    long StepsFinished,
    long StepsTotal,
    long RowsAffected,
    string CurrentTable,
    string CurrentAction,
    string Phase,
    IReadOnlyList<CleanupStepTrace> RecentSteps);

public sealed record CleanupStepTrace(
    int StepNumber,
    string Table,
    string Action,
    string Status,
    long AffectedRows,
    double Seconds);
