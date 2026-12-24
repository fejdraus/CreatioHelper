using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using CreatioHelper.Services;
using CreatioHelper.Shared.Interfaces;
using CreatioHelper.ViewModels;
using Moq;
using Xunit;

namespace CreatioHelper.Tests.Database;

public class CleanupRootNoteTests
{
    private const string NoRoot = "no section is accepted as a root";

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public async Task TheNoRootNoteComesAfterTheStoredDecisionsAndOnlyWhenThePlanAcceptsNoRoot(bool rootStored, bool tableKeptWhole, bool noteExpected)
    {
        var connectionStrings = new Mock<IConnectionStringsEditor>();
        var data = new ConnectionStringsData { DbType = "MS SQL" };
        data.RawEntries["db"] = "Data Source=.;Initial Catalog=A;Integrated Security=SSPI";
        connectionStrings.Setup(c => c.Read(It.IsAny<string>())).Returns(data);

        var introspector = new Mock<IDbSchemaIntrospector>();
        introspector
            .Setup(i => i.IntrospectAsync(It.IsAny<string>(), It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SchemaIntrospectionResult(
                "A", "16.0", DateTimeOffset.UnixEpoch, "fingerprint", CreatioProductInfo.Unknown, null,
                new List<CleanupTableInfo> { new("Account", 10, 1, true, false, true, true, true, true, new DateTime(2025, 1, 1), true) },
                new List<CleanupSectionInfo>(), new List<CleanupForeignKeyInfo>(), new List<CleanupTriggerInfo>(),
                new List<CleanupGuidColumnInfo>(), new List<CleanupPolymorphicPair>(), new List<PersonalDataCarrierInfo>(),
                new OrphanSweepEstimate(0, 0, 0, 0), new SysImageBreakdown(0, 0, 0, 0), new List<string>()));

        var classifier = new Mock<ICleanupClassifier>();
        classifier
            .Setup(c => c.Classify(It.IsAny<SchemaIntrospectionResult>()))
            .Returns(new List<CleanupTableClassification> { new("Account", CleanupTableClass.Business, "test", "test") });

        var keepResolver = new Mock<ICleanupKeepResolver>();
        keepResolver
            .Setup(k => k.ResolveAsync(It.IsAny<string>(), It.IsAny<SchemaIntrospectionResult>(), It.IsAny<IReadOnlyList<CleanupTableClassification>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<CleanupKeepEntry>());

        CleanupPlan? shown = null;
        var planner = new Mock<ICleanupPlanner>();
        planner
            .Setup(p => p.BuildPlan(It.IsAny<SchemaIntrospectionResult>(), It.IsAny<IReadOnlyList<CleanupTableClassification>>(), It.IsAny<CleanupProfile>(), It.IsAny<IProgress<double>>()))
            .Returns((SchemaIntrospectionResult introspection, IReadOnlyList<CleanupTableClassification> classes, CleanupProfile profile, IProgress<double>? progress) =>
                shown = new CleanupPlanner().BuildPlan(introspection, classes, profile, progress));

        var decisions = new Mock<ICleanupDecisionStore>();
        decisions
            .Setup(d => d.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleanupDecisions(
                tableKeptWhole ? new List<CleanupTableOverride> { new("Account", null, CleanupOverrideAction.Keep) } : new List<CleanupTableOverride>(),
                new List<CleanupKeepEntry>(), new List<string> { CleanupKeepSurvival.Key("Account", Guid.NewGuid()) }, rootStored ? new List<string> { "Account" } : new List<string>()));

        var profiles = new Mock<ICleanupSettingsProfileStore>();
        profiles.Setup(p => p.ListAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<string>());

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
            Mock.Of<ICleanupExecutor>(),
            decisions.Object,
            profiles.Object,
            connectionStrings.Object,
            Mock.Of<IDialogService>(),
            output.Object,
            Mock.Of<IOperationsService>(),
            () => @"C:\inetpub\site",
            () => null);

        await viewModel.BuildPlanCommand.ExecuteAsync(null);

        List<string> lines;
        lock (said)
        {
            lines = new List<string>(said);
        }

        Assert.DoesNotContain(lines, line => line.Contains("no section is chosen as a root", StringComparison.Ordinal));
        int read = lines.FindIndex(line => line.Contains("decisions read from the database", StringComparison.Ordinal));
        int note = lines.FindIndex(line => line.Contains(NoRoot, StringComparison.Ordinal));
        Assert.True(read >= 0, string.Join("\n", lines));
        Assert.NotNull(shown);
        Assert.Equal(noteExpected, shown!.AcceptedRoots.Count == 0);
        if (!noteExpected)
        {
            Assert.True(note < 0, string.Join("\n", lines));
        }
        else
        {
            Assert.True(note > read, string.Join("\n", lines));
            Assert.DoesNotContain("nothing else is deleted", lines[note], StringComparison.Ordinal);
            Assert.Equal("[cleanup] no section is accepted as a root: tick Delete data on the sections whose data must go", lines[note]);
        }
    }
}
