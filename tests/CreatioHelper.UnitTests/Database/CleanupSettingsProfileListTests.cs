using System.Collections.Generic;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Services;
using CreatioHelper.Shared.Interfaces;
using CreatioHelper.ViewModels;
using Moq;
using Xunit;
using System.Threading.Tasks;

namespace CreatioHelper.Tests.Database;

public class CleanupSettingsProfileListTests
{
    [Fact]
    public async Task AStoreThatListsNoProfilesAtAllLeavesTheListEmpty()
    {
        var said = new List<string>();
        var output = new Mock<IOutputWriter>();
        output.Setup(w => w.WriteLine(It.IsAny<string>())).Callback((string line) => said.Add(line));

        var viewModel = new CleanupViewModel(
            Mock.Of<IDbSchemaIntrospector>(),
            Mock.Of<ICleanupClassifier>(),
            Mock.Of<ICleanupPlanner>(),
            Mock.Of<ICleanupKeepResolver>(),
            Mock.Of<ICleanupKeepStore>(),
            Mock.Of<ICleanupOverrideStore>(),
            Mock.Of<ICleanupExecutor>(),
            Mock.Of<ICleanupDecisionStore>(),
            Mock.Of<ICleanupSettingsProfileStore>(),
            Mock.Of<IConnectionStringsEditor>(),
            Mock.Of<IDialogService>(),
            output.Object,
            Mock.Of<IOperationsService>(),
            () => null,
            () => null);

        await viewModel.RefreshSettingsProfilesAsync();

        Assert.Empty(viewModel.SettingsProfiles);
    }
}
