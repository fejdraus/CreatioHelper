using System;
using System.Collections.Generic;
using System.Linq;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Methods;
using Xunit;

namespace CreatioHelper.UnitTests.Database;

public class CleanupMethodCatalogueTests
{
    private static CleanupMethodContext Context(
        CleanupAction action = CleanupAction.DeleteAllRows,
        string? filterColumn = null,
        CleanupRowFilter? rowFilter = null,
        bool keepSetHoldsRows = false,
        bool anyRecordIsKept = false,
        bool hasLiveDeleteTrigger = false,
        long survivingRows = 0,
        bool keysCanBeDropped = true,
        int nonClusteredIndexes = 0,
        bool partitioned = false,
        bool aligned = false,
        IReadOnlyList<CleanupForeignKeyInfo>? keys = null,
        CleanupEngineCapabilities? engine = null,
        long plannedRows = 1000)
    {
        var step = new CleanupPlanStep(1, "Lead", CleanupTableClass.Business, action, CleanupStrategy.Truncate,
            action == CleanupAction.DeleteLinkedRows ? "ParentId" : null,
            action == CleanupAction.DeleteLinkedRows ? "Account" : null,
            20003, 1, 0, true, filterColumn, filterColumn is null ? null : "done", null, "catalogue test", null, rowFilter);
        var introspection = new SchemaIntrospectionResult(
            "TestDb",
            "16.0",
            DateTimeOffset.UnixEpoch,
            "fingerprint",
            CreatioProductInfo.Unknown,
            null,
            new List<CleanupTableInfo>(),
            new List<CleanupSectionInfo>(),
            keys ?? new List<CleanupForeignKeyInfo>(),
            new List<CleanupTriggerInfo>(),
            new List<CleanupGuidColumnInfo>(),
            new List<CleanupPolymorphicPair>(),
            new List<PersonalDataCarrierInfo>(),
            new OrphanSweepEstimate(0, 0, 0, 0),
            new SysImageBreakdown(0, 0, 0, 0),
            new List<string>(),
            engine);
        return new CleanupMethodContext(step, Profile(), introspection, keepSetHoldsRows, anyRecordIsKept, hasLiveDeleteTrigger, survivingRows,
            (keys ?? new List<CleanupForeignKeyInfo>()).Count, 0, keysCanBeDropped, nonClusteredIndexes, partitioned, aligned, plannedRows);
    }

    private static CleanupProfile Profile()
    {
        return new CleanupProfile("catalogue", ["Lead"], new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, CleanupTableOverride>(), false, false, false, 0, 0, 0);
    }

    private static CleanupForeignKeyInfo Key(string child, string parent)
    {
        return new CleanupForeignKeyInfo($"FK_{child}_{parent}", child, "ParentId", parent, "Id", "NO_ACTION", false, false, true, false);
    }

    [Fact]
    public void ATableNothingPointsAtIsEmptiedInOneOperation()
    {
        var choice = CleanupMethodCatalogue.Default.Choose(Context());

        Assert.Equal(CleanupStrategy.Truncate, choice.Chosen.Strategy);
        Assert.Equal("emptying the table in one operation", choice.Chosen.Method);
    }

    [Fact]
    public void ATableSomethingPointsAtIsCarriedOutAndBackInsteadOfEmptiedWhole()
    {
        var choice = CleanupMethodCatalogue.Default.Choose(Context(keys: new[] { Key("Activity", "Lead") }));

        Assert.Equal(CleanupStrategy.ReloadSurvivors, choice.Chosen.Strategy);
        Assert.Contains("FK_Activity_Lead", choice.Explain());
    }

    [Fact]
    public void ATableSomethingPointsAtFallsBackToBatchesWhenTheKeysCannotBePutBack()
    {
        var choice = CleanupMethodCatalogue.Default.Choose(Context(keys: new[] { Key("Activity", "Lead") }, keysCanBeDropped: false));

        Assert.Equal(CleanupStrategy.BatchedDelete, choice.Chosen.Strategy);
        Assert.Contains("cannot put them all back", choice.Explain());
    }

    [Fact]
    public void RowsHeldBackSendTheStepToCarryingTheSurvivorsOutAndBack()
    {
        var choice = CleanupMethodCatalogue.Default.Choose(Context(keepSetHoldsRows: true, survivingRows: 25));

        Assert.Equal(CleanupStrategy.ReloadSurvivors, choice.Chosen.Strategy);
        Assert.Contains(choice.Rejected, verdict => !verdict.CanRun && verdict.Strategy == CleanupStrategy.Truncate);
    }

    [Fact]
    public void RowsThatMustSurviveWithAnEmptyHeldBackSetStopTheCarryAltogether()
    {
        var choice = CleanupMethodCatalogue.Default.Choose(Context(anyRecordIsKept: true, keepSetHoldsRows: false));

        Assert.Equal(CleanupStrategy.BatchedDelete, choice.Chosen.Strategy);
        Assert.Contains("carrying the survivors out would carry nothing", choice.Explain());
    }

    [Fact]
    public void ALiveDeleteTriggerStopsTheTableFromBeingEmptiedInOneOperation()
    {
        var choice = CleanupMethodCatalogue.Default.Choose(Context(hasLiveDeleteTrigger: true));

        Assert.Equal(CleanupStrategy.BatchedDelete, choice.Chosen.Strategy);
        Assert.Contains("would never fire it", choice.Explain());
    }

    [Fact]
    public void AKeptRecordStopsTheTableFromBeingEmptiedWhole()
    {
        var choice = CleanupMethodCatalogue.Default.Choose(Context(anyRecordIsKept: true, keepSetHoldsRows: true, survivingRows: 1));

        Assert.Equal(CleanupStrategy.ReloadSurvivors, choice.Chosen.Strategy);
        Assert.Contains("held back and must survive the run", choice.Explain());
    }

    [Fact]
    public void AStepThatTakesOnlySomeRowsIsNeverEmptiedInOneOperation()
    {
        var byColumn = CleanupMethodCatalogue.Default.Choose(Context(filterColumn: "StatusId"));
        var byDate = CleanupMethodCatalogue.Default.Choose(Context(rowFilter: new CleanupRowFilter { KeepNewest = 10 }, keepSetHoldsRows: false));
        var someRows = CleanupMethodCatalogue.Default.Choose(Context(action: CleanupAction.DeleteLinkedRows));

        Assert.Equal(CleanupStrategy.BatchedDelete, byColumn.Chosen.Strategy);
        Assert.Equal(CleanupStrategy.BatchedDelete, byDate.Chosen.Strategy);
        Assert.Equal(CleanupStrategy.BatchedDelete, someRows.Chosen.Strategy);
    }

    [Fact]
    public void AnEngineThatCannotEmptyATableInOneOperationIsTakenAtItsWord()
    {
        var engine = CleanupEngineCapabilities.Unknown with { CanTruncate = false, Engine = "SQL Server", Version = "10.0" };

        var choice = CleanupMethodCatalogue.Default.Choose(Context(engine: engine));

        Assert.Equal(CleanupStrategy.BatchedDelete, choice.Chosen.Strategy);
        Assert.Contains("cannot empty a table in one operation", choice.Explain());
    }

    [Fact]
    public void OnlyMethodsTheRunCanActuallyCarryOutAreOffered()
    {
        Assert.DoesNotContain(CleanupMethodCatalogue.Default.Methods, method => method is TruncatePartitionsMethod);
        Assert.Contains(CleanupMethodCatalogue.Default.Methods, method => method is BatchedDeleteWithoutIndexesMethod);
    }

    [Fact]
    public void TakingTheIndexesOffWinsWhenTheTableCarriesManyOfThemAndMostRowsGo()
    {
        var context = Context(keepSetHoldsRows: true, anyRecordIsKept: true, survivingRows: 100_000, keysCanBeDropped: false, nonClusteredIndexes: 8, plannedRows: 1_000_000);

        var choice = CleanupMethodCatalogue.Default.Choose(context);

        Assert.Equal(CleanupStrategy.BatchedDeleteWithoutIndexes, choice.Chosen.Strategy);
    }

    [Fact]
    public void TakingTheIndexesOffLosesWhenRebuildingThemCostsMoreThanTheDeleteSaves()
    {
        var context = Context(keepSetHoldsRows: true, anyRecordIsKept: true, survivingRows: 50_000_000, nonClusteredIndexes: 8, plannedRows: 1000);

        var choice = CleanupMethodCatalogue.Default.Choose(context);

        Assert.NotEqual(CleanupStrategy.BatchedDeleteWithoutIndexes, choice.Chosen.Strategy);
    }

    [Fact]
    public void TakingTheIndexesOffIsRefusedWhileADeleteTriggerIsLive()
    {
        var verdict = new BatchedDeleteWithoutIndexesMethod().Decide(Context(hasLiveDeleteTrigger: true, nonClusteredIndexes: 8, plannedRows: 1_000_000));

        Assert.False(verdict.CanRun);
        Assert.Contains("delete trigger", verdict.Reason);
    }

    [Fact]
    public void APartitionedTableWithAnUnalignedIndexIsRefusedByThePartitionMethod()
    {
        var method = new TruncatePartitionsMethod();

        var verdict = method.Decide(Context(partitioned: true, aligned: false));

        Assert.False(verdict.CanRun);
        Assert.Contains("not built on the same partition function", verdict.Reason);
    }

    [Fact]
    public void TheChoiceFollowsTheEstimatedCostAndNotTheOrderOfTheList()
    {
        var emptied = CleanupMethodCatalogue.Default.Choose(Context());
        var batched = CleanupMethodCatalogue.Default.Choose(Context(keys: new[] { Key("Activity", "Lead") }));

        Assert.Equal(0, emptied.Chosen.EstimatedMilliseconds);
        Assert.True(batched.Chosen.EstimatedMilliseconds > 0);
        Assert.Equal(emptied.Chosen, CleanupMethodCatalogue.Default.Methods
            .Select(method => method.Decide(Context()))
            .Where(verdict => verdict.CanRun)
            .OrderBy(verdict => verdict.EstimatedMilliseconds)
            .First());
    }

    [Fact]
    public void AMethodThatWouldAlsoHaveWorkedIsNamedWithWhatItWouldHaveCost()
    {
        var choice = CleanupMethodCatalogue.Default.Choose(Context());

        Assert.Contains("would also have worked but costs about", choice.Explain());
    }

    [Fact]
    public void EveryMethodRanksAheadOfTheFallbackAndStatesItsRequirements()
    {
        var methods = CleanupMethodCatalogue.Default.Methods;
        var fallback = methods.Single(method => method.Strategy == CleanupStrategy.BatchedDelete);

        Assert.All(methods, method => Assert.NotEmpty(method.Requirements));
        Assert.All(methods.Where(method => method != fallback), method => Assert.True(method.Rank < fallback.Rank));
        Assert.Equal(methods.OrderBy(method => method.Rank).Select(method => method.Name), methods.Select(method => method.Name));
    }
}
