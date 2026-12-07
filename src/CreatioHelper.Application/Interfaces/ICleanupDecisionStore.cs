using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces;

public interface ICleanupDecisionStore
{
    Task<CleanupDecisions> LoadAsync(string connectionString, CancellationToken cancellationToken);

    Task SaveAsync(string connectionString, CleanupDecisions decisions, CancellationToken cancellationToken);

    Task WriteTableDecisionAsync(string connectionString, CleanupTableOverride decision, CancellationToken cancellationToken);

    Task DropTableDecisionAsync(string connectionString, string table, CancellationToken cancellationToken);

    Task WriteKeptRecordAsync(string connectionString, CleanupKeepEntry record, CancellationToken cancellationToken);

    Task ReleaseKeptRecordAsync(string connectionString, string table, Guid id, CancellationToken cancellationToken);

    Task WriteRootAsync(string connectionString, string table, CancellationToken cancellationToken);

    Task DropRootAsync(string connectionString, string table, CancellationToken cancellationToken);

    Task WriteLogTableAsync(string connectionString, string table, CancellationToken cancellationToken);

    Task DropLogTableAsync(string connectionString, string table, CancellationToken cancellationToken);

    Task WriteOptionAsync(string connectionString, string name, string value, CancellationToken cancellationToken);
}
