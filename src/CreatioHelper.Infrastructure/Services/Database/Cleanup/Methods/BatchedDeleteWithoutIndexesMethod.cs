using System.Collections.Generic;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Methods;

public sealed class BatchedDeleteWithoutIndexesMethod : ICleanupDeleteMethod
{
    private const double MicrosecondsPerRow = 2.8;

    private const double MicrosecondsPerSurvivingRowPerIndex = 0.68;

    public string Name => "deleting the rows in batches with the nonclustered indexes taken off";

    public CleanupStrategy Strategy => CleanupStrategy.BatchedDeleteWithoutIndexes;

    public int Rank => 60;

    public IReadOnlyList<string> Requirements { get; } = new[]
    {
        "the step takes at least half of the rows of the table, so rebuilding the indexes afterwards pays for itself",
        "the table carries nonclustered indexes that can be taken off and rebuilt",
        "no other step of the run reads the table while its indexes are off"
    };

    public long EstimateMilliseconds(CleanupMethodContext context)
    {
        double deleting = context.PlannedRows * MicrosecondsPerRow;
        double rebuilding = (double)context.SurvivingRows * context.NonClusteredIndexes * MicrosecondsPerSurvivingRowPerIndex;
        return (long)((deleting + rebuilding) / 1000);
    }

    public CleanupMethodVerdict Decide(CleanupMethodContext context)
    {
        if (context.NonClusteredIndexes == 0)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "the table carries no nonclustered index, so there is nothing to take off");
        }

        if (context.HasLiveDeleteTrigger)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "a live delete trigger reads the table while the rows go, and it cannot be trusted to work with the indexes off");
        }

        return CleanupMethodVerdict.Yes(Name, Strategy, Rank, EstimateMilliseconds(context),
            $"{context.NonClusteredIndexes} nonclustered index(es) are taken off, the rows are deleted in batches and the indexes are rebuilt over the {context.SurvivingRows:N0} surviving row(s)");
    }
}
