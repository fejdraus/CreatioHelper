using CreatioHelper.Application.Interfaces.Cleanup;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

public sealed class MsSqlCleanupDbErrors : ICleanupDbErrors
{
    private const string ReferenceMarker = "REFERENCE constraint \"";

    public CleanupDbFailure Classify(Exception error)
    {
        if (error is not SqlException sql)
        {
            return CleanupDbFailure.NotFromDatabase;
        }

        if (sql.Number is 1205 or 1222 or -2)
        {
            return CleanupDbFailure.Transient;
        }

        if (sql.Number == 1934)
        {
            return CleanupDbFailure.SetOptionsConflict;
        }

        if (sql.Number == 547 && sql.Message.Contains("REFERENCE constraint", StringComparison.OrdinalIgnoreCase))
        {
            return CleanupDbFailure.ReferenceConflict;
        }

        return CleanupDbFailure.Other;
    }

    public string DescribeTransient(Exception error)
    {
        if (error is not SqlException sql)
        {
            return "the statement timed out";
        }

        return sql.Number switch
        {
            1205 => "the server chose this statement as a deadlock victim",
            1222 => "the statement timed out waiting for a lock",
            _ => "the statement timed out"
        };
    }

    public string? ReadConflictingConstraint(Exception error)
    {
        int start = error.Message.IndexOf(ReferenceMarker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        start += ReferenceMarker.Length;
        int end = error.Message.IndexOf('"', start);
        return end > start ? error.Message[start..end] : null;
    }
}
