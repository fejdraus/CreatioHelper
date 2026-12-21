using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces.Cleanup;

public interface ICleanupMaintenanceRepository
{
    Task<IReadOnlyList<CleanupDatabaseFile>> ReadFilesAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ShrinkFilesAsync(ICleanupDbSession session, Action<string> report, Action<int, int>? fileStarted = null, CancellationToken cancellationToken = default);

    Task<CleanupIndexRebuild> RebuildFragmentedIndexesAsync(ICleanupDbSession session, Action<string> report, Action<double>? done = null, CancellationToken cancellationToken = default);

    Task<CleanupBrokerFootprint> ReadBrokerFootprintAsync(ICleanupDbSession session, int commandTimeout, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CleanupConversationCount>> CountConversationsByStateAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task ResetBrokerAsync(ICleanupDbSession session, CancellationToken cancellationToken = default);

    Task<long> CloseDeadConversationsAsync(ICleanupDbSession session, Action<long> progress, CancellationToken cancellationToken = default);
}
