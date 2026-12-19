using System;
using System.Collections.Generic;
using System.Linq;
using CreatioHelper.Infrastructure.Services.Updates;
using Xunit;

namespace CreatioHelper.Tests;

public class DesktopUpdateAssetsTests
{
    private static readonly string[] BridgeRelease =
    {
        "CreatioHelper-AOT-Edition-Desktop-linux-x64-1.2.21.zip",
        "CreatioHelper-AOT-Edition-Desktop-win-x64-1.2.21.zip",
        "CreatioHelper-Desktop-linux-x64-1.2.21.zip",
        "CreatioHelper-Desktop-win-x64-1.2.21.zip",
    };

    private static readonly string[] EditionRelease =
    {
        "CreatioHelper-AOT-Edition-Desktop-linux-x64-1.3.0.zip",
        "CreatioHelper-AOT-Edition-Desktop-win-x64-1.3.0.zip",
        "CreatioHelper-SingleFile-Desktop-linux-x64-1.3.0.zip",
        "CreatioHelper-SingleFile-Desktop-win-x64-1.3.0.zip",
    };

    private static bool TheMatcherShippedIn1220(string name, string runtimeIdentifier)
    {
        return name.StartsWith("CreatioHelper-Desktop-", StringComparison.Ordinal)
            && name.Contains(runtimeIdentifier, StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("win-x64")]
    [InlineData("linux-x64")]
    public void TheVersionInTheFieldReachesTheBridgeRelease(string rid)
    {
        var seen = BridgeRelease.Where(name => TheMatcherShippedIn1220(name, rid)).ToList();

        Assert.Equal(new List<string> { $"CreatioHelper-Desktop-{rid}-1.2.21.zip" }, seen);
    }

    [Theory]
    [InlineData("win-x64")]
    [InlineData("linux-x64")]
    public void TheVersionInTheFieldCannotSeeTheEditionRelease(string rid)
    {
        Assert.DoesNotContain(EditionRelease, name => TheMatcherShippedIn1220(name, rid));
    }

    [Theory]
    [InlineData("win-x64", false, "CreatioHelper-SingleFile-Desktop-win-x64-1.3.0.zip")]
    [InlineData("win-x64", true, "CreatioHelper-AOT-Edition-Desktop-win-x64-1.3.0.zip")]
    [InlineData("linux-x64", false, "CreatioHelper-SingleFile-Desktop-linux-x64-1.3.0.zip")]
    [InlineData("linux-x64", true, "CreatioHelper-AOT-Edition-Desktop-linux-x64-1.3.0.zip")]
    public void EachEditionTakesItsOwnArchive(string rid, bool aotEdition, string expected)
    {
        var picked = EditionRelease.Where(name => DesktopUpdateAssets.Matches(name, rid, aotEdition)).ToList();

        Assert.Equal(new List<string> { expected }, picked);
    }

    [Theory]
    [InlineData("win-x64", false, "CreatioHelper-Desktop-win-x64-1.2.21.zip")]
    [InlineData("win-x64", true, "CreatioHelper-AOT-Edition-Desktop-win-x64-1.2.21.zip")]
    [InlineData("linux-x64", false, "CreatioHelper-Desktop-linux-x64-1.2.21.zip")]
    [InlineData("linux-x64", true, "CreatioHelper-AOT-Edition-Desktop-linux-x64-1.2.21.zip")]
    public void TheBridgeReleaseIsReadByEditionToo(string rid, bool aotEdition, string expected)
    {
        var picked = BridgeRelease.Where(name => DesktopUpdateAssets.Matches(name, rid, aotEdition)).ToList();

        Assert.Equal(new List<string> { expected }, picked);
    }
}
