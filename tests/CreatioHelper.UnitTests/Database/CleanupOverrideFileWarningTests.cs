using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

public class CleanupOverrideFileWarningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ch_override_" + Guid.NewGuid().ToString("N"));

    public CleanupOverrideFileWarningTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task ARowWithAConditionCarriesTheWarningForOlderBuilds()
    {
        string written = await WriteAsync(new CleanupRowFilter(CleanupDateOperator.Before, new DateTime(2026, 1, 1), 10));

        Assert.Contains("OlderBuildsIgnoreTheCondition", written);
        Assert.Contains("a build older than this one reads Action", written);
    }

    [Fact]
    public async Task ARowWithoutAConditionCarriesNoWarning()
    {
        string written = await WriteAsync(null);

        Assert.DoesNotContain("a build older than this one reads Action", written);
    }

    private async Task<string> WriteAsync(CleanupRowFilter? filter)
    {
        string path = Path.Combine(_root, "overrides.json");
        var table = new CleanupTableInfo("Account", 10, 1, true, false, true, true, true, true, new DateTime(2025, 1, 1), true);
        var introspection = new SchemaIntrospectionResult(
            "db", "16.0", DateTimeOffset.UnixEpoch, "f", CreatioProductInfo.Unknown, null,
            new List<CleanupTableInfo> { table },
            new List<CleanupSectionInfo>(), new List<CleanupForeignKeyInfo>(), new List<CleanupTriggerInfo>(),
            new List<CleanupGuidColumnInfo>(), new List<CleanupPolymorphicPair>(), new List<PersonalDataCarrierInfo>(),
            new OrphanSweepEstimate(0, 0, 0, 0), new SysImageBreakdown(0, 0, 0, 0), new List<string>());
        var classes = new List<CleanupTableClassification> { new("Account", CleanupTableClass.Business, "test", "test") };
        var plan = new CleanupPlan("db", "p", DateTimeOffset.UnixEpoch, "f",
            new List<string>(), new List<string>(), new List<CleanupPlanStep>(),
            new List<CleanupTriggerDecision>(), new List<string>(), new List<string>());
        var current = new Dictionary<string, CleanupTableOverride>(StringComparer.OrdinalIgnoreCase)
        {
            ["Account"] = new("Account", null, CleanupOverrideAction.Empty, filter)
        };

        await new CleanupOverrideStore().SaveAsync(path, introspection, classes, plan, current, CancellationToken.None);
        return await File.ReadAllTextAsync(path);
    }
}