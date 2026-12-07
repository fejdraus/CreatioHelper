using Xunit;

namespace CreatioHelper.Tests.Live;

public class CleanupLiveTeardownGuardTests
{
    [Theory]
    [InlineData("Data Source=.;Initial Catalog=ch_probe_dryrun;Integrated Security=SSPI", true)]
    [InlineData("Data Source=.;Initial Catalog=AstanaMotorsCRM;Integrated Security=SSPI", false)]
    [InlineData("Data Source=.;Initial Catalog=probe_ch_dryrun;Integrated Security=SSPI", false)]
    [InlineData("Data Source=.;Integrated Security=SSPI", false)]
    [InlineData("", false)]
    [InlineData("this is not a connection string at all;;=", false)]
    public void OnlyAThrowawayDatabaseMayBeEmptied(string connectionString, bool allowed)
    {
        Assert.Equal(allowed, CleanupDryRunLiveTests.IsAThrowaway(connectionString));
    }
}
