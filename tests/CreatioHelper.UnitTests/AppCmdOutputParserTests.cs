using CreatioHelper.Infrastructure.Services.Iis;
using Xunit;

namespace CreatioHelper.Tests;

public class AppCmdOutputParserTests
{
    private const string SitesXml = """
<?xml version="1.0" encoding="UTF-8"?>
<appcmd>
<SITE SITE.NAME="Default Web Site" SITE.ID="1" bindings="net.tcp/808:*,net.msmq/localhost,http/*:80:,net.pipe/*" state="Started" />
<SITE SITE.NAME="Mega" SITE.ID="7" bindings="http/*:8003:" state="Started" />
<SITE SITE.NAME="Secure" SITE.ID="9" bindings="https/10.0.0.5:443:crm.example.com" state="Stopped" />
<SITE SITE.NAME="NoWeb" SITE.ID="12" bindings="net.pipe/*" state="Started" />
</appcmd>
""";

    private const string AppsXml = """
<?xml version="1.0" encoding="UTF-8"?>
<appcmd>
<APP path="/" APP.NAME="Default Web Site/" APPPOOL.NAME="DefaultAppPool" SITE.NAME="Default Web Site" />
<APP path="/" APP.NAME="Mega/" APPPOOL.NAME="Mega" SITE.NAME="Mega" />
<APP path="/0" APP.NAME="Mega/0" APPPOOL.NAME="Mega" SITE.NAME="Mega" />
<APP path="/portal" APP.NAME="Mega/portal" APPPOOL.NAME="MegaPortal" SITE.NAME="Mega" />
</appcmd>
""";

    private const string DirsXml = """
<?xml version="1.0" encoding="UTF-8"?>
<appcmd>
<VDIR physicalPath="C:\inetpub\wwwroot" path="/" APP.NAME="Default Web Site/" VDIR.NAME="Default Web Site/" />
<VDIR physicalPath="R:\Web\Mega" path="/" APP.NAME="Mega/" VDIR.NAME="Mega/" />
<VDIR physicalPath="R:\Web\Mega\Terrasoft.WebApp" path="/" APP.NAME="Mega/0" VDIR.NAME="Mega/0/" />
<VDIR physicalPath="R:\Web\Mega\Portal" path="/" APP.NAME="Mega/portal" VDIR.NAME="Mega/portal/" />
<VDIR physicalPath="R:\Web\Mega\Nested" path="/nested" APP.NAME="Mega/" VDIR.NAME="Mega/nested" />
</appcmd>
""";

    [Fact]
    public void ReadsSitesWithIdStateAndApplications()
    {
        var sites = AppCmdOutputParser.Parse(SitesXml, AppsXml, DirsXml);

        Assert.Equal(4, sites.Count);

        var mega = sites.Single(s => s.Name == "Mega");
        Assert.Equal(7, mega.Id);
        Assert.Equal("Started", mega.State);
        Assert.Equal(3, mega.Applications.Count);
        Assert.Equal(@"R:\Web\Mega", mega.Root!.PhysicalPath);
        Assert.Equal("Mega", mega.Root.PoolName);
        Assert.Equal(@"R:\Web\Mega\Terrasoft.WebApp", mega.Find("/0")!.PhysicalPath);
        Assert.Equal("MegaPortal", mega.Find("/portal")!.PoolName);
    }

    [Fact]
    public void PicksHttpBindingEvenWhenItIsNotFirst()
    {
        var sites = AppCmdOutputParser.Parse(SitesXml, AppsXml, DirsXml);

        var site = sites.Single(s => s.Name == "Default Web Site");
        Assert.Equal("http", site.Protocol);
        Assert.Equal("*", site.IpAddress);
        Assert.Equal("80", site.Port);
        Assert.Equal(string.Empty, site.HostName);
    }

    [Fact]
    public void FallsBackToHttpsAndKeepsHostHeader()
    {
        var sites = AppCmdOutputParser.Parse(SitesXml, AppsXml, DirsXml);

        var site = sites.Single(s => s.Name == "Secure");
        Assert.Equal("https", site.Protocol);
        Assert.Equal("10.0.0.5", site.IpAddress);
        Assert.Equal("443", site.Port);
        Assert.Equal("crm.example.com", site.HostName);
    }

    [Fact]
    public void SiteWithoutWebBindingKeepsEmptyAddress()
    {
        var sites = AppCmdOutputParser.Parse(SitesXml, AppsXml, DirsXml);

        var site = sites.Single(s => s.Name == "NoWeb");
        Assert.Equal("http", site.Protocol);
        Assert.Equal(string.Empty, site.Port);
        Assert.Empty(site.Applications);
    }

    [Fact]
    public void IgnoresVirtualDirectoriesThatAreNotApplicationRoots()
    {
        var sites = AppCmdOutputParser.Parse(SitesXml, AppsXml, DirsXml);

        var mega = sites.Single(s => s.Name == "Mega");
        Assert.DoesNotContain(mega.Applications, a => a.PhysicalPath.EndsWith("Nested", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not xml at all")]
    [InlineData("<appcmd><SITE /></appcmd>")]
    public void BadInputYieldsNoSitesInsteadOfThrowing(string broken)
    {
        var sites = AppCmdOutputParser.Parse(broken, AppsXml, DirsXml);

        Assert.Empty(sites);
    }
}
