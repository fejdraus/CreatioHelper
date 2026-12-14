namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupDroppedKey(
    string Name,
    string ParentTable,
    string ReferencedTable,
    string Definition,
    bool WasTrusted);
