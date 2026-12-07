using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces;

public interface ICleanupSettingsProfileStore
{
    Task<IReadOnlyList<string>> ListAsync(string scope, CancellationToken cancellationToken);

    Task<CleanupSettingsProfile?> LoadAsync(string scope, string name, CancellationToken cancellationToken);

    Task<CleanupSettingsProfile?> LoadByIdAsync(string scope, Guid id, CancellationToken cancellationToken);

    Task SaveAsync(string scope, CleanupSettingsProfile profile, CancellationToken cancellationToken);

    Task DeleteAsync(string scope, string name, CancellationToken cancellationToken);

    Task<CleanupSettingsProfile?> ReadFileAsync(string path, CancellationToken cancellationToken);

    Task WriteFileAsync(string path, CleanupSettingsProfile profile, CancellationToken cancellationToken);

    Task<int> ImportFolderAsync(string scope, string folder, CancellationToken cancellationToken);

}
