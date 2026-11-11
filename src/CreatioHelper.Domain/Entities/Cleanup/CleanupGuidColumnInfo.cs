using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupGuidColumnInfo(
    string Table,
    string Column,
    bool IsNullable,
    string? ReferencedTable,
    GuidColumnResolution Resolution);
