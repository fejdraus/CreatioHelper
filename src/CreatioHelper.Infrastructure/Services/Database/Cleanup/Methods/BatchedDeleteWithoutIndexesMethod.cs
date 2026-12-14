using System.Collections.Generic;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Methods;

public sealed class BatchedDeleteWithoutIndexesMethod : ICleanupDeleteMethod
{
    private const long RowsPerMillisecond = 250;

    private const long WorthItBelowThisShareOfTheTable = 2;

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
        return context.PlannedRows / RowsPerMillisecond;
    }

    public CleanupMethodVerdict Decide(CleanupMethodContext context)
    {
        if (context.NonClusteredIndexes == 0)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "the table carries no nonclustered index, so there is nothing to take off");
        }

        long standing = context.PlannedRows + context.SurvivingRows;
        if (standing > 0 && context.PlannedRows * WorthItBelowThisShareOfTheTable < standing)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, $"the step takes {context.PlannedRows:N0} of {standing:N0} row(s), too few for rebuilding {context.NonClusteredIndexes} index(es) afterwards to pay for itself");
        }

        return CleanupMethodVerdict.Yes(Name, Strategy, Rank, EstimateMilliseconds(context),
            $"{context.NonClusteredIndexes} nonclustered index(es) are taken off, the rows are deleted in batches and the indexes are rebuilt");
    }
}
