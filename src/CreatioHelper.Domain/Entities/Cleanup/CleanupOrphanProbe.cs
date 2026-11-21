namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupOrphanProbe(
    string Child,
    string ChildColumn,
    string Parent,
    string ParentColumn,
    string Kind,
    string? FilterColumn = null,
    string? FilterValue = null);
