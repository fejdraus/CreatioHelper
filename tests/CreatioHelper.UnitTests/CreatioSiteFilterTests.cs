using CreatioHelper.Domain.Entities;
using CreatioHelper.Services;
using Xunit;

namespace CreatioHelper.Tests;

public class CreatioSiteFilterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ch-sitefilter-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private string Folder(string name, params string[] files)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        foreach (var file in files)
        {
            File.WriteAllText(Path.Combine(path, file), "<configuration />");
        }

        return path;
    }

    private static IisApplication App(string path, string physical, string pool) =>
        new(path, physical, pool, new[] { new IisVirtualDirectory("/", physical) });

    private static IisSite Site(string name, params IisApplication[] applications) =>
        new(7, name, "Started", "http", "*", "8003", string.Empty, applications);

    [Fact]
    public void CreatioSiteIsCollected()
    {
        var root = Folder("Mega", "Web.config", "ConnectionStrings.config");
        var app = Folder(Path.Combine("Mega", "Terrasoft.WebApp"), "Web.config");

        var collected = IisService.CollectCreatioSites(new[]
        {
            Site("Mega",
                App("/", root, "MegaPool"),
                App("/0", app, "MegaPool"))
        });

        var site = Assert.Single(collected);
        Assert.Equal("Mega", site.Name);
        Assert.Equal(root, site.Path);
        Assert.Equal("MegaPool", site.PoolName);
        Assert.Equal("8003", site.Port);
        Assert.Equal("http", site.Protocol);
    }

    [Fact]
    public void SiteWithoutCreatioConfigFilesIsSkipped()
    {
        var root = Folder("Plain", "Web.config");
        var app = Folder(Path.Combine("Plain", "Terrasoft.WebApp"), "Web.config");

        var collected = IisService.CollectCreatioSites(new[]
        {
            Site("Plain",
                App("/", root, "PlainPool"),
                App("/0", app, "PlainPool"))
        });

        Assert.Empty(collected);
    }

    [Fact]
    public void SiteWithoutSubApplicationIsSkipped()
    {
        var root = Folder("NoZero", "Web.config", "ConnectionStrings.config");

        var collected = IisService.CollectCreatioSites(new[]
        {
            Site("NoZero", App("/", root, "Pool"))
        });

        Assert.Empty(collected);
    }

    [Fact]
    public void VirtualApplicationIsCollectedSeparatelyAndKeepsParentPool()
    {
        var root = Folder("Host", "Web.config", "ConnectionStrings.config");
        var zero = Folder(Path.Combine("Host", "Terrasoft.WebApp"), "Web.config");
        var portal = Folder(Path.Combine("Host", "Portal"), "ConnectionStrings.config");

        var collected = IisService.CollectCreatioSites(new[]
        {
            Site("Host",
                App("/", root, "HostPool"),
                App("/0", zero, "HostPool"),
                App("/portal", portal, "PortalPool"))
        });

        Assert.Equal(2, collected.Count);

        var virtualApp = collected.Single(s => s.Name == "Host/portal");
        Assert.Equal(portal, virtualApp.Path);
        Assert.Equal("PortalPool", virtualApp.PoolName);
        Assert.Equal("HostPool", virtualApp.ParentPoolName);
        Assert.True(virtualApp.IsVirtualApp);
    }

    [Fact]
    public void VirtualApplicationWithoutConnectionStringsIsSkipped()
    {
        var root = Folder("Host2", "Web.config", "ConnectionStrings.config");
        var zero = Folder(Path.Combine("Host2", "Terrasoft.WebApp"), "Web.config");
        var other = Folder(Path.Combine("Host2", "Static"));

        var collected = IisService.CollectCreatioSites(new[]
        {
            Site("Host2",
                App("/", root, "Pool"),
                App("/0", zero, "Pool"),
                App("/static", other, "Pool"))
        });

        Assert.Single(collected);
    }
}
