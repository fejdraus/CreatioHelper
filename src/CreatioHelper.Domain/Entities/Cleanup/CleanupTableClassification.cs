using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupTableClassification(
    string Table,
    CleanupTableClass Class,
    string Rule,
    string Reason);
