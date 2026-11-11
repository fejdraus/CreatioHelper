using System.Collections.Generic;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces;

public interface ICleanupClassifier
{
    IReadOnlyList<CleanupTableClassification> Classify(SchemaIntrospectionResult introspection);
}
