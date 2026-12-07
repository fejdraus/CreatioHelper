using System.Data.Common;

using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database;

public static class MsSqlConnectionStrings
{
    public static string Normalize(string connectionString)
    {
        return Normalize(connectionString, out _);
    }

    public static string Normalize(string connectionString, out IReadOnlyList<string> droppedKeywords)
    {
        var raw = new DbConnectionStringBuilder { ConnectionString = connectionString };
        var builder = new SqlConnectionStringBuilder();
        var dropped = new List<string>();

        foreach (string keyword in raw.Keys)
        {
            if (builder.ContainsKey(keyword))
            {
                builder[keyword] = raw[keyword];
            }
            else
            {
                dropped.Add(keyword);
            }
        }

        if (!builder.ShouldSerialize("TrustServerCertificate"))
        {
            builder.TrustServerCertificate = true;
        }

        droppedKeywords = dropped;
        return builder.ConnectionString;
    }
}
