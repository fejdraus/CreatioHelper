using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupPlanStep(
    int Order,
    string Table,
    CleanupTableClass TableClass,
    CleanupAction Action,
    CleanupStrategy Strategy,
    string? Column,
    string? ParentTable,
    long TableRows,
    double TableSizeMb,
    int Depth,
    bool UsesStaging,
    string? FilterColumn,
    string? FilterValue,
    string? SelfReferenceColumn,
    string Reason,
    string? Trigger = null,
    CleanupRowFilter? RowFilter = null,
    bool HasCreatedOnColumn = false);
