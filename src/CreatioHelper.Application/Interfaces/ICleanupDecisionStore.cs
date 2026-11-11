using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces;

public interface ICleanupDecisionStore
{
    Task<CleanupDecisions> LoadAsync(string connectionString, CancellationToken cancellationToken);

    Task SaveAsync(string connectionString, CleanupDecisions decisions, CancellationToken cancellationToken);
}
