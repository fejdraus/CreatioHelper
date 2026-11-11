using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces;

public interface ICleanupKeepResolver
{
    Task<IReadOnlyList<CleanupKeepEntry>> ResolveAsync(
        string connectionString,
        SchemaIntrospectionResult introspection,
        IReadOnlyList<CleanupTableClassification> classes,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<CleanupKeepEntry>> SearchRecordsAsync(
        string connectionString,
        string table,
        string term,
        int offset,
        int limit,
        CancellationToken cancellationToken);
}
