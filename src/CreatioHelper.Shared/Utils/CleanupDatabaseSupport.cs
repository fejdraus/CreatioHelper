namespace CreatioHelper.Shared.Utils;

public static class CleanupDatabaseSupport
{
    private static readonly string[] ForeignConnectionKeys = { "Port", "Host", "Username", "SSL Mode", "Pooling Mode" };

    public static string? Describe(string dbType, string connectionString)
    {
        if (!string.IsNullOrWhiteSpace(dbType) && !dbType.Contains("MS SQL", StringComparison.OrdinalIgnoreCase))
        {
            return $"this site runs on {dbType}, and the cleanup is written for MS SQL Server only";
        }

        var foreign = connectionString
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split('=', 2)[0].Trim())
            .Where(key => key.Length > 0)
            .Where(key => ForeignConnectionKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (foreign.Count > 0)
        {
            return $"the db connection string of this site carries {string.Join(", ", foreign)}, which MS SQL does not accept: it reads as a PostgreSQL string, and the cleanup is written for MS SQL Server only";
        }

        return null;
    }
}
