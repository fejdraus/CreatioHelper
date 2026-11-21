namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupDeleteBySetRequest(
    string Table,
    string SetName,
    string JoinColumn,
    CleanupKeepScope Spared,
    bool ExcludeKeepSet,
    string? SelfReferenceColumn,
    string? ParentColumn,
    IReadOnlyCollection<string> KeptParentIds,
    int? BatchSize);
