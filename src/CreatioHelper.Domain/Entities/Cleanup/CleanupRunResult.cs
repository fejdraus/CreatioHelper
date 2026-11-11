using System;
using System.Collections.Generic;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupRunResult(
    Guid RunId,
    string Database,
    string ProfileName,
    bool DryRun,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    string Status,
    long RowsMaterialized,
    long RowsAffected,
    long RowsBefore,
    long RowsAfter,
    IReadOnlyList<CleanupStepResult> Steps,
    IReadOnlyList<CleanupInvariantResult> Invariants,
    IReadOnlyList<string> Notes);

public sealed record CleanupStepResult(
    int StepNumber,
    string Table,
    string Action,
    string Strategy,
    long PlannedRows,
    long AffectedRows,
    string Status,
    string? Message);

public sealed record CleanupInvariantResult(
    string Name,
    bool Passed,
    string Expectation,
    string Observed);
