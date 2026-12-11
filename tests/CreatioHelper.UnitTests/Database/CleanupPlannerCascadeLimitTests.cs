using System;
using System.Collections.Generic;
using System.Linq;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

public class CleanupPlannerCascadeLimitTests
{
    [Fact]
    public void A_row_limit_survives_a_table_the_cascade_also_reaches()
    {
        var plan = new CleanupPlanner().BuildPlan(Introspection(), Classes(), Profile(new CleanupRowFilter(MaxRows: 100)), null);

        var contactSteps = plan.Steps.Where(step => step.Table == "Contact").ToList();
        Assert.Contains(contactSteps, step => step.Action == CleanupAction.DeleteAllRows);
        Assert.Contains(contactSteps, step => step.Action == CleanupAction.DeleteLinkedRows);
    }

    [Fact]
    public void The_limit_rides_only_on_the_step_that_empties_the_table_whole()
    {
        var plan = new CleanupPlanner().BuildPlan(Introspection(), Classes(), Profile(new CleanupRowFilter(MaxRows: 100)), null);

        var wholesale = plan.Steps.Single(step => step.Table == "Contact" && step.Action == CleanupAction.DeleteAllRows);
        Assert.Equal(100, wholesale.RowFilter?.MaxRows);

        foreach (var cascade in plan.Steps.Where(step => step.Table == "Contact" && step.Action == CleanupAction.DeleteLinkedRows))
        {
            Assert.Null(cascade.RowFilter?.MaxRows);
        }
    }

    private static List<CleanupTableClassification> Classes()
    {
        return new List<CleanupTableClassification>
        {
            new("Account", CleanupTableClass.Business, "test", "a root of the profile"),
            new("Contact", CleanupTableClass.Business, "test", "a root that the cascade also reaches")
        };
    }

    private static CleanupProfile Profile(CleanupRowFilter? filter)
    {
        return new CleanupProfile(
            "test",
            new[] { "Account", "Contact" },
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, CleanupTableOverride>(),
            EmptyLogTables: false,
            EmptyStateTables: false,
            CollectOrphans: false,
            ReloadMaxSurvivorRows: 0,
            ReloadMaxSurvivorShare: 0,
            UnusedBlobMinBytes: 0,
            RepointTargets: null,
            DeclaredLogTables: Array.Empty<string>(),
            RowFilter: filter);
    }

    private static SchemaIntrospectionResult Introspection()
    {
        var tables = new List<CleanupTableInfo>
        {
            new("Account", 50, 2, true, false, true, true, true, true, new DateTime(2025, 1, 1), true),
            new("Contact", 500, 5, true, false, true, true, true, true, new DateTime(2025, 1, 1), true)
        };
        var foreignKeys = new List<CleanupForeignKeyInfo>
        {
            new("FK_Contact_Account", "Contact", "AccountId", "Account", "Id", "NO_ACTION", false, false, true, false)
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
                new("Contact", "AccountId", true, "Account", GuidColumnResolution.ForeignKey)
            },
            new List<CleanupPolymorphicPair>(),
            new List<PersonalDataCarrierInfo>(),
            new OrphanSweepEstimate(1, 0, 0, 0),
            new SysImageBreakdown(0, 0, 0, 0),
            new List<string>());
    }
}
