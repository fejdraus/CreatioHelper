using System;
using System.Collections.Generic;
using System.Text.Json;
using CreatioHelper.Cli.Services;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Xunit;

namespace CreatioHelper.Tests.Cli;

public class CleanupReportJsonTests
{
    [Fact]
    public void ThePlanReportStillNamesItsEnumsAndStaysIndented()
    {
        var plan = new CleanupPlan(
            "TestDb",
            "test",
            DateTimeOffset.UnixEpoch,
            "fingerprint",
            new List<string> { "Contact" },
            new List<string>(),
            new List<CleanupPlanStep>
            {
                new(1, "ActivityLog", CleanupTableClass.Log, CleanupAction.DeleteAllRows, CleanupStrategy.SingleStatement,
                    null, null, 1000, 5, 0, false, null, null, null, "test")
            },
            new List<CleanupTriggerDecision>(),
            new List<string>(),
            new List<string>());

        string json = JsonSerializer.Serialize(plan, CleanupReportJson.Default.CleanupPlan);

        Assert.Contains("\"DeleteAllRows\"", json);
        Assert.Contains("\"Log\"", json);
        Assert.Contains(Environment.NewLine, json);
    }

    [Fact]
    public void TheRunReportCarriesItsStepsAndNotes()
    {
        var result = new CleanupRunResult(
            Guid.Empty,
            "TestDb",
            "test",
            true,
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch,
            "dry-run",
            0,
            0,
            0,
            0,
            new List<CleanupStepResult> { new(1, "ActivityLog", "DeleteAllRows", "SingleStatement", 1000, 0, "planned", null) },
            new List<CleanupInvariantResult>(),
            new List<string> { "a note for the owner" });

        string json = JsonSerializer.Serialize(result, CleanupReportJson.Default.CleanupRunResult);

        Assert.Contains("a note for the owner", json);
        Assert.Contains("ActivityLog", json);
    }
}