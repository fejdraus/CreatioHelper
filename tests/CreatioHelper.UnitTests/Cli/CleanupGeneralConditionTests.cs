using CreatioHelper.Application.Interfaces;
using CreatioHelper.Cli.Services;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Shared.Interfaces;
using Moq;
using Xunit;

namespace CreatioHelper.Tests.Cli;

public class CleanupGeneralConditionTests
{
    private readonly Mock<IDbSchemaIntrospector> _introspector = new();
    private readonly Mock<ICleanupExecutor> _executor = new();
    private readonly List<string> _lines = [];

    public CleanupGeneralConditionTests()
    {
        _introspector
            .Setup(i => i.IntrospectAsync(It.IsAny<string>(), It.IsAny<IProgress<double>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the plan is being built"));
    }

    [Fact]
    public async Task APlanIsRefusedWhileAConditionForEveryTableIsStored()
    {
        int code = await CleanupPlanCommand.RunAsync(_introspector.Object, Mock.Of<ICleanupClassifier>(), Mock.Of<ICleanupPlanner>(), Mock.Of<ICleanupKeepResolver>(), Mock.Of<ICleanupKeepStore>(),
            Mock.Of<ICleanupOverrideStore>(), Decisions("10"), Output(), null, "connection", null, null, null, null, null, null, false, false, false, CancellationToken.None);

        Assert.Equal(1, code);
        AssertTheCauseAndTheWayOutAreNamed();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARunIsRefusedWhileAConditionForEveryTableIsStored(bool execute)
    {
        Assert.Equal(1, await RunAsync("10", execute));
        AssertTheCauseAndTheWayOutAreNamed();
    }

    [Fact]
    public async Task ADryRunThatStoppedIsNotARunToCarryOn()
    {
        StoppedRun(dryRun: true, null);

        Assert.Equal(1, await RunAsync("10", true));
    }

    [Fact]
    public async Task AStoppedRunThatCannotCarryOnIsRefused()
    {
        StoppedRun(dryRun: false, "the schema changed");

        Assert.Equal(1, await RunAsync("10", true));
    }

    [Fact]
    public async Task AStoppedRunCarriesOnWithTheConditionsOfItsSteps()
    {
        StoppedRun(dryRun: false, null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync("10", true));
    }

    [Fact]
    public async Task AnEmptyStoredConditionRefusesNothing()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(string.Empty, false));
    }

    private void AssertTheCauseAndTheWayOutAreNamed()
    {
        string line = Assert.Single(_lines);
        Assert.Contains("a condition for every table: the newest 10 row(s) stay", line, StringComparison.Ordinal);
        Assert.Contains("Advanced tab", line, StringComparison.Ordinal);
        Assert.Contains("_ch_cleanup_option", line, StringComparison.Ordinal);
    }

    private void StoppedRun(bool dryRun, string? whyNot)
    {
        _executor.Setup(e => e.ReadOpenRunAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new CleanupOpenRun(Guid.NewGuid(), null!, null!, 1, true, null, dryRun));
        _executor.Setup(e => e.WhyRunCannotContinueAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(whyNot);
    }

    private Task<int> RunAsync(string keepNewest, bool execute)
    {
        return CleanupRunCommand.RunAsync(_introspector.Object, Mock.Of<ICleanupClassifier>(), Mock.Of<ICleanupPlanner>(), Mock.Of<ICleanupKeepResolver>(), Mock.Of<ICleanupKeepStore>(),
            Mock.Of<ICleanupOverrideStore>(), _executor.Object, Decisions(keepNewest), Output(), null, "connection", null, null, null, null, null, null, execute, false, false, false, false, false, false, null, null, CancellationToken.None);
    }

    private IOutputWriter Output()
    {
        var output = new Mock<IOutputWriter>();
        output.Setup(o => o.WriteLine(It.IsAny<string>())).Callback((string line) => _lines.Add(line));
        return output.Object;
    }

    private static ICleanupDecisionStore Decisions(string keepNewest)
    {
        var store = new Mock<ICleanupDecisionStore>();
        store.Setup(s => s.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleanupDecisions([], [], [], [], new Dictionary<string, string> { [CleanupRowFilter.KeepNewestOption] = keepNewest }));
        return store.Object;
    }
}
