using CreatioHelper.Domain.Entities.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

public sealed class CleanupEngineCapabilitiesTests
{
    [Fact]
    public void TheServerIsNamedWithItsVersionAndEdition()
    {
        Assert.Equal("Microsoft SQL Server 13.0.5882.1, Standard Edition (64-bit)", CleanupEngineCapabilities.ForMsSql("13.0.5882.1", "Standard Edition (64-bit)").Describe());
    }
}
