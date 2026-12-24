namespace CreatioHelper.Domain.Entities.Cleanup;

public static class CleanupRunStatus
{
    public const string Planned = "planned";

    public const string Running = "running";

    public const string Done = "done";

    public const string DryRun = "dry-run";

    public const string Failed = "failed";

    public const string Cancelled = "cancelled";

    public const string StalePlan = "stale-plan";

    public const string OtherDatabase = "other-database";

    public const string NoRepointTarget = "no-repoint-target";

    public const string RunInProgress = "run-in-progress";

    public const string DatabaseBusy = "database-busy";

    public const string UnsupportedEngine = "unsupported-engine";

    public const string KeepConflict = "keep-conflict";

    public const string LogNotSimple = "log-not-simple";

    public const string KeyBlocksDelete = "key-blocks-delete";
}
