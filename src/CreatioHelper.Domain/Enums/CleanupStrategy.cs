namespace CreatioHelper.Domain.Enums;

public enum CleanupStrategy
{
    ChosenAtRunTime,
    Truncate,
    Carry,
    Batches,
    SingleStatement
}

public static class CleanupStrategyNames
{
    public static string Describe(this CleanupStrategy strategy)
    {
        return strategy switch
        {
            CleanupStrategy.Truncate => "emptied in one operation",
            CleanupStrategy.Carry => "emptied by carrying the surviving rows out and back",
            CleanupStrategy.Batches => "deleted in batches",
            CleanupStrategy.SingleStatement => "one update statement over the affected rows",
            _ => $"the way the table is emptied is chosen when the run reaches it, by the share of rows that stay: {CleanupStrategy.Truncate.Describe()}, {CleanupStrategy.Carry.Describe()}, or {CleanupStrategy.Batches.Describe()}"
        };
    }
}
