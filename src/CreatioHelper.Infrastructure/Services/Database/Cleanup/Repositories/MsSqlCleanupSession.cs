using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Infrastructure.Services.Database;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

public sealed class MsSqlCleanupSession : ICleanupDbSession
{
    private const string SessionOptions = "SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET CONCAT_NULL_YIELDS_NULL ON; SET ARITHABORT ON; SET NUMERIC_ROUNDABORT OFF;";

    private readonly bool _ownsConnection;

    private MsSqlCleanupSession(SqlConnection connection, string connectionString, bool ownsConnection)
    {
        Connection = connection;
        ConnectionString = connectionString;
        _ownsConnection = ownsConnection;
    }

    public SqlConnection Connection { get; }

    public string ConnectionString { get; }

    public string Database => Connection.Database;

    public CleanupEngineCapabilities Engine =>
        CleanupEngineCapabilities.ForMsSql(Connection.ServerVersion, "read from the execution connection");

    public static MsSqlCleanupSession Wrap(SqlConnection connection, string connectionString)
    {
        return new MsSqlCleanupSession(connection, connectionString, ownsConnection: false);
    }

    public static async Task<MsSqlCleanupSession> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var normalized = MsSqlConnectionStrings.Normalize(connectionString);
        var connection = new SqlConnection(normalized);
        await connection.OpenAsync(cancellationToken);
        await using (var command = new SqlCommand(SessionOptions, connection) { CommandTimeout = 0 })
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return new MsSqlCleanupSession(connection, normalized, ownsConnection: true);
    }

    public static SqlConnection ConnectionOf(ICleanupDbSession session)
    {
        if (session is MsSqlCleanupSession mssql)
        {
            return mssql.Connection;
        }

        throw new InvalidOperationException("The cleanup is written for MS SQL Server only, and this session belongs to another database.");
    }

    public async Task<ICleanupDbTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        var transaction = (SqlTransaction)await Connection.BeginTransactionAsync(cancellationToken);
        return new MsSqlCleanupTransaction(transaction);
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsConnection)
        {
            await Connection.DisposeAsync();
        }
    }
}

public sealed class MsSqlCleanupTransaction : ICleanupDbTransaction
{
    public MsSqlCleanupTransaction(SqlTransaction transaction)
    {
        Transaction = transaction;
    }

    public SqlTransaction Transaction { get; }

    public static SqlTransaction? TransactionOf(ICleanupDbTransaction? transaction)
    {
        if (transaction is null)
        {
            return null;
        }

        if (transaction is MsSqlCleanupTransaction mssql)
        {
            return mssql.Transaction;
        }

        throw new InvalidOperationException("The cleanup is written for MS SQL Server only, and this transaction belongs to another database.");
    }

    public Task CommitAsync(CancellationToken cancellationToken = default)
    {
        return Transaction.CommitAsync(cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        return Transaction.DisposeAsync();
    }
}

public sealed class MsSqlCleanupSessionFactory : ICleanupSessionFactory
{
    public async Task<ICleanupDbSession> OpenAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        return await MsSqlCleanupSession.OpenAsync(connectionString, cancellationToken);
    }
}
