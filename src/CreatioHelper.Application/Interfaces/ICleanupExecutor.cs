using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces;

public interface ICleanupExecutor
{
    Task<CleanupRunResult> ExecuteAsync(
        string connectionString,
        SchemaIntrospectionResult introspection,
        CleanupPlan plan,
        CleanupProfile profile,
        bool dryRun,
        bool removeJournal,
        bool resume,
        CancellationToken cancellationToken);

    Task<string> CancelOpenRunAsync(string connectionString, CancellationToken cancellationToken);

    Task<CleanupOpenRun?> ReadOpenRunAsync(string connectionString, CancellationToken cancellationToken);

    Task<CleanupOpenRun?> ReadLastPlanAsync(string connectionString, CancellationToken cancellationToken);

    Task<CleanupRunProgress> ReadProgressAsync(string connectionString, int afterStep, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ReadOtherSessionsAsync(string connectionString, CancellationToken cancellationToken);

    Task<string> DisconnectOtherSessionsAsync(string connectionString, CancellationToken cancellationToken);
}
