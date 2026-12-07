using System.Collections.Generic;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Services;
using CreatioHelper.Shared.Interfaces;
using CreatioHelper.ViewModels;
using Moq;
using Xunit;

namespace CreatioHelper.Tests.Database;

public class CleanupLegacyConnectionStringTests
{
    private const string Site = @"C:\inetpub\legacy";

    [Theory]
    [InlineData("Data Source=.;Initial Catalog=Creatio;Integrated Security=SSPI;Async=true")]
    [InlineData("Data Source=.;Initial Catalog=Creatio;Integrated Security=SSPI")]
    public void ASiteWhoseStringCarriesALegacyKeywordIsStillCleaned(string raw)
    {
        var said = new List<string>();
        var output = new Mock<IOutputWriter>();
        output.Setup(w => w.WriteLine(It.IsAny<string>())).Callback((string line) => said.Add(line));

        var connectionStrings = new Mock<IConnectionStringsEditor>();
        connectionStrings
            .Setup(c => c.Read(It.IsAny<string>()))
            .Returns(() =>
            {
                var data = new ConnectionStringsData { DbType = "MS SQL" };
                data.RawEntries["db"] = raw;
                return data;
            });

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
            connectionStrings.Object,
            Mock.Of<IDialogService>(),
            output.Object,
            Mock.Of<IOperationsService>(),
            () => Site,
            () => null);

        string? resolved = viewModel.TryGetConnectionString();

        Assert.True(
            resolved is not null,
            "a connection string MS SQL still connects with must not stop the cleanup. What the view model said:\n  "
                + string.Join("\n  ", said));
    }
}
