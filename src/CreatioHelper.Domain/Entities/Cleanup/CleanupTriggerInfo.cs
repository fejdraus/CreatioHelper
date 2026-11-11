namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupTriggerInfo(
    string Name,
    string Table,
    bool IsInsteadOf,
    bool FiresOnInsert,
    bool FiresOnUpdate,
    bool FiresOnDelete,
    bool IsDisabled,
    string Definition);
