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

public class CleanupLiveRunResetTests
{
    [Fact]
    public async Task LeavingASiteWithARunElsewhereDoesNotCarryThatRunToTheNextSite()
    {
        var executor = new Mock<ICleanupExecutor>();
        executor
            .Setup(e => e.ReadProgressAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ARunAliveElsewhere());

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

        await viewModel.ShowOpenRunAsync();

        Assert.True(viewModel.HasLiveRunElsewhere);
        Assert.False(viewModel.CanBuildPlan);
        Assert.NotEqual(string.Empty, viewModel.RunStateText);

        viewModel.ForgetSite();

        Assert.False(viewModel.HasLiveRunElsewhere);
        Assert.Equal(string.Empty, viewModel.RunStateText);
        Assert.Equal(string.Empty, viewModel.RunStateLabel);
    }

    private static CleanupRunProgress ARunAliveElsewhere()
    {
        return new CleanupRunProgress(
            true,
            true,
            40,
            100,
            1234,
            "Contact",
            "DeleteLinkedRows",
            "deleting",
            new List<CleanupStepTrace>(),
            40,
            1.5,
            0,
            1234,
            Guid.Parse("22222222-2222-2222-2222-222222222222"));
    }
}
