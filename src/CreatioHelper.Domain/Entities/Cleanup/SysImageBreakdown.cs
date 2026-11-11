namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record SysImageBreakdown(
    long Total,
    long BoundToPackages,
    long ReferencedByForeignKeys,
    long WithoutAnyReference);
