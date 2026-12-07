using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Services;
using CreatioHelper.Shared.Interfaces;
using CreatioHelper.ViewModels;
using Moq;
using Xunit;

namespace CreatioHelper.Tests.Database;

public class CleanupStoredPlanGenerationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALatePlanReadIsKeptOnlyWhenTheSiteIsStillTheOneItWasReadFor(bool forgetTheSite)
    {
        var gate = new TaskCompletionSource<CleanupOpenRun?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new Mock<ICleanupExecutor>();
        executor
            .Setup(e => e.ReadLastPlanAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(gate.Task);

        var connectionStrings = new Mock<IConnectionStringsEditor>();
        var data = new ConnectionStringsData { DbType = "MS SQL" };
        data.RawEntries["db"] = "Data Source=.;Initial Catalog=Creatio;Integrated Security=SSPI";
        connectionStrings.Setup(c => c.Read(It.IsAny<string>())).Returns(data);

        var viewModel = new CleanupViewModel(
            Mock.Of<IDbSchemaIntrospector>(),
            Mock.Of<ICleanupClassifier>(),
            Mock.Of<ICleanupPlanner>(),
            Mock.Of<ICleanupKeepResolver>(),
            Mock.Of<ICleanupKeepStore>(),
            Mock.Of<ICleanupOverrideStore>(),
            executor.Object,
            Mock.Of<ICleanupDecisionStore>(),
            Mock.Of<ICleanupSettingsProfileStore>(),
            connectionStrings.Object,
            Mock.Of<IDialogService>(),
            Mock.Of<IOutputWriter>(),
            Mock.Of<IOperationsService>(),
            () => "C:\\inetpub\\site",
            () => null);

        var pending = viewModel.ShowStoredPlanAsync(quiet: true);
        if (forgetTheSite)
        {
            viewModel.ForgetSite();
        }

        gate.SetResult(APlanOfAnotherSite());
        await pending;

        Assert.Equal(!forgetTheSite, viewModel.HasStoredPlan);
    }

    private static CleanupProfile BareProfile()
    {
        return new CleanupProfile(
            "test",
            new[] { "Contact" },
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, CleanupTableOverride>(),
            EmptyLogTables: false,
            EmptyStateTables: false,
            CollectOrphans: false,
            ReloadMaxSurvivorRows: 0,
            ReloadMaxSurvivorShare: 0,
            UnusedBlobMinBytes: 0);
    }

    private static CleanupOpenRun APlanOfAnotherSite()
    {
        var plan = new CleanupPlan(
            "db",
            "profile",
            DateTimeOffset.UnixEpoch,
            "fingerprint",
            new List<string>(),
            new List<string>(),
            new List<CleanupPlanStep>(),
            new List<CleanupTriggerDecision>(),
            new List<string>(),
            new List<string>());

        return new CleanupOpenRun(
            Guid.Parse("33333333-3333-3333-3333-333333333333"),
            plan,
            BareProfile(),
            0,
            false,
            null);
    }
}
