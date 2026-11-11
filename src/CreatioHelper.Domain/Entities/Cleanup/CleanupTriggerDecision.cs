namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupTriggerDecision(
    string Trigger,
    string Table,
    bool IsEnabled,
    bool IsInsteadOf,
    bool MayBeDisabled,
    string Verdict,
    string ReplacementStep);
