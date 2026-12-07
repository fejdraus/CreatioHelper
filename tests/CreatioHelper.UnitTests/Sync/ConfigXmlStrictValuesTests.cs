using System.Xml.Linq;
using CreatioHelper.Domain.Serialization;
using Xunit;

namespace CreatioHelper.Tests.Sync;

public class ConfigXmlStrictValuesTests
{
    private static XElement Root(string inner)
    {
        return XElement.Parse("<configuration version=\"51\">" + inner + "</configuration>");
    }

    [Fact]
    public void AForeignRootIsRefusedInsteadOfReadingAsEmpty()
    {
        var namespaced = XElement.Parse("<configuration xmlns=\"urn:wrong\"><folder id=\"important\" path=\"C:\\data\" /></configuration>");

        var problem = Assert.Throws<FormatException>(() => ConfigXmlMapper.Read(namespaced));

        Assert.Contains("configuration", problem.Message);
    }

    [Fact]
    public void AnUnqualifiedRootIsStillRead()
    {
        var config = ConfigXmlMapper.Read(Root("<folder id=\"important\" path=\"C:\\data\" />"));

        Assert.Single(config.Folders);
    }

    [Fact]
    public void AMissingValueFallsBackAsBefore()
    {
        var config = ConfigXmlMapper.Read(Root("<device id=\"A\" name=\"one\" />"));

        Assert.False(config.Devices[0].Paused);
    }

    [Theory]
    [InlineData("<minDiskFree unit=\"%\" />")]
    [InlineData("<minDiskFree unit=\"%\"></minDiskFree>")]
    [InlineData("<minDiskFree unit=\"%\">   </minDiskFree>")]
    public void AnEmptyDiskFreeKeepsItsDefaultAsTheOldSerializerDid(string element)
    {
        var config = ConfigXmlMapper.Read(Root("<folder id=\"f\" label=\"l\" path=\"p\">" + element + "</folder>"));

        Assert.Equal(1, config.Folders[0].MinDiskFree!.Value);
    }

    [Fact]
    public void AMisspelledDiskFreeIsStillRefused()
    {
        Assert.Throws<FormatException>(() => ConfigXmlMapper.Read(Root("<folder id=\"f\" label=\"l\" path=\"p\"><minDiskFree unit=\"%\">plenty</minDiskFree></folder>")));
    }

    [Fact]
    public void AMissingValueIsStillTheFallback()
    {
        var config = ConfigXmlMapper.Read(Root("<device id=\"A\" name=\"one\" />"));

        Assert.False(config.Devices[0].Paused);
    }

    [Fact]
    public void AnInfiniteDoubleSurvivesTheRoundTrip()
    {
        var written = ConfigXmlMapper.Write(ConfigXmlMapper.Read(Root("<folder id=\"f\" label=\"l\" path=\"p\"><minDiskFree unit=\"%\">INF</minDiskFree></folder>")));

        var again = ConfigXmlMapper.Read(written);

        Assert.True(double.IsPositiveInfinity(again.Folders[0].MinDiskFree!.Value));
    }
    [Fact]
    public void AnEmptyValueIsRefusedJustAsTheOldSerializerDid()
    {
        var problem = Assert.Throws<FormatException>(() => ConfigXmlMapper.Read(Root("<device id=\"A\" name=\"one\"><paused></paused></device>")));

        Assert.Contains("there but empty", problem.Message);
    }

    [Fact]
    public void AMisspelledBooleanIsRefused()
    {
        var problem = Assert.Throws<FormatException>(() => ConfigXmlMapper.Read(Root("<device id=\"A\" name=\"one\"><paused>tru</paused></device>")));

        Assert.Contains("paused", problem.Message);
        Assert.Contains("tru", problem.Message);
    }

    [Fact]
    public void AReadableTimeIsKept()
    {
        var config = ConfigXmlMapper.Read(Root("<device id=\"A\" name=\"one\"><ignoredFolder id=\"f\" label=\"l\" time=\"2026-02-03T04:05:06Z\" /></device>"));

        Assert.Equal(new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc), config.Devices[0].IgnoredFolders[0].Time.ToUniversalTime());
    }

    [Fact]
    public void AMisspelledTimeIsRefused()
    {
        var problem = Assert.Throws<FormatException>(() => ConfigXmlMapper.Read(Root("<device id=\"A\" name=\"one\"><ignoredFolder id=\"f\" label=\"l\" time=\"not-a-date\" /></device>")));

        Assert.Contains("time", problem.Message);
        Assert.Contains("not-a-date", problem.Message);
    }

    [Fact]
    public void AMisspelledNumberIsRefused()
    {
        Assert.Throws<FormatException>(() => ConfigXmlMapper.Read(Root("<folder id=\"f\" label=\"l\" path=\"p\"><copiers>many</copiers></folder>")));
    }
}
