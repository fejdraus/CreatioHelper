namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupEngineCapabilities(string Engine, string Version, string Edition)
{
    public static CleanupEngineCapabilities Unknown { get; } = new("unknown", "unknown", "unknown");

    public static CleanupEngineCapabilities ForMsSql(string version, string edition)
    {
        return new CleanupEngineCapabilities("Microsoft SQL Server", version, edition);
    }

    public string Describe()
    {
        return $"{Engine} {Version}, {Edition}";
    }
}
