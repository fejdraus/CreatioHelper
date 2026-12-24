using CreatioHelper.Application.Interfaces;
using CreatioHelper.Cli.Services;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Shared.Interfaces;
using Moq;
using Xunit;

namespace CreatioHelper.Tests.Cli;

public class CleanupKeepFileTests
{
    private const string Built = "the plan is being built";

    [Fact]
    public async Task RowsClearedByEveryStepOfATableAddUp()
    {
        var introspector = new Mock<IDbSchemaIntrospector>();
        introspector
            .Setup(i => i.IntrospectAsync(It.IsAny<string>(), It.IsAny<IProgress<double>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SchemaIntrospectionResult("A", "16.0", DateTimeOffset.UnixEpoch, "fingerprint", CreatioProductInfo.Unknown, null,
                [], [], [], [], [], [], [], new OrphanSweepEstimate(0, 0, 0, 0), new SysImageBreakdown(0, 0, 0, 0), []));
        var classifier = new Mock<ICleanupClassifier>();
        classifier.Setup(c => c.Classify(It.IsAny<SchemaIntrospectionResult>())).Returns([]);
        var resolver = new Mock<ICleanupKeepResolver>();
        resolver
            .Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<SchemaIntrospectionResult>(), It.IsAny<IReadOnlyList<CleanupTableClassification>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        CleanupPlanStep Clear(int order, string column, string? userType) => new(order, "SysAdminUnit", CleanupTableClass.Platform, CleanupAction.ClearOrphanReference, CleanupStrategy.ChosenAtRunTime,
            column, "Contact", 10, 1, 0, false, userType is null ? null : "SysAdminUnitTypeValue", userType, null, "test");
        var planner = new Mock<ICleanupPlanner>();
        planner
            .Setup(p => p.BuildPlan(It.IsAny<SchemaIntrospectionResult>(), It.IsAny<IReadOnlyList<CleanupTableClassification>>(), It.IsAny<CleanupProfile>(), It.IsAny<IProgress<double>?>()))
            .Returns(new CleanupPlan("A", "profile", DateTimeOffset.UnixEpoch, "fingerprint", ["Contact"], [],
                [Clear(1, "ContactId", "4"), Clear(2, "ContactId", "5"), Clear(3, "LDAPElementId", null)], [], [], []));
        var executor = new Mock<ICleanupExecutor>();
        executor
            .Setup(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<SchemaIntrospectionResult>(), It.IsAny<CleanupPlan>(), It.IsAny<CleanupProfile>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new CleanupRunResult(Guid.NewGuid(), "A", "profile", true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, CleanupRunStatus.DryRun, 0, 3, 0, 0,
                [new(1, "SysAdminUnit", "ClearOrphanReference", "Batches", 1, 1, "done", null),
                 new(2, "SysAdminUnit", "ClearOrphanReference", "Batches", 1, 1, "done", null),
                 new(3, "SysAdminUnit", "ClearOrphanReference", "Batches", 1, 1, "done", null)], [], []));
        var decisions = new Mock<ICleanupDecisionStore>();
        decisions.Setup(d => d.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new CleanupDecisions([], [], [], []));
        var lines = new List<string>();
        var output = new Mock<IOutputWriter>();
        output.Setup(o => o.WriteLine(It.IsAny<string>())).Callback((string line) => lines.Add(line));

        int code = await CleanupRunCommand.RunAsync(introspector.Object, classifier.Object, planner.Object, resolver.Object, Mock.Of<ICleanupKeepStore>(),
            Mock.Of<ICleanupOverrideStore>(), executor.Object, decisions.Object, output.Object, null, "connection", null, null, null, null, null, null,
            false, false, false, false, false, false, false, null, null, CancellationToken.None);

        Assert.Equal(0, code);
        string changed = Assert.Single(lines, line => line.StartsWith("Rows changed rather than deleted", StringComparison.Ordinal));
        Assert.Contains("at most 3 had a dangling reference cleared over 3 statement(s)", changed, StringComparison.Ordinal);
        Assert.DoesNotContain("counted once per row", changed, StringComparison.Ordinal);
        Assert.Contains("a row changed by several statements counts more than once", changed, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AKeepFileWithoutAMandatoryRecordStillKeepsIt(bool run)
    {
        var account = new CleanupKeepEntry("Account", Guid.NewGuid(), "Our company", "chosen by the owner");
        var user = new CleanupKeepEntry("SysAdminUnit", Guid.NewGuid(), "Integration", "a service user", Mandatory: true);
        var contact = new CleanupKeepEntry("Contact", Guid.NewGuid(), "Integration", "the contact of a service user", Mandatory: true);
        var other = new CleanupKeepEntry("Contact", Guid.NewGuid(), "Someone", "a manager of the account");
        var introspector = new Mock<IDbSchemaIntrospector>();
        introspector
            .Setup(i => i.IntrospectAsync(It.IsAny<string>(), It.IsAny<IProgress<double>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SchemaIntrospectionResult("A", "16.0", DateTimeOffset.UnixEpoch, "fingerprint", CreatioProductInfo.Unknown, null,
                [], [], [], [], [], [], [], new OrphanSweepEstimate(0, 0, 0, 0), new SysImageBreakdown(0, 0, 0, 0), []));
        var classifier = new Mock<ICleanupClassifier>();
        classifier.Setup(c => c.Classify(It.IsAny<SchemaIntrospectionResult>())).Returns([]);
        var resolver = new Mock<ICleanupKeepResolver>();
        resolver
            .Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<SchemaIntrospectionResult>(), It.IsAny<IReadOnlyList<CleanupTableClassification>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([account, user, contact, other]);
        var keepStore = new Mock<ICleanupKeepStore>();
        keepStore.Setup(s => s.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([account, user with { KeepLinkedData = false }]);
        CleanupProfile? profile = null;
        var planner = new Mock<ICleanupPlanner>();
        planner
            .Setup(p => p.BuildPlan(It.IsAny<SchemaIntrospectionResult>(), It.IsAny<IReadOnlyList<CleanupTableClassification>>(), It.IsAny<CleanupProfile>(), It.IsAny<IProgress<double>?>()))
            .Callback((SchemaIntrospectionResult _, IReadOnlyList<CleanupTableClassification> _, CleanupProfile built, IProgress<double>? _) => profile = built)
            .Throws(new InvalidOperationException(Built));
        var decisions = new Mock<ICleanupDecisionStore>();
        decisions.Setup(d => d.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new CleanupDecisions([], [], [CleanupKeepSurvival.Key(contact.Table, contact.Id)], []));
        string keepFile = Path.GetTempFileName();
        try
        {
            var stop = await Assert.ThrowsAsync<InvalidOperationException>(() => run
                ? CleanupRunCommand.RunAsync(introspector.Object, classifier.Object, planner.Object, resolver.Object, keepStore.Object,
                    Mock.Of<ICleanupOverrideStore>(), Mock.Of<ICleanupExecutor>(), decisions.Object, Mock.Of<IOutputWriter>(), null, "connection", null, null, keepFile, null, null, null,
                    false, false, false, false, false, false, false, null, null, CancellationToken.None)
                : CleanupPlanCommand.RunAsync(introspector.Object, classifier.Object, planner.Object, resolver.Object, keepStore.Object,
                    Mock.Of<ICleanupOverrideStore>(), decisions.Object, Mock.Of<IOutputWriter>(), null, "connection", null, null, keepFile, null, null, null,
                    false, false, false, CancellationToken.None));
            Assert.Equal(Built, stop.Message);
        }
        finally
        {
            File.Delete(keepFile);
        }

        Assert.NotNull(profile);
        Assert.Equal([user.Id.ToString()], profile!.KeepIds["SysAdminUnit"]);
        Assert.Equal([contact.Id.ToString()], profile.KeepIds["Contact"]);
        Assert.Equal([user.Id.ToString()], profile.KeepRecordDropDataIds["SysAdminUnit"]);
    }
}
