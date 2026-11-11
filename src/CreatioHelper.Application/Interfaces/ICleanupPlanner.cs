using System;
using System.Collections.Generic;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Application.Interfaces;

public interface ICleanupPlanner
{
    CleanupPlan BuildPlan(
        SchemaIntrospectionResult introspection,
        IReadOnlyList<CleanupTableClassification> classes,
        CleanupProfile profile,
        IProgress<double>? progress);
}
