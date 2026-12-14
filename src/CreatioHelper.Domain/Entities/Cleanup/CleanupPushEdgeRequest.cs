namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupPushEdgeRequest(
    string Table,
    string Column,
    string ParentTable,
    CleanupKeepScope Keep,
    IReadOnlyCollection<string> KeptParentIds,
    string? FilterColumn,
    string? FilterValue,
    bool IdIsUnique);
