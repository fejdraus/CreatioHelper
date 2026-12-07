using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Services;
using CreatioHelper.Shared.Interfaces;
using CreatioHelper.ViewModels;
using Moq;
using Xunit;

namespace CreatioHelper.Tests.Database;

public class CleanupPlanSiteSwitchTests
{
    private const string SiteA = @"C:\inetpub\siteA";
    private const string SiteB = @"C:\inetpub\siteB";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APlanBuiltForOneSiteIsNeverWrittenToAnother(bool switchTheSite)
    {
        string current = SiteA;
        var written = new List<string>();
        var gate = new TaskCompletionSource<IReadOnlyList<CleanupKeepEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var connectionStrings = new Mock<IConnectionStringsEditor>();
        connectionStrings
            .Setup(c => c.Read(It.IsAny<string>()))
            .Returns((string path) =>
            {
                var data = new ConnectionStringsData { DbType = "MS SQL" };
                string catalog = string.Equals(path, SiteB, StringComparison.OrdinalIgnoreCase) ? "B" : "A";
                data.RawEntries["db"] = $"Data Source=.;Initial Catalog={catalog};Integrated Security=SSPI";
                return data;
            });

        var introspector = new Mock<IDbSchemaIntrospector>();
        introspector
            .Setup(i => i.IntrospectAsync(It.IsAny<string>(), It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Introspection());

        var classifier = new Mock<ICleanupClassifier>();
        classifier
            .Setup(c => c.Classify(It.IsAny<SchemaIntrospectionResult>()))
            .Returns(new List<CleanupTableClassification> { new("Account", CleanupTableClass.Business, "test", "test") });

        var keepResolver = new Mock<ICleanupKeepResolver>();
        keepResolver
            .Setup(k => k.ResolveAsync(It.IsAny<string>(), It.IsAny<SchemaIntrospectionResult>(), It.IsAny<IReadOnlyList<CleanupTableClassification>>(), It.IsAny<CancellationToken>()))
            .Returns(gate.Task);

        var planner = new Mock<ICleanupPlanner>();
        planner
            .Setup(p => p.BuildPlan(It.IsAny<SchemaIntrospectionResult>(), It.IsAny<IReadOnlyList<CleanupTableClassification>>(), It.IsAny<CleanupProfile>(), It.IsAny<IProgress<double>>()))
            .Returns(Plan());

        var executor = new Mock<ICleanupExecutor>();
        executor
            .Setup(e => e.StorePlanAsync(It.IsAny<string>(), It.IsAny<CleanupPlan>(), It.IsAny<CleanupProfile>(), It.IsAny<CancellationToken>()))
            .Callback((string connection, CleanupPlan _, CleanupProfile _, CancellationToken _) =>
            {
                lock (written)
                {
                    written.Add(connection);
                }
            })
            .ReturnsAsync(1);

        var decisions = new Mock<ICleanupDecisionStore>();
        decisions
            .Setup(d => d.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleanupDecisions(
                new List<CleanupTableOverride>(),
                new List<CleanupKeepEntry>(),
                new List<string>(),
                new List<string>()));

        var profiles = new Mock<ICleanupSettingsProfileStore>();
        profiles
            .Setup(p => p.ListAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>());

        var said = new List<string>();
        var output = new Mock<IOutputWriter>();
        output.Setup(w => w.WriteLine(It.IsAny<string>())).Callback((string line) =>
        {
            lock (said)
            {
                said.Add(line);
            }
        });

        var viewModel = new CleanupViewModel(
            introspector.Object,
            classifier.Object,
            planner.Object,
            keepResolver.Object,
            Mock.Of<ICleanupKeepStore>(),
            Mock.Of<ICleanupOverrideStore>(),
            executor.Object,
            decisions.Object,
            profiles.Object,
            connectionStrings.Object,
            Mock.Of<IDialogService>(),
            output.Object,
            Mock.Of<IOperationsService>(),
            () => current,
            () => null);

        var pending = viewModel.BuildPlanCommand.ExecuteAsync(null);
        if (switchTheSite)
        {
            current = SiteB;
        }

        gate.SetResult(new List<CleanupKeepEntry>());
        await pending;

        string[] seen;
        string trail;
        lock (written)
        {
            seen = written.ToArray();
        }

        lock (said)
        {
            trail = string.Join("\n  ", said);
        }

        Assert.DoesNotContain(seen, connection => connection.Contains("Catalog=B", StringComparison.OrdinalIgnoreCase));
        if (!switchTheSite)
        {
            Assert.True(
                Array.Exists(seen, connection => connection.Contains("Catalog=A", StringComparison.OrdinalIgnoreCase)),
                "the plan built for the site that never changed must be written to that site's database. What the view model said:\n  " + trail);
        }
    }

    private static SchemaIntrospectionResult Introspection()
    {
        var table = new CleanupTableInfo("Account", 10, 1, true, false, true, true, true, true, new DateTime(2025, 1, 1), true);
        return new SchemaIntrospectionResult(
            "A", "16.0", DateTimeOffset.UnixEpoch, "fingerprint", CreatioProductInfo.Unknown, null,
            new List<CleanupTableInfo> { table },
            new List<CleanupSectionInfo>(), new List<CleanupForeignKeyInfo>(), new List<CleanupTriggerInfo>(),
            new List<CleanupGuidColumnInfo>(), new List<CleanupPolymorphicPair>(), new List<PersonalDataCarrierInfo>(),
            new OrphanSweepEstimate(0, 0, 0, 0), new SysImageBreakdown(0, 0, 0, 0), new List<string>());
    }

    private static CleanupPlan Plan()
    {
        return new CleanupPlan(
            "A",
            "profile",
            DateTimeOffset.UnixEpoch,
            "fingerprint",
            new List<string> { "Contact", "Account" },
            new List<string>(),
            new List<CleanupPlanStep>
            {
                new(1, "Account", CleanupTableClass.Business, CleanupAction.DeleteAllRows, CleanupStrategy.SingleStatement,
                    null, null, 10, 1, 0, true, null, null, null, "test", null)
            },
            new List<CleanupTriggerDecision>(),
            new List<string>(),
            new List<string>());
    }
}


