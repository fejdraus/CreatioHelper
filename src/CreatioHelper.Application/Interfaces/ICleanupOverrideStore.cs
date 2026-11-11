using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces;

public interface ICleanupOverrideStore
{
    Task SaveAsync(
        string path,
        SchemaIntrospectionResult introspection,
        IReadOnlyList<CleanupTableClassification> classes,
        CleanupPlan plan,
        IReadOnlyDictionary<string, CleanupTableOverride> current,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<CleanupTableOverride>> LoadAsync(string path, CancellationToken cancellationToken);
}
