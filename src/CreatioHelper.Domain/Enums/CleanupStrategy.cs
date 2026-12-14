namespace CreatioHelper.Domain.Enums;

public enum CleanupStrategy
{
    Truncate,
    ReloadSurvivors,
    BatchedDelete,
    BatchedDeleteWithoutIndexes,
    SingleStatement
}
