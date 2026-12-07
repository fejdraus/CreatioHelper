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

public class CleanupSiteGenerationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALateDecisionReadIsDroppedOnlyWhenTheSiteIsGone(bool forgetTheSite)
    {
        var lines = new List<string>();
        var output = new Mock<IOutputWriter>();
        output.Setup(w => w.WriteLine(It.IsAny<string>())).Callback<string>(line =>
        {
            lock (lines)
            {
                lines.Add(line);
            }
        });

        var gate = new TaskCompletionSource<CleanupDecisions>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decisions = new Mock<ICleanupDecisionStore>();
        decisions
            .Setup(d => d.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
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
            Mock.Of<ICleanupExecutor>(),
            decisions.Object,
            Mock.Of<ICleanupSettingsProfileStore>(),
            connectionStrings.Object,
            Mock.Of<IDialogService>(),
            output.Object,
            Mock.Of<IOperationsService>(),
            () => "C:\\inetpub\\site",
            () => null);

        var pending = viewModel.ShowStoredDecisionsAsync();
        if (forgetTheSite)
        {
            viewModel.ForgetSite();
        }

        gate.SetResult(DecisionsOfAnotherSite());
        await pending;

        string[] seen;
        lock (lines)
        {
            seen = lines.ToArray();
        }

        if (forgetTheSite)
        {
            Assert.DoesNotContain(seen, line => line.Contains("decisions read from the database"));
            return;
        }

        Assert.Contains(seen, line => line.Contains("decisions read from the database"));
    }

    private static CleanupDecisions DecisionsOfAnotherSite()
    {
        return new CleanupDecisions(
            new List<CleanupTableOverride>(),
            new List<CleanupKeepEntry>(),
            new List<string>(),
            new List<string> { "Contact", "Account" });
    }
}
