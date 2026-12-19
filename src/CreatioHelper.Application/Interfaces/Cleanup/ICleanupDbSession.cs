using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces.Cleanup;

public interface ICleanupDbSession : IAsyncDisposable
{
    CleanupEngineCapabilities Engine { get; }

    string Database { get; }

    string ConnectionString { get; }

    Task<ICleanupDbTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default);
}

public interface ICleanupDbTransaction : IAsyncDisposable
{
    Task CommitAsync(CancellationToken cancellationToken = default);
}

public interface ICleanupRunLock : IAsyncDisposable
{
    bool Held { get; }
}

public interface ICleanupSessionFactory
{
    Task<ICleanupDbSession> OpenAsync(string connectionString, CancellationToken cancellationToken = default);
}
