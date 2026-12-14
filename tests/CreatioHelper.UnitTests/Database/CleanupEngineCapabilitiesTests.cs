using CreatioHelper.Domain.Entities.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

public sealed class CleanupEngineCapabilitiesTests
{
    [Theory]
    [InlineData("13.0.5882.1", 2, false, true, false, false)]
    [InlineData("13.0.5882.1", 3, true, true, true, false)]
    [InlineData("14.0.3456.2", 3, true, true, true, true)]
    [InlineData("11.0.7001.0", 2, false, false, false, false)]
    [InlineData("11.0.7001.0", 3, true, true, true, false)]
    public void CapabilitiesFollowTheVersionAndTheEdition(
        string version,
        int engineEdition,
        bool enterprise,
        bool switchPartition,
        bool rebuildOnline,
        bool resumeRebuild)
    {
        var engine = CleanupEngineCapabilities.ForMsSql(version, engineEdition, "edition under test");

        Assert.Equal(enterprise, engine.IsEnterprise);
        Assert.Equal(switchPartition, engine.CanSwitchPartition);
        Assert.Equal(rebuildOnline, engine.CanRebuildIndexOnline);
        Assert.Equal(resumeRebuild, engine.CanResumeIndexRebuild);
        Assert.True(engine.CanTruncate);
        Assert.True(engine.TruncateNeedsConstraintDropped);
        Assert.Equal(5000, engine.LockEscalationThreshold);
    }

    [Fact]
    public void TruncatingASinglePartitionNeedsVersionThirteenAndPartitioning()
    {
        Assert.False(CleanupEngineCapabilities.ForMsSql("12.0.6024.0", 3, "Enterprise").CanTruncatePartitions);
        Assert.True(CleanupEngineCapabilities.ForMsSql("13.0.5882.1", 2, "Standard").CanTruncatePartitions);
        Assert.True(CleanupEngineCapabilities.ForMsSql("16.0.1000.6", 2, "Standard").CanTruncatePartitions);
    }

    [Fact]
    public void StandardCarriesPartitioningOnlyFromTheServicePackThatBroughtIt()
    {
        Assert.False(CleanupEngineCapabilities.ForMsSql("13.0.1601.5", 2, "Standard").CanSwitchPartition);
        Assert.True(CleanupEngineCapabilities.ForMsSql("13.0.4001.0", 2, "Standard").CanSwitchPartition);
        Assert.True(CleanupEngineCapabilities.ForMsSql("13.0.1601.5", 3, "Enterprise").CanSwitchPartition);
        Assert.False(CleanupEngineCapabilities.ForMsSql("13.0.1601.5", 2, "Standard").CanTruncatePartitions);
    }

    [Fact]
    public void WhatIsNotAvailableNamesEveryClosedDoorAndNothingElse()
    {
        var standard2016 = CleanupEngineCapabilities.ForMsSql("13.0.5882.1", 2, "Standard Edition (64-bit)");
        var enterprise2019 = CleanupEngineCapabilities.ForMsSql("15.0.4000.1", 3, "Enterprise Edition (64-bit)");

        Assert.Equal(2, standard2016.WhatIsNotAvailable().Count);
        Assert.Empty(enterprise2019.WhatIsNotAvailable());
        Assert.Equal("Microsoft SQL Server 13.0.5882.1, Standard Edition (64-bit)", standard2016.Describe());
    }

    [Fact]
    public void AnUnreadableVersionLeavesEveryFasterWayClosed()
    {
        var engine = CleanupEngineCapabilities.ForMsSql("not a version", 0, "unknown");

        Assert.Equal(0, engine.MajorVersion);
        Assert.False(engine.CanTruncatePartitions);
        Assert.False(engine.CanSwitchPartition);
        Assert.False(engine.CanDisableLockEscalation);
        Assert.True(engine.CanTruncate);
    }
}
