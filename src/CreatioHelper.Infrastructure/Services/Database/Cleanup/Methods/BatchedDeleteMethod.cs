using System.Collections.Generic;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Methods;

public sealed class BatchedDeleteMethod : ICleanupDeleteMethod
{
    public string Name => "deleting the rows in batches";

    public CleanupStrategy Strategy => CleanupStrategy.BatchedDelete;

    public int Rank => 90;

    public IReadOnlyList<string> Requirements { get; } = new[]
    {
        "nothing: this is what a step falls back to when no faster way fits"
    };

    private const double MicrosecondsPerRow = 16.5;

    private const double MicrosecondsPerRowPerIndex = 3.0;

    public long EstimateMilliseconds(CleanupMethodContext context)
    {
        double perRow = MicrosecondsPerRow + (MicrosecondsPerRowPerIndex * context.NonClusteredIndexes);
        return (long)(context.PlannedRows * perRow / 1000);
    }

    public CleanupMethodVerdict Decide(CleanupMethodContext context)
    {
        return CleanupMethodVerdict.Yes(Name, Strategy, Rank, EstimateMilliseconds(context), "the rows are deleted in batches, which always works and is what the run falls back to");
    }
}
