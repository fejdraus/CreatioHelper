using System;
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
        CancellationToken cancellationToken,
        Action<string>? report = null);

    Task<CleanupMaintenanceResult> MaintainAsync(string connectionString, CleanupAfterRun afterRun, CleanupBrokerChoice broker, Action<string> report, CancellationToken cancellationToken, Action<double>? percent = null);

    Task<CleanupBrokerState> ReadBrokerStateAsync(string connectionString, CancellationToken cancellationToken);

    Task<string> CancelOpenRunAsync(string connectionString, CancellationToken cancellationToken);

    Task<CleanupTableRemoval> RemoveOwnTablesAsync(string connectionString, CancellationToken cancellationToken = default);

    Task<int> StorePlanAsync(string connectionString, CleanupPlan plan, CleanupProfile profile, CancellationToken cancellationToken = default);

    Task<CleanupOpenRun?> ReadOpenRunAsync(string connectionString, CancellationToken cancellationToken);

    Task<CleanupOpenRun?> ReadLastPlanAsync(string connectionString, CancellationToken cancellationToken);

    Task AppendRunLogAsync(string connectionString, Guid runId, IReadOnlyList<string> lines, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ReadRunLogAsync(string connectionString, Guid runId, int limit, CancellationToken cancellationToken = default);

    Task<CleanupRunProgress> ReadProgressAsync(string connectionString, int afterStep, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ReadOtherSessionsAsync(string connectionString, CancellationToken cancellationToken);

    Task<string> DisconnectOtherSessionsAsync(string connectionString, CancellationToken cancellationToken);

    Task<string?> DescribeBorrowedSchemaAsync(string connectionString, Guid runId, CancellationToken cancellationToken);

    Task<string?> DescribeTransactionLogRiskAsync(string connectionString, CancellationToken cancellationToken);

    Task<string?> WhyRunCannotContinueAsync(string connectionString, Guid runId, CancellationToken cancellationToken);
}
