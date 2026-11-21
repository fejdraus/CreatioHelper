namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupKeepScope(
    IReadOnlyCollection<string> ProtectedIds,
    IReadOnlyCollection<int>? AllowedAdminUnitTypes);
