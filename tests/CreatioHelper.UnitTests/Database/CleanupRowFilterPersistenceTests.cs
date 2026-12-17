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
    public async Task AConditionForEveryTableStoredEarlierIsAnnouncedAndTheNextSaveRemovesIt()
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

        Assert.Contains("at most 100 row(s)", viewModel.GeneralConditionWarning, StringComparison.Ordinal);
        Assert.Contains("NOT applied", viewModel.GeneralConditionWarning, StringComparison.Ordinal);

        viewModel.EmptyLogTables = !viewModel.EmptyLogTables;
        for (int attempt = 0; attempt < 80; attempt++)
        {
            await Task.Delay(25);
            lock (written)
            {
                if (written.Contains(new KeyValuePair<string, string>(CleanupRowFilter.MaxRowsOption, string.Empty)))
                {
                    break;
                }
            }
        }

        lock (written)
        {
            Assert.Contains(new KeyValuePair<string, string>("EmptyLogTables", "1"), written);
            Assert.Contains(new KeyValuePair<string, string>(CleanupRowFilter.MaxRowsOption, string.Empty), written);
        }

        for (int attempt = 0; attempt < 80 && viewModel.GeneralConditionWarning is not null; attempt++)
        {
            await Task.Delay(25);
        }

        Assert.Null(viewModel.GeneralConditionWarning);
    }

    [Fact]
    public async Task NothingIsAnnouncedWhenTheStoredConditionForEveryTableIsEmpty()
    {
        var decisions = new Mock<ICleanupDecisionStore>();
        decisions
            .Setup(d => d.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredWithLimit(string.Empty));
        var viewModel = ViewModelWith(decisions.Object);

        await viewModel.ShowStoredDecisionsAsync(quiet: true);

        Assert.Null(viewModel.GeneralConditionWarning);
    }

    [Fact]
    public async Task AnAppliedProfileWithAConditionForEveryTableIsAnnounced()
    {
        var options = new Dictionary<string, string> { [CleanupRowFilter.KeepNewestOption] = "10" };
        var profiles = new Mock<ICleanupSettingsProfileStore>();
        profiles
            .Setup(p => p.LoadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleanupSettingsProfile("nightly", DateTimeOffset.UnixEpoch, [], options, [], [], [], [], [], []));
        var viewModel = ViewModelWith(Mock.Of<ICleanupDecisionStore>(), profiles.Object);
        viewModel.SelectedSettingsProfile = "nightly";

        await viewModel.ApplySettingsProfileCommand.ExecuteAsync(null);

        Assert.StartsWith("The applied profile holds a condition for every table: the newest 10 row(s) stay", viewModel.GeneralConditionWarning, StringComparison.Ordinal);
    }
    [Fact]
    public async Task ThePickerOffersTheSameTwoChoices()
    {
        var id = Guid.NewGuid();
        var resolver = new Mock<ICleanupKeepResolver>();
        resolver
            .Setup(r => r.SearchRecordsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CleanupKeepEntry("Contact", id, "one", "test")]);
        var picker = new KeepPickerViewModel(resolver.Object, "connection", [new KeepPickerSource("Contact", "Contacts", 1)], []);
        await picker.SearchCommand.ExecuteAsync(null);
        var row = picker.Tabs.Single().Records.Single();
        row.IsPicked = true;

        Assert.Equal(ViewModelWith(Mock.Of<ICleanupDecisionStore>()).KeepChoices, picker.KeepChoices);
        Assert.True(picker.Picked.Single().KeepLinkedData);

        row.LinkedData = CleanupKeepText.DropData;

        Assert.False(picker.Picked.Single().KeepLinkedData);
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

    private static CleanupViewModel ViewModelWith(ICleanupDecisionStore decisions, ICleanupSettingsProfileStore? profiles = null)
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
            profiles ?? Mock.Of<ICleanupSettingsProfileStore>(),
            connectionStrings.Object,
            Mock.Of<IDialogService>(),
            Mock.Of<IOutputWriter>(),
            Mock.Of<IOperationsService>(),
            () => "C:\\inetpub\\site",
            () => null);
    }
}