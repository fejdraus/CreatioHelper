using System.Collections.Generic;
using System.Linq;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Methods;

public sealed class TruncatePartitionsMethod : ICleanupDeleteMethod
{
    public string Name => "emptying whole partitions";

    public CleanupStrategy Strategy => CleanupStrategy.Truncate;

    public int Rank => 20;

    public IReadOnlyList<string> Requirements { get; } = new[]
    {
        "the table is split into partitions",
        "its indexes are built on the same partition function",
        "the engine is version 13 (2016) or later and its edition carries partitioning",
        "no foreign key points at the table",
        "the rows that go fill whole partitions, so nothing of a partition has to stay"
    };

    public long EstimateMilliseconds(CleanupMethodContext context)
    {
        return 0;
    }

    public CleanupMethodVerdict Decide(CleanupMethodContext context)
    {
        if (!context.TableIsPartitioned)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "the table is not split into partitions, so there is no partition to empty");
        }

        if (!context.IndexesAreAligned)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "an index of the table is not built on the same partition function, and the server refuses to empty a partition under it");
        }

        if (context.HasLiveDeleteTrigger)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "the table carries a live delete trigger, and emptying a partition would never fire it");
        }

        if (context.Introspection.Engine is { CanTruncatePartitions: false } engine)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, $"{engine.Engine} {engine.Version}, {engine.Edition} cannot empty a single partition: that needs version 13 and an edition carrying partitioning");
        }

        var pointing = CleanupMethodFacts.KeysPointingAt(context.Introspection, context.Step.Table);
        if (pointing.Count > 0)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, $"{pointing.Count} foreign key(s) point at this table, and emptying a partition is refused while any of them exists: {string.Join(", ", pointing.Take(3))}");
        }

        if (context.KeepSetHoldsRows || context.AnyRecordIsKept)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "rows of this table stay, and a partition can only be emptied whole");
        }

        return CleanupMethodVerdict.Yes(Name, Strategy, Rank, EstimateMilliseconds(context), "the rows that go fill whole partitions of a partitioned table, so those partitions are emptied in one operation");
    }
}
