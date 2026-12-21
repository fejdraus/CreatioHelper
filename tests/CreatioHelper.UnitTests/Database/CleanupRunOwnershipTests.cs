using System.Reflection;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using CreatioHelper.Services;
using CreatioHelper.Shared.Interfaces;
using CreatioHelper.ViewModels;
using Moq;
using Xunit;

namespace CreatioHelper.Tests.Database;

public sealed class CleanupRunOwnershipTests
{
    [Theory]
    [InlineData("Microsoft SQL Server", "12.0")]
    [InlineData("Microsoft SQL Server", "unknown")]
    [InlineData("PostgreSQL", "17.0")]
    [InlineData("unknown", "unknown")]
    public async Task RejectsUnsupportedSession(string engine, string version)
    {
        var session = new Mock<ICleanupDbSession>();
        session.SetupGet(s => s.Database).Returns("A");
        session.SetupGet(s => s.Engine).Returns(engine == "unknown" ? CleanupEngineCapabilities.Unknown : new CleanupEngineCapabilities(engine, version, "test"));
        var sessions = new Mock<ICleanupSessionFactory>();
        sessions.Setup(s => s.OpenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(session.Object);
        var journal = new Mock<ICleanupJournalRepository>(MockBehavior.Strict);
        var schema = new Mock<ICleanupSchemaRepository>(MockBehavior.Strict);
        var executor = new CleanupExecutor(null, journal.Object, schema.Object, sessions.Object,
            Mock.Of<ICleanupWorkingSetRepository>(), Mock.Of<ICleanupDataRepository>(), Mock.Of<ICleanupDbErrors>(), Mock.Of<ICleanupMaintenanceRepository>());
        var result = await executor.ExecuteAsync("unused", Introspection(), Plan(), Profile(), false, false, false, CancellationToken.None);
        Assert.Equal(CleanupRunStatus.UnsupportedEngine, result.Status);
        journal.VerifyNoOtherCalls();
        schema.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OwningTheLockContinuesDespiteAFreshHeartbeat()
    {
        var journal = new Mock<ICleanupJournalRepository>();
        var schema = new Mock<ICleanupSchemaRepository>();
        var sessions = new Mock<ICleanupSessionFactory>();
        var session = Mock.Of<ICleanupDbSession>(s => s.Database == "A");
        Mock.Get(session).SetupGet(s => s.Engine).Returns(CleanupEngineCapabilities.ForMsSql("16.0", "test"));
        sessions.Setup(s => s.OpenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(session);
        schema.Setup(s => s.TakeRunLockAsync(session, It.IsAny<TimeSpan>(), It.IsAny<Action<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<ICleanupRunLock>(l => l.Held));
        schema.Setup(s => s.ReadFingerprintAsync(session, It.IsAny<CancellationToken>())).ReturnsAsync("fingerprint");
        schema.Setup(s => s.ReadRecoveryModelAsync(session, It.IsAny<CancellationToken>())).ReturnsAsync("SIMPLE");
        var run = Guid.NewGuid();
        journal.Setup(j => j.ReadUnfinishedRunAsync(session, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        journal.Setup(j => j.IsRunAliveAsync(session, run, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        journal.Setup(j => j.ReadClosedRunsWithPendingSchemaChangesAsync(session, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Guid>());
        journal.Setup(j => j.ReadPlanOfRunAsync(session, run, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("continuation reached"));
        var executor = new CleanupExecutor(null, journal.Object, schema.Object, sessions.Object,
            Mock.Of<ICleanupWorkingSetRepository>(), Mock.Of<ICleanupDataRepository>(), Mock.Of<ICleanupDbErrors>(), Mock.Of<ICleanupMaintenanceRepository>());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync("unused", Introspection(), Plan(), Profile(), false, false, true, CancellationToken.None));

        Assert.Equal("continuation reached", error.Message);
    }

    [Theory]
    [InlineData("run-in-progress")]
    [InlineData("database-busy")]
    public async Task ARefusedRunDoesNotReportSuccess(string status)
    {
        var fixture = new Desktop();
        fixture.Executor.Setup(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<SchemaIntrospectionResult>(), It.IsAny<CleanupPlan>(), It.IsAny<CleanupProfile>(), false, false, It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new CleanupRunResult(Guid.Empty, "A", "profile", false, DateTimeOffset.Now, DateTimeOffset.Now, status, 0, 0, 0, 0, [], [], ["another cleanup holds the cleanup lock; wait for it to finish"]));

        await fixture.ViewModel.RunCleanupCommand.ExecuteAsync(null);

        Assert.DoesNotContain(fixture.Said, s => s.Contains("every invariant passed", StringComparison.Ordinal));
        Assert.Contains(fixture.Said, s => s.Contains("holds the cleanup lock", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.ViewModel.RunReport, s => s.Contains("0 of 0 passed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ARunningOrPreparingCleanupCannotStartAnother(bool running, bool preparing)
    {
        var fixture = new Desktop();
        fixture.ViewModel.IsRunning = running;
        fixture.ViewModel.IsPreparing = preparing;

        Assert.False(fixture.ViewModel.CanRunCleanup);
    }

    [Fact]
    public async Task CancellingBlocksStartsEvenWhileTheConfirmationIsOpen()
    {
        var fixture = new Desktop();
        var answer = new TaskCompletionSource<bool>();
        fixture.Dialogs.Setup(d => d.ConfirmAsync(It.IsAny<string>(), It.IsAny<string>())).Returns(answer.Task);
        var cancel = fixture.ViewModel.ResetRunStateCommand.ExecuteAsync(null);
        try
        {
            Assert.False(fixture.ViewModel.CanRunCleanup);
            await fixture.ViewModel.RunCleanupCommand.ExecuteAsync(null);
            fixture.Executor.Verify(e => e.DescribeTransactionLogRiskAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            answer.SetResult(false);
            await cancel;
        }
    }

    [Fact]
    public async Task OnlyAChangedRunStateIsLoggedAgain()
    {
        var fixture = new Desktop();
        var progress = Progress() with { RunInProgress = true, StepsTotal = 100, StepsFinished = 40, HeartbeatAgeSeconds = 13, CurrentTable = "Contact", CurrentStepNumber = 41, CurrentStepSeconds = 13 };
        fixture.Executor.Setup(e => e.ReadProgressAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => progress);
        await fixture.ViewModel.ShowOpenRunAsync();
        progress = progress with { HeartbeatAgeSeconds = 28, CurrentStepSeconds = 28 };
        await fixture.ViewModel.ShowOpenRunAsync();
        Assert.Single(fixture.Said, s => s.Contains("an unfinished run waits here", StringComparison.Ordinal));
        progress = progress with { StepsFinished = 41 };
        await fixture.ViewModel.ShowOpenRunAsync();
        Assert.Equal(2, fixture.Said.Count(s => s.Contains("an unfinished run waits here", StringComparison.Ordinal)));
    }

    private sealed class Desktop
    {
        public Mock<ICleanupExecutor> Executor { get; } = new();
        public Mock<IDialogService> Dialogs { get; } = new();
        public List<string> Said { get; } = [];
        public CleanupViewModel ViewModel { get; }

        public Desktop()
        {
            var connections = new Mock<IConnectionStringsEditor>();
            var data = new ConnectionStringsData { DbType = "MS SQL" };
            data.RawEntries["db"] = "Data Source=.;Initial Catalog=A;Integrated Security=SSPI";
            connections.Setup(c => c.Read(It.IsAny<string>())).Returns(data);
            var output = new Mock<IOutputWriter>();
            output.Setup(o => o.WriteLine(It.IsAny<string>())).Callback((string line) => Said.Add(line));
            Executor.Setup(e => e.ReadOtherSessionsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<string>());
            Executor.Setup(e => e.ReadProgressAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Progress());
            ViewModel = new CleanupViewModel(Mock.Of<IDbSchemaIntrospector>(), Mock.Of<ICleanupClassifier>(), Mock.Of<ICleanupPlanner>(),
                Mock.Of<ICleanupKeepResolver>(), Mock.Of<ICleanupKeepStore>(), Mock.Of<ICleanupOverrideStore>(), Executor.Object,
                Mock.Of<ICleanupDecisionStore>(), Mock.Of<ICleanupSettingsProfileStore>(), connections.Object, Dialogs.Object,
                output.Object, Mock.Of<IOperationsService>(), () => @"C:\site", () => null);
            Set("_plan", Plan());
            Set("_introspection", Introspection());
            Set("_profile", Profile());
            ViewModel.IsContinuation = true;
            ViewModel.PlanHasSteps = true;
            ViewModel.PlanMatchesDecisions = true;
            ViewModel.HasUnsavedDecisions = false;
            ViewModel.ConfirmExecute = true;
        }

        private void Set(string name, object value)
        {
            typeof(CleanupViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ViewModel, value);
        }
    }

    private static CleanupRunProgress Progress() => new(false, false, 0, 0, 0, "", "", "", [], RunId: Guid.Parse("22222222-2222-2222-2222-222222222222"));
    private static CleanupPlan Plan() => new("A", "profile", DateTimeOffset.UnixEpoch, "fingerprint", [], [], [], [], [], []);
    private static CleanupProfile Profile() => new("profile", [], new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, CleanupTableOverride>(), false, false, false, 0);
    private static SchemaIntrospectionResult Introspection() => new("A", "16.0", DateTimeOffset.UnixEpoch, "fingerprint", CreatioProductInfo.Unknown, null,
        [], [], [], [], [], [], [], new OrphanSweepEstimate(0, 0, 0, 0), new SysImageBreakdown(0, 0, 0, 0), []);
}
