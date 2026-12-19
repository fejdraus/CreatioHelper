using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Xunit;

namespace CreatioHelper.Tests.Database;

public sealed class CleanupToolCatalogTests
{
    private static readonly CleanupEngineCapabilities Sql2016 = CleanupEngineCapabilities.ForMsSql("13.0.6500.1", "Enterprise");
    private static readonly CleanupTableTraits Ordinary = new(null, false, false, false, "PK_Table", null);

    [Fact]
    public void MetadataMatchesVersion()
    {
        Assert.True(CleanupToolCatalog.Supports(Sql2016, CleanupSqlFeature.TemporalMetadata));
        Assert.False(CleanupToolCatalog.Supports(Sql2016, CleanupSqlFeature.GraphMetadata));
        Assert.False(CleanupToolCatalog.Supports(Sql2016, CleanupSqlFeature.LedgerMetadata));
        Assert.True(CleanupToolCatalog.Supports(CleanupEngineCapabilities.ForMsSql("14.0", "Standard"), CleanupSqlFeature.GraphMetadata));
        Assert.True(CleanupToolCatalog.Supports(CleanupEngineCapabilities.ForMsSql("16.0", "Standard"), CleanupSqlFeature.LedgerMetadata));
        Assert.False(CleanupToolCatalog.Supports(CleanupEngineCapabilities.Unknown, CleanupSqlFeature.TemporalMetadata));
    }

    [Fact]
    public void ReportsAllLimits()
    {
        var choice = CleanupToolCatalog.Choose(Sql2016, new(100, 99), new("OrderProduct", CleanupStayKind.BySet, 1),
            Ordinary with { HasLiveDeleteTrigger = true, IsTemporal = true, CanAlter = false, HasInsertTrigger = true });

        Assert.Equal(CleanupStrategy.Batches, choice.Strategy);
        string reasons = choice.Describe();
        Assert.Contains("delete trigger", reasons, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("history", reasons, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ALTER", reasons, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("13.0.6500.1")]
    [InlineData("14.0.1")]
    [InlineData("16.0.1")]
    [InlineData("17.0.1")]
    public void CarriesSmallSetsOnSql2016(string version)
    {
        var choice = CleanupToolCatalog.Choose(CleanupEngineCapabilities.ForMsSql(version, "Standard"),
            new(1_622_369_780, 1_622_368_276), new("OrderProduct", CleanupStayKind.BySet, 1504), Ordinary);
        Assert.Equal(CleanupStrategy.Carry, choice.Strategy);
    }

    [Theory]
    [InlineData(0, CleanupStrategy.Truncate)]
    [InlineData(1, CleanupStrategy.Carry)]
    [InlineData(50, CleanupStrategy.Carry)]
    [InlineData(51, CleanupStrategy.Batches)]
    public void ChoosesFirstAllowedTool(int survivors, CleanupStrategy expected)
        => Assert.Equal(expected, CleanupToolCatalog.Choose(Sql2016, new(100, 100 - survivors),
            new("Table", CleanupStayKind.BySet, survivors), Ordinary).Strategy);

    [Fact]
    public void CarriesWithInsertTrigger()
    {
        var traits = Ordinary with { HasInsertTrigger = true };
        Assert.Equal(CleanupStrategy.Carry, CleanupToolCatalog.Choose(Sql2016, new(100, 99), new("T", CleanupStayKind.BySet, 1), traits).Strategy);
        Assert.Equal(CleanupStrategy.Truncate, CleanupToolCatalog.Choose(Sql2016, new(100, 100), new("T", CleanupStayKind.NothingStays), traits).Strategy);
    }

    [Theory]
    [InlineData("Microsoft SQL Server", "12.0")]
    [InlineData("Microsoft SQL Server", "unknown")]
    [InlineData("PostgreSQL", "17.0")]
    [InlineData("Oracle", "19.0")]
    public void RejectsUnknownEngine(string engine, string version)
        => Assert.Throws<NotSupportedException>(() => CleanupToolCatalog.Choose(new(engine, version, ""), new(1, 1), new("T", CleanupStayKind.NothingStays), Ordinary));

    [Fact]
    public void RequiresTriggerPermission()
    {
        CleanupTriggerDecision permission = new("tr", "T", true, false, true, "covered", "replacement");
        Assert.False(CleanupToolCatalog.MaySuspendTrigger("T", "tr", []));
        Assert.False(CleanupToolCatalog.MaySuspendTrigger("T", "tr", [permission with { MayBeDisabled = false }]));
        Assert.False(CleanupToolCatalog.MaySuspendTrigger("T", "tr", [permission with { IsInsteadOf = true }]));
        Assert.False(CleanupToolCatalog.MaySuspendTrigger("other", "tr", [permission]));
        Assert.True(CleanupToolCatalog.MaySuspendTrigger("T", "tr", [permission]));
    }

    [Fact]
    public void LogsServerRefusal()
    {
        var choice = CleanupToolCatalog.Choose(Sql2016, new(100, 99), new("T", CleanupStayKind.BySet, 1), Ordinary, "Carry refused: disk full");
        Assert.Equal(CleanupStrategy.Batches, choice.Strategy);
        Assert.Contains("disk full", choice.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void UsesIdRangesForLargeBatches()
    {
        var traits = Ordinary with { HasLiveDeleteTrigger = true, IdIndex = null, OtherIdIndex = "IX_Id" };
        Assert.Null(CleanupToolCatalog.Choose(Sql2016, new(1_000_000, 999_999), new("T", CleanupStayKind.BySet, 1), traits).IdIndex);
        Assert.Equal("IX_Id", CleanupToolCatalog.Choose(Sql2016, new(1_000_000, 999_999), new("T", CleanupStayKind.BySet, 1), traits, triggerRefused: true).IdIndex);
        Assert.Null(CleanupToolCatalog.Choose(Sql2016, new(100, 99), new("T", CleanupStayKind.BySet, 1), traits).IdIndex);
        Assert.Null(CleanupToolCatalog.Choose(Sql2016, new(1_000_000, 999_999), new("T", CleanupStayKind.BySet, 1), traits with { OtherIdIndex = null }).IdIndex);
    }

    [Fact]
    public void KeepsGeneratedValues()
    {
        var traits = Ordinary with { CannotRestoreValues = true };
        Assert.Equal(CleanupStrategy.Batches, CleanupToolCatalog.Choose(Sql2016, new(100, 99), new("T", CleanupStayKind.BySet, 1), traits).Strategy);
        Assert.Equal(CleanupStrategy.Truncate, CleanupToolCatalog.Choose(Sql2016, new(100, 100), new("T", CleanupStayKind.NothingStays), traits).Strategy);
    }

    [Fact]
    public void ChecksCopyPermissions()
    {
        var choice = CleanupToolCatalog.Choose(Sql2016, new(100, 99), new("T", CleanupStayKind.BySet, 1),
            Ordinary with { CanInsert = false, CanCreateCopy = false });
        Assert.Equal(CleanupStrategy.Batches, choice.Strategy);
        Assert.Contains("INSERT permission", choice.Describe(), StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE", choice.Describe(), StringComparison.Ordinal);
    }
}
