using System.Collections.Generic;
using CreatioHelper.Domain.Entities;
using Xunit;

namespace CreatioHelper.Tests;

public class IisSiteLookupTests
{
    private static IisSite Site() => new(
        1,
        "Mega",
        "Started",
        "http",
        "*",
        "80",
        string.Empty,
        new List<IisApplication>
        {
            new("/", "C:\\inetpub\\mega", "mega", new List<IisVirtualDirectory>()),
            new("/portal", "C:\\inetpub\\mega\\portal", "portal", new List<IisVirtualDirectory>())
        });

    [Theory]
    [InlineData("/portal")]
    [InlineData("/PORTAL")]
    [InlineData("/Portal")]
    public void AnApplicationIsFoundWhateverTheCase(string path)
    {
        Assert.NotNull(Site().Find(path));
        Assert.Equal("portal", Site().Find(path)!.PoolName);
    }

    [Fact]
    public void AnApplicationThatIsNotThereIsStillNotFound()
    {
        Assert.Null(Site().Find("/missing"));
    }
}