using System.Xml.Linq;
using CreatioHelper.Domain.Entities;

namespace CreatioHelper.Infrastructure.Services.Iis;

public static class AppCmdOutputParser
{
    public static IReadOnlyList<IisSite> Parse(string sitesXml, string applicationsXml, string directoriesXml)
    {
        var virtualDirectories = ReadVirtualDirectories(directoriesXml);
        var applications = ReadApplications(applicationsXml, virtualDirectories);

        var sites = new List<IisSite>();
        foreach (var element in Elements(sitesXml, "SITE"))
        {
            var name = Attribute(element, "SITE.NAME");
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var binding = PickBinding(Attribute(element, "bindings"));
            applications.TryGetValue(name, out var owned);

            sites.Add(new IisSite(
                ReadId(element),
                name,
                Attribute(element, "state"),
                binding.Protocol,
                binding.IpAddress,
                binding.Port,
                binding.HostName,
                owned ?? new List<IisApplication>()));
        }

        return sites;
    }

    public static (string Protocol, string IpAddress, string Port, string HostName) PickBinding(string bindings)
    {
        var entries = bindings.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var chosen = entries.FirstOrDefault(e => e.StartsWith("http/", StringComparison.OrdinalIgnoreCase))
            ?? entries.FirstOrDefault(e => e.StartsWith("https/", StringComparison.OrdinalIgnoreCase));

        if (chosen is null)
        {
            return ("http", string.Empty, string.Empty, string.Empty);
        }

        var separator = chosen.IndexOf('/');
        var protocol = chosen[..separator];
        var parts = chosen[(separator + 1)..].Split(':');

        return (
            protocol,
            parts.Length > 0 ? parts[0] : string.Empty,
            parts.Length > 1 ? parts[1] : string.Empty,
            parts.Length > 2 ? parts[2] : string.Empty);
    }

    private static Dictionary<string, List<IisApplication>> ReadApplications(
        string applicationsXml,
        IReadOnlyDictionary<string, List<IisVirtualDirectory>> virtualDirectories)
    {
        var bySite = new Dictionary<string, List<IisApplication>>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in Elements(applicationsXml, "APP"))
        {
            var siteName = Attribute(element, "SITE.NAME");
            if (string.IsNullOrEmpty(siteName))
            {
                continue;
            }

            var appName = Attribute(element, "APP.NAME");
            virtualDirectories.TryGetValue(appName, out var directories);
            directories ??= new List<IisVirtualDirectory>();
            var root = directories.FirstOrDefault(d => d.Path == "/");

            if (!bySite.TryGetValue(siteName, out var list))
            {
                list = new List<IisApplication>();
                bySite[siteName] = list;
            }

            list.Add(new IisApplication(
                Attribute(element, "path"),
                root?.PhysicalPath ?? string.Empty,
                Attribute(element, "APPPOOL.NAME"),
                directories));
        }

        return bySite;
    }

    private static Dictionary<string, List<IisVirtualDirectory>> ReadVirtualDirectories(string directoriesXml)
    {
        var byApp = new Dictionary<string, List<IisVirtualDirectory>>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in Elements(directoriesXml, "VDIR"))
        {
            var appName = Attribute(element, "APP.NAME");
            if (string.IsNullOrEmpty(appName))
            {
                continue;
            }

            if (!byApp.TryGetValue(appName, out var list))
            {
                list = new List<IisVirtualDirectory>();
                byApp[appName] = list;
            }

            list.Add(new IisVirtualDirectory(
                Attribute(element, "path"),
                Expand(Attribute(element, "physicalPath"))));
        }

        return byApp;
    }

    private static string Expand(string path) =>
        string.IsNullOrEmpty(path) ? string.Empty : Environment.ExpandEnvironmentVariables(path);

    private static long ReadId(XElement element) =>
        long.TryParse(Attribute(element, "SITE.ID"), out var id) ? id : 0;

    private static string Attribute(XElement element, string name) =>
        element.Attribute(name)?.Value ?? string.Empty;

    private static IEnumerable<XElement> Elements(string xml, string name)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return Array.Empty<XElement>();
        }

        XDocument document;
        try
        {
            document = XDocument.Parse(xml);
        }
        catch (System.Xml.XmlException)
        {
            return Array.Empty<XElement>();
        }

        return document.Root?.Elements(name) ?? Enumerable.Empty<XElement>();
    }
}
