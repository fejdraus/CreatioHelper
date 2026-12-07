using CreatioHelper.Infrastructure.Services.Windows;
using Xunit;

namespace CreatioHelper.Tests;

public class WindowsQueryReplacementTests
{
    private const string DismTable = """

        Deployment Image Servicing and Management tool
        Version: 10.0.26100.9549

        Image Version: 10.0.26300.9974

        Features listing for package : Microsoft-Windows-Foundation-Package~31bf3856ad364e35~amd64~~10.0.26100.1


        ------------------------------------------- | --------
        Feature Name                                | State
        ------------------------------------------- | --------
        Printing-XPSServices-Features               | Disabled
        TelnetClient                                | Disabled
        IIS-WebServerRole                           | Enabled
        IIS-WebServer                               | Enabled
        MSMQ-Container                              | Enable Pending
        NetFx4-AdvSrvs                              | Enabled

        The operation completed successfully.
        """;

    [Fact]
    public void EnabledFeaturesAreTakenFromTheTable()
    {
        var enabled = DismFeatureTable.ReadEnabled(DismTable);

        Assert.Equal(4, enabled.Count);
        Assert.Contains("IIS-WebServerRole", enabled);
        Assert.Contains("IIS-WebServer", enabled);
        Assert.Contains("NetFx4-AdvSrvs", enabled);
        Assert.Contains("MSMQ-Container", enabled);
        Assert.DoesNotContain("TelnetClient", enabled);
        Assert.DoesNotContain("Feature Name", enabled);
    }

    [Fact]
    public void FeatureLookupIgnoresCase()
    {
        var enabled = DismFeatureTable.ReadEnabled(DismTable);

        Assert.Contains("iis-webserver", enabled);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Error: 0x800f080c")]
    public void BrokenDismOutputYieldsNothing(string? output)
    {
        Assert.Empty(DismFeatureTable.ReadEnabled(output));
    }

    [Fact]
    public void CommandLinesAreReadPerProcessId()
    {
        var output = "1234\tdotnet Terrasoft.Tools.WorkspaceConsole.dll -operation=Build\n"
            + "5678\tdotnet something-else.dll\n";

        var lines = ProcessCommandLines.Parse(output);

        Assert.Equal(2, lines.Count);
        Assert.Contains("WorkspaceConsole", lines[1234]);
        Assert.Equal("dotnet something-else.dll", lines[5678]);
    }

    [Fact]
    public void CommandLineKeepsTabsInsideTheArguments()
    {
        var lines = ProcessCommandLines.Parse("42\tdotnet a.dll\t--flag\n");

        Assert.Equal("dotnet a.dll\t--flag", lines[42]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no tab here")]
    [InlineData("\tmissing id")]
    public void BrokenProcessOutputYieldsNothing(string? output)
    {
        Assert.Empty(ProcessCommandLines.Parse(output));
    }
}
