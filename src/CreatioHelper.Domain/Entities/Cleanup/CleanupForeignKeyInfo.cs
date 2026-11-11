namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupForeignKeyInfo(
    string Name,
    string ParentTable,
    string ParentColumn,
    string ReferencedTable,
    string ReferencedColumn,
    string DeleteAction,
    bool IsDisabled,
    bool IsNotTrusted,
    bool IsParentColumnNullable,
    bool IsSelfReference);
