using System;
using System.Collections.Generic;
using System.Linq;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

public class CleanupPlannerRowFilterTests
{
    private const string LogTable = "ActivityLog";

    [Fact]
    public void TheRepointOfATableWithoutIdComesBeforeItsDelete()
    {
        var plan = new CleanupPlanner().BuildPlan(Introspection(), Classes(), Profile(null), null);

        var tableSteps = plan.Steps.Where(step => step.Table == LogTable).ToList();
        int repoint = tableSteps.FindIndex(step => step.Action == CleanupAction.RepointToSupervisor);
        int delete = tableSteps.FindIndex(step => step.Action == CleanupAction.DeleteAllRows);

        Assert.True(repoint >= 0, "the fixture must produce an author repoint for the table without an Id column");
        Assert.True(delete > repoint, "the fixture must delete the table after the repoint, otherwise it does not exercise the cache");
        Assert.False(tableSteps[delete].UsesStaging);
    }

    [Fact]
    public void ADateConditionIsRefusedForATableWithoutIdThatWasRepointedFirst()
    {
        var profile = Profile(new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2026, 1, 1)));

        var error = Assert.Throws<InvalidOperationException>(
            () => new CleanupPlanner().BuildPlan(Introspection(), Classes(), profile, null));

        Assert.Contains("have no Id column", error.Message);
        Assert.Contains(LogTable, error.Message);
    }

    [Fact]
    public void ARowLimitIsRefusedForATableWithoutIdThatWasRepointedFirst()
    {
        var profile = Profile(new CleanupRowFilter(MaxRows: 100));

        var error = Assert.Throws<InvalidOperationException>(
            () => new CleanupPlanner().BuildPlan(Introspection(), Classes(), profile, null));

        Assert.Contains("have no Id column", error.Message);
        Assert.Contains(LogTable, error.Message);
    }

    [Fact]
    public void ADateConditionIsRefusedForATableThatHasNeitherIdNorCreatedOn()
    {
        var profile = Profile(new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2026, 1, 1)));

        var error = Assert.Throws<InvalidOperationException>(
            () => new CleanupPlanner().BuildPlan(Introspection(logHasCreatedOn: false), Classes(), profile, null));

        Assert.Contains(LogTable, error.Message);
    }

    private static List<CleanupTableClassification> Classes()
    {
        return new List<CleanupTableClassification>
        {
            new("Contact", CleanupTableClass.Business, "test", "the root of the profile"),
            new(LogTable, CleanupTableClass.Business, "test", "a journal the owner declared")
        };
    }

    private static CleanupProfile Profile(CleanupRowFilter? filter)
    {
        return new CleanupProfile(
            "test",
            new[] { "Contact" },
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, CleanupTableOverride>(),
            EmptyLogTables: true,
            EmptyStateTables: false,
            CollectOrphans: false,
            ReloadMaxSurvivorRows: 0,
            ReloadMaxSurvivorShare: 0,
            UnusedBlobMinBytes: 0,
            RepointTargets: null,
            DeclaredLogTables: new[] { LogTable },
            RowFilter: filter);
    }

    private static SchemaIntrospectionResult Introspection(bool logHasCreatedOn = true)
    {
        var tables = new List<CleanupTableInfo>
        {
            new("Contact", 10, 1, true, false, true, true, true, true, new DateTime(2025, 1, 1), true),
            new(LogTable, 1000, 5, false, false, false, false, false, true, new DateTime(2025, 1, 1), logHasCreatedOn)
        };
        var foreignKeys = new List<CleanupForeignKeyInfo>
        {
            new("FK_ActivityLog_Contact", LogTable, "CreatedById", "Contact", "Id", "NO_ACTION", false, false, true, false)
        };
        return new SchemaIntrospectionResult(
            "TestDb",
            "16.0",
            DateTimeOffset.UnixEpoch,
            "fingerprint",
            CreatioProductInfo.Unknown,
            null,
            tables,
            new List<CleanupSectionInfo>(),
            foreignKeys,
            new List<CleanupTriggerInfo>(),
            new List<CleanupGuidColumnInfo>
            {
                new(LogTable, "CreatedById", true, "Contact", GuidColumnResolution.ForeignKey)
            },
            new List<CleanupPolymorphicPair>(),
            new List<PersonalDataCarrierInfo>(),
            new OrphanSweepEstimate(1, 0, 0, 0),
            new SysImageBreakdown(0, 0, 0, 0),
            new List<string>());
    }
}
