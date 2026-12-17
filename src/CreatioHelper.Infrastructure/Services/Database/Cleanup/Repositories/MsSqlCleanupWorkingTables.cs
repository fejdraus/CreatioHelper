namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

internal static class MsSqlCleanupWorkingTables
{
    public const string Stay = "_ch_stay_";
    public const string Keep = "_ch_keep_";
    public const string KeepFrontier = "_ch_kfr_";
    public const string KeepPending = "_ch_kpn_";
    public const string KeepWithoutData = "_ch_kwd_";
    public const string Copy = "_ch_srv_";

    private static readonly string[] LeftByOlderVersions = ["_ch_del_", "_ch_pnd_", "_ch_frn_", "_ch_rgc_"];

    public static string IsOneOfThem(string column)
    {
        return "(" + string.Join(" OR ", LeftByOlderVersions.Concat([Stay, Keep, KeepFrontier, KeepPending, KeepWithoutData, Copy]).Select(prefix => StartsWith(column, prefix))) + ")";
    }

    public static string StartsWith(string column, string prefix)
    {
        return $"{column} LIKE '{prefix.Replace("_", "[_]")}%'";
    }
}
