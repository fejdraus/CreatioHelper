using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces;

public interface ICleanupKeepStore
{
    Task SaveAsync(string path, IReadOnlyList<CleanupKeepEntry> entries, CancellationToken cancellationToken);

    Task<IReadOnlyList<CleanupKeepEntry>> LoadAsync(string path, CancellationToken cancellationToken);
}
