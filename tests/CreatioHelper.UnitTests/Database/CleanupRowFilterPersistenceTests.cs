using System;
using System.Collections.Generic;
using System.Linq;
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

public class CleanupRowFilterPersistenceTests
{
    [Fact]
    public async Task AnUnreadableLimitDoesNotReplaceTheStoredOne()
    {
        var written = new List<KeyValuePair<string, string>>();
        var decisions = new Mock<ICleanupDecisionStore>();
        decisions
            .Setup(d => d.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredWithLimit("100"));
        decisions
            .Setup(d => d.WriteOptionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string name, string value, CancellationToken _) =>
            {
                lock (written)
                {
                    written.Add(new KeyValuePair<string, string>(name, value));
                }
            })
            .Returns(Task.CompletedTask);

        var viewModel = ViewModelWith(decisions.Object);
        await viewModel.ShowStoredDecisionsAsync(quiet: true);

        viewModel.RowFilterMaxRows = "abc";
        viewModel.EmptyLogTables = !viewModel.EmptyLogTables;
        await SettleAsync(written);

        KeyValuePair<string, string>[] seen;
        lock (written)
        {
            seen = written.ToArray();
        }

        Assert.Contains(seen, pair => string.Equals(pair.Key, "EmptyLogTables", StringComparison.OrdinalIgnoreCase));

        foreach (var pair in seen)
        {
            if (string.Equals(pair.Key, CleanupRowFilter.MaxRowsOption, StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal("100", pair.Value);
            }
        }
    }

    private static async Task SettleAsync(List<KeyValuePair<string, string>> written)
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            await Task.Delay(25);
            lock (written)
            {
                if (written.Count > 0)
                {
                    return;
                }
            }
        }
    }

    private static CleanupDecisions StoredWithLimit(string limit)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["EmptyLogTables"] = "0",
            [CleanupRowFilter.OperatorOption] = CleanupDateOperator.None.ToString(),
            [CleanupRowFilter.DateOption] = string.Empty,
            [CleanupRowFilter.MaxRowsOption] = limit
        };
        return new CleanupDecisions(
            new List<CleanupTableOverride>(),
            new List<CleanupKeepEntry>(),
            new List<string>(),
            new List<string> { "Contact" },
            options);
    }

    private static CleanupViewModel ViewModelWith(ICleanupDecisionStore decisions)
    {
        var connectionStrings = new Mock<IConnectionStringsEditor>();
        var data = new ConnectionStringsData { DbType = "MS SQL" };
        data.RawEntries["db"] = "Data Source=.;Initial Catalog=Creatio;Integrated Security=SSPI";
        connectionStrings.Setup(c => c.Read(It.IsAny<string>())).Returns(data);

        return new CleanupViewModel(
            Mock.Of<IDbSchemaIntrospector>(),
            Mock.Of<ICleanupClassifier>(),
            Mock.Of<ICleanupPlanner>(),
            Mock.Of<ICleanupKeepResolver>(),
            Mock.Of<ICleanupKeepStore>(),
            Mock.Of<ICleanupOverrideStore>(),
            Mock.Of<ICleanupExecutor>(),
            decisions,
            Mock.Of<ICleanupSettingsProfileStore>(),
            connectionStrings.Object,
            Mock.Of<IDialogService>(),
            Mock.Of<IOutputWriter>(),
            Mock.Of<IOperationsService>(),
            () => "C:\\inetpub\\site",
            () => null);
    }
}