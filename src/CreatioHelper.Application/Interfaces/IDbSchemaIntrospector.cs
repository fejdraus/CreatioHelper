using System;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces;

public interface IDbSchemaIntrospector
{
    Task<SchemaIntrospectionResult> IntrospectAsync(string connectionString, IProgress<double>? progress, CancellationToken cancellationToken);
}
