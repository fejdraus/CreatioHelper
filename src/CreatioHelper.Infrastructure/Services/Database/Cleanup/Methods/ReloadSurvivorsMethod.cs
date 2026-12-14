using System.Collections.Generic;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Methods;

public sealed class ReloadSurvivorsMethod : ICleanupDeleteMethod
{
    private const double MillisecondsPerSurvivingRow = 0.026;

    private const double MillisecondsPerKey = 2.0;

    private const double MillisecondsPerChildRowValidated = 0.0011;

    public string Name => "carrying the surviving rows out and back";

    public CleanupStrategy Strategy => CleanupStrategy.ReloadSurvivors;

    public int Rank => 30;

    public IReadOnlyList<string> Requirements { get; } = new[]
    {
        "the step takes every row of the table except the ones held back",
        "the step carries no filter on a column",
        "the table carries no live delete trigger, because emptying it in one operation never fires one",
        "every foreign key pointing at the table can be dropped and put back in the state it was in",
        "the rows that stay are known before the step runs",
        "the engine can empty a table in one operation"
    };

    public long EstimateMilliseconds(CleanupMethodContext context)
    {
        return (long)(context.SurvivingRows * MillisecondsPerSurvivingRow
            + context.KeysPointingAtTable * MillisecondsPerKey
            + context.RowsInChildTables * MillisecondsPerChildRowValidated);
    }

    public CleanupMethodVerdict Decide(CleanupMethodContext context)
    {
        var step = context.Step;
        if (step.Action != CleanupAction.DeleteAllRows)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "the step takes only some of the rows of the table, so the ones it leaves are not the ones that stay");
        }

        if (step.FilterColumn is not null)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, $"the step takes only the rows where {step.FilterColumn} is {step.FilterValue}, and the rest are not survivors to carry back");
        }

        if ((context.AnyRecordIsKept || step.RowFilter is { HoldsRowsBack: true }) && !context.KeepSetHoldsRows)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "rows of this table must survive, but the set of rows held back is empty, so carrying the survivors out would carry nothing and emptying the table would lose them");
        }

        if (context.HasLiveDeleteTrigger)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "the table carries a live delete trigger, and emptying it in one operation would never fire it");
        }

        if (context.Introspection.Engine is { CanTruncate: false })
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, "this engine cannot empty a table in one operation, so the rows cannot be carried back into an emptied table");
        }

        if (!context.KeysPointingAtTableCanBeDropped)
        {
            return CleanupMethodVerdict.No(Name, Strategy, Rank, $"{context.KeysPointingAtTable} foreign key(s) point at this table and the run cannot put them all back as they were");
        }

        return CleanupMethodVerdict.Yes(Name, Strategy, Rank, EstimateMilliseconds(context),
            $"{context.SurvivingRows:N0} row(s) stay out of {context.PlannedRows + context.SurvivingRows:N0}, so they are carried out, the table is emptied in one operation and they are carried back");
    }
}
