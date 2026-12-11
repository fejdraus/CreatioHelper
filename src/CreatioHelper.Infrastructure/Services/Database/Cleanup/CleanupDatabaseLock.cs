using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class CleanupDatabaseLock : ICleanupRunLock
{
    private const string Resource = "CreatioHelper.Cleanup";

    private readonly SqlConnection? _connection;
    private readonly Action<string>? _report;

    private CleanupDatabaseLock(SqlConnection? connection, Action<string>? report)
    {
        _connection = connection;
        _report = report;
    }

    public bool Held => _connection is not null;

    public static async Task<CleanupDatabaseLock> TakeAsync(
        ICleanupDbSession session,
        TimeSpan wait,
        CancellationToken cancellationToken,
        Action<string>? report = null)
    {
        var connection = MsSqlCleanupSession.ConnectionOf(session);
        await using var command = new SqlCommand("sp_getapplock", connection)
        {
            CommandType = System.Data.CommandType.StoredProcedure,
            CommandTimeout = 0
        };
        command.Parameters.AddWithValue("@Resource", Resource);
        command.Parameters.AddWithValue("@LockMode", "Exclusive");
        command.Parameters.AddWithValue("@LockOwner", "Session");
        command.Parameters.AddWithValue("@LockTimeout", (int)wait.TotalMilliseconds);
        var outcome = command.Parameters.Add("@Result", System.Data.SqlDbType.Int);
        outcome.Direction = System.Data.ParameterDirection.ReturnValue;

        await command.ExecuteNonQueryAsync(cancellationToken);

        int result = outcome.Value is int value ? value : -999;
        return new CleanupDatabaseLock(result >= 0 ? connection : null, report);
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is null || _connection.State != System.Data.ConnectionState.Open)
        {
            return;
        }

        await using var command = new SqlCommand("sp_releaseapplock", _connection)
        {
            CommandType = System.Data.CommandType.StoredProcedure,
            CommandTimeout = 0
        };
        command.Parameters.AddWithValue("@Resource", Resource);
        command.Parameters.AddWithValue("@LockOwner", "Session");
        try
        {
            await command.ExecuteNonQueryAsync();
        }
        catch (SqlException ex)
        {
            _report?.Invoke("the cleanup lock of this database could not be released, and the server releases it when this connection closes: " + ex.Message);
        }
    }
}