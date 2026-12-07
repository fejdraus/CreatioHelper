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

public class CleanupStoredDecisionsFailureTests
{
    [Fact]
    public async Task AFailedDecisionReadIsReportedInsteadOfEscapingTheTask()
    {
        var lines = new List<string>();
        var output = new Mock<IOutputWriter>();
        output.Setup(w => w.WriteLine(It.IsAny<string>())).Callback<string>(lines.Add);

        var decisions = new Mock<ICleanupDecisionStore>();
        decisions
            .Setup(d => d.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the database refused the connection"));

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

        await viewModel.ShowStoredDecisionsAsync(quiet: true);

        Assert.Contains(lines, line => line.Contains("the stored decisions could not be read")
            && line.Contains("the database refused the connection"));
    }
}
