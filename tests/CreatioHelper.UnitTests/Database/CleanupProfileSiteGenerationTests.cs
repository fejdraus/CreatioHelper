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

public class CleanupProfileSiteGenerationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALateProfileLoadIsAppliedOnlyWhenTheSiteIsStillTheOneItWasReadFor(bool forgetTheSite)
    {
        var written = new List<string>();
        var gate = new TaskCompletionSource<CleanupSettingsProfile?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var profiles = new Mock<ICleanupSettingsProfileStore>();
        profiles
            .Setup(p => p.LoadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(gate.Task);

        var decisions = new Mock<ICleanupDecisionStore>();
        decisions
            .Setup(d => d.WriteOptionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, CancellationToken>((connection, option, value, _) =>
            {
                lock (written)
                {
                    written.Add($"{option}={value} into {connection}");
                }
            })
            .Returns(Task.CompletedTask);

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
            Mock.Of<ICleanupExecutor>(),
            decisions.Object,
            profiles.Object,
            connectionStrings.Object,
            Mock.Of<IDialogService>(),
            Mock.Of<IOutputWriter>(),
            Mock.Of<IOperationsService>(),
            () => "C:\\inetpub\\site",
            () => null)
        {
            SelectedSettingsProfile = "nightly"
        };

        var pending = viewModel.ApplySettingsProfileCommand.ExecuteAsync(null);
        if (forgetTheSite)
        {
            viewModel.ForgetSite();
        }

        gate.SetResult(ProfileOfAnotherSite());
        await pending;

        string[] seen;
        lock (written)
        {
            seen = written.ToArray();
        }

        if (forgetTheSite)
        {
            Assert.Empty(seen);
            return;
        }

        Assert.Contains(seen, line => line.StartsWith("ChosenProfile=", StringComparison.Ordinal));
    }

    private static CleanupSettingsProfile ProfileOfAnotherSite()
    {
        return new CleanupSettingsProfile(
            "nightly",
            DateTimeOffset.UnixEpoch,
            new List<string> { "Contact", "Account" },
            new Dictionary<string, string>(),
            new List<string>(),
            new List<string>(),
            new List<string>(),
            new List<CleanupSettingsTableDecision>(),
            new List<CleanupSettingsKeepRecord>(),
            new List<CleanupSettingsRecordRef>(),
            Guid.Parse("11111111-1111-1111-1111-111111111111"));
    }
}
