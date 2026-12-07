using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupTableOverride(
    string Table,
    CleanupTableClass? Class,
    CleanupOverrideAction Action,
    CleanupRowFilter? RowFilter = null);
