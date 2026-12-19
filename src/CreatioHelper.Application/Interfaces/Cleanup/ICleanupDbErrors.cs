namespace CreatioHelper.Application.Interfaces.Cleanup;

public enum CleanupDbFailure
{
    NotFromDatabase,
    Other,
    Transient,
    ReferenceConflict,
    SetOptionsConflict,
    UnsupportedSql
}

public interface ICleanupDbErrors
{
    CleanupDbFailure Classify(Exception error);

    string DescribeTransient(Exception error);

    string? ReadConflictingConstraint(Exception error);
}
