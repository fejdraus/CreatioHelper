using System;
using System.Collections.Generic;
using System.Linq;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Methods;

public sealed class TruncateWholeTableMethod : ICleanupDeleteMethod
{
    public string Name => "emptying the table in one operation";

    public CleanupStrategy Strategy => CleanupStrategy.Truncate;

    public int Rank => 10;

    public IReadOnlyList<string> Requirements { get; } = new[]
    {
        "the step takes every row of the table",
        "the step carries no filter on a column and no condition on a date or a count",
        "no record of the table is kept, by name or as a record kept without its data",
        "the set of rows held back for this table is empty",
        "no foreign key points at the table, not even a disabled one",
        "the table carries no live delete trigger, because emptying it in one operation never fires one",
        "the engine can empty a table in one operation"
    };

    public long EstimateMilliseconds(CleanupMethodContext context)
    {
        return 0;
    }

    public CleanupMethodVerdict Decide(CleanupMethodContext context)
    {
        var step = context.Step;
        if (step.Action != CleanupAction.DeleteAllRows)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "the step takes only some of the rows of the table, and emptying it would take the rest with them");
        }

        if (step.FilterColumn is not null)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, $"the step takes only the rows where {step.FilterColumn} is {step.FilterValue}");
        }

        if (step.RowFilter is { IsSet: true })
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "a row condition narrows the step, so some rows of the table stay");
        }

        if (context.KeepSetHoldsRows)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "rows of this table are held back and must survive the run");
        }

        if (context.AnyRecordIsKept)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "a record of this table is on the keep list");
        }

        if (context.HasLiveDeleteTrigger)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "the table carries a live delete trigger, and emptying it in one operation would never fire it");
        }

        if (context.Introspection.Engine is { CanTruncate: false })
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "this engine cannot empty a table in one operation");
        }

        var pointing = CleanupMethodFacts.KeysPointingAt(context.Introspection, step.Table);
        if (pointing.Count > 0)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, $"{pointing.Count} foreign key(s) point at this table, and the server refuses to empty it in one operation while any of them exists, even disabled: {string.Join(", ", pointing.Take(3))}");
        }

        return CleanupMethodVerdict.Yes(Name, Strategy, Rank, EstimateMilliseconds(context), "every row goes, nothing is held back and no foreign key points at the table, so it is emptied in one operation");
    }
}
