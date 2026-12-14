using System.Collections.Generic;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupMethodContext(
    CleanupPlanStep Step,
    CleanupProfile Profile,
    SchemaIntrospectionResult Introspection,
    bool KeepSetHoldsRows,
    bool AnyRecordIsKept,
    bool HasLiveDeleteTrigger,
    long SurvivingRows,
    int KeysPointingAtTable,
    long RowsInChildTables,
    bool KeysPointingAtTableCanBeDropped,
    int NonClusteredIndexes,
    bool TableIsPartitioned,
    bool IndexesAreAligned,
    long PlannedRows);

public sealed record CleanupMethodVerdict(string Method, CleanupStrategy Strategy, bool CanRun, int Rank, long EstimatedMilliseconds, string Reason)
{
    public static CleanupMethodVerdict No(string method, CleanupStrategy strategy, int rank, string reason)
    {
        return new CleanupMethodVerdict(method, strategy, false, rank, long.MaxValue, reason);
    }

    public static CleanupMethodVerdict Yes(string method, CleanupStrategy strategy, int rank, long estimatedMilliseconds, string reason)
    {
        return new CleanupMethodVerdict(method, strategy, true, rank, estimatedMilliseconds, reason);
    }
}

public sealed record CleanupMethodChoice(
    CleanupMethodVerdict Chosen,
    IReadOnlyList<CleanupMethodVerdict> Rejected)
{
    public string Explain()
    {
        var parts = new List<string> { $"{Chosen.Reason} (about {Chosen.EstimatedMilliseconds:N0} ms)" };
        foreach (var turned in Rejected)
        {
            parts.Add(turned.CanRun
                ? $"{Chosen.Method} was taken over {turned.Method}, which would also have worked but costs about {turned.EstimatedMilliseconds:N0} ms"
                : $"{Chosen.Method} was taken over {turned.Method} because {turned.Reason}");
        }

        return string.Join("; ", parts);
    }
}
