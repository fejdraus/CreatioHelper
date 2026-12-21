using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using Moq;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupRecoveryModelTests
{
    [SkippableTheory]
    [InlineData("FULL")]
    [InlineData("BULK_LOGGED")]
    public async Task ARunIsRefusedBeforeAnyRowGoesWhenTheLogKeepsEveryDelete(string model)
    {
        await using var db = await MatrixDatabase.OpenAsync();
        var (introspection, plan, profile) = await FillAsync(db);
        string before = await CountsAsync(db);
        try
        {
            await db.SqlAsync($"ALTER DATABASE CURRENT SET RECOVERY {model}");

            var result = await MatrixDatabase.Executor().ExecuteAsync(db.ConnectionString, introspection, plan, profile, false, false, false, CancellationToken.None);

            Assert.Equal("log-not-simple", result.Status);
            Assert.Contains(result.Notes, note => note.Contains(model, StringComparison.Ordinal) && note.Contains("SIMPLE", StringComparison.Ordinal));
            Assert.Equal(before, await CountsAsync(db));
            Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM sys.tables WHERE name LIKE '[_]ch[_]%'"));
        }
        finally
        {
            await db.SqlAsync("ALTER DATABASE CURRENT SET RECOVERY SIMPLE");
        }
    }

    [SkippableFact]
    public async Task ADryRunGoesOnInFullRecovery()
    {
        await using var db = await MatrixDatabase.OpenAsync();
        var (introspection, plan, profile) = await FillAsync(db);
        try
        {
            await db.SqlAsync("ALTER DATABASE CURRENT SET RECOVERY FULL");

            var result = await MatrixDatabase.Executor().ExecuteAsync(db.ConnectionString, introspection, plan, profile, true, false, false, CancellationToken.None);

            Assert.Equal(CleanupRunStatus.DryRun, result.Status);
        }
        finally
        {
            await db.SqlAsync("ALTER DATABASE CURRENT SET RECOVERY SIMPLE");
        }
    }

    [Fact]
    public async Task ARunIsRefusedWhenTheRecoveryModelCannotBeRead()
    {
        var session = new Mock<ICleanupDbSession>();
        session.SetupGet(s => s.Database).Returns("A");
        session.SetupGet(s => s.Engine).Returns(CleanupEngineCapabilities.ForMsSql("16.0", "test"));
        var sessions = new Mock<ICleanupSessionFactory>();
        sessions.Setup(s => s.OpenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(session.Object);
        var journal = new Mock<ICleanupJournalRepository>(MockBehavior.Strict);
        journal.Setup(j => j.JournalExistsAsync(session.Object, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var schema = new Mock<ICleanupSchemaRepository>(MockBehavior.Strict);
        schema.Setup(s => s.ReadRecoveryModelAsync(session.Object, It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);
        var data = new Mock<ICleanupDataRepository>(MockBehavior.Strict);
        var executor = new CleanupExecutor(null, journal.Object, schema.Object, sessions.Object,
            Mock.Of<ICleanupWorkingSetRepository>(), data.Object, Mock.Of<ICleanupDbErrors>(), Mock.Of<ICleanupMaintenanceRepository>());
        var plan = new CleanupPlan("A", "profile", DateTimeOffset.UnixEpoch, "fingerprint", [], [], [], [], [], []);
        var profile = new CleanupProfile("profile", [], new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, CleanupTableOverride>(), false, false, false, 0);
        var introspection = new SchemaIntrospectionResult("A", "16.0", DateTimeOffset.UnixEpoch, "fingerprint", CreatioProductInfo.Unknown, null,
            [], [], [], [], [], [], [], new OrphanSweepEstimate(0, 0, 0, 0), new SysImageBreakdown(0, 0, 0, 0), []);

        var result = await executor.ExecuteAsync("unused", introspection, plan, profile, false, false, false, CancellationToken.None);

        Assert.Equal("log-not-simple", result.Status);
        journal.Verify(j => j.JournalExistsAsync(session.Object, It.IsAny<CancellationToken>()), Times.Once);
        journal.VerifyNoOtherCalls();
        data.VerifyNoOtherCalls();
    }

    private static async Task<(SchemaIntrospectionResult, CleanupPlan, CleanupProfile)> FillAsync(MatrixDatabase db)
    {
        var settings = CleanupMatrixSettings.Sets[0];
        var rows = MatrixSchema.Rows(settings.Beside);
        await db.FillAsync(rows);
        var profile = settings.Profile(rows);
        var (introspection, plan) = await db.PlanAsync(profile);
        return (introspection, plan, profile);
    }

    private static async Task<string> CountsAsync(MatrixDatabase db)
    {
        return string.Join(",", await db.TextsAsync("SELECT CONCAT(t.name, ':', SUM(p.rows)) FROM sys.tables t JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1) WHERE t.name NOT LIKE '[_]ch[_]%' GROUP BY t.name ORDER BY t.name"));
    }
}
