using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Shared.Utils;
using CreatioHelper.Domain.Entities;

namespace CreatioHelper.Services;

public class IisService
{
    private readonly IIisConfigurationReader _reader;

    public IisService(IIisConfigurationReader reader)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
    }

    public bool IsIisAvailable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\InetStp");
            if (key == null)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return false;
        }

        return _reader.IsAvailable();
    }

    public (string PoolStatus, string SiteStatus) GetLocalStatus(string siteName, string poolName)
    {
        if (!OperatingSystem.IsWindows() || !IsIisAvailable())
        {
            return ("Unknown", "Unknown");
        }

        try
        {
            var poolStatus = string.IsNullOrWhiteSpace(poolName)
                ? "Unknown"
                : _reader.ReadAppPoolStateAsync(poolName).GetAwaiter().GetResult();
            var siteStatus = string.IsNullOrWhiteSpace(siteName)
                ? "Unknown"
                : _reader.ReadSiteStateAsync(siteName).GetAwaiter().GetResult();

            return (
                string.IsNullOrWhiteSpace(poolStatus) ? "Unknown" : poolStatus,
                string.IsNullOrWhiteSpace(siteStatus) ? "Unknown" : siteStatus);
        }
        catch (Exception)
        {
            return ("Unknown", "Unknown");
        }
    }

    public void LoadIisSites(ObservableCollection<IisSiteInfo> iisSites, Action<bool> onCompletion)
    {
        if (!OperatingSystem.IsWindows() || !IsIisAvailable())
        {
            iisSites.Clear();
            onCompletion(false);
            return;
        }

        System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                var results = await ReadCreatioSitesAsync().ConfigureAwait(false);

                Dispatcher.UIThread.Post(() =>
                {
                    iisSites.Clear();
                    foreach (var site in results)
                        iisSites.Add(site);
                    onCompletion(true);
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    iisSites.Clear();
                    iisSites.Add(new IisSiteInfo
                    {
                        Name = $"[Error loading IIS] {ex.Message}",
                        Path = string.Empty,
                        PoolName = string.Empty
                    });
                    onCompletion(false);
                });
            }
        });
    }

    public Task<List<IisSiteInfo>> ReadCreatioSitesAsync()
    {
        return Task.Run(async () =>
        {
            if (!IsIisAvailable())
            {
                throw new InvalidOperationException("IIS is not available.");
            }

            var sites = await _reader.ReadSitesAsync().ConfigureAwait(false);
            return CollectCreatioSites(sites);
        });
    }

    public static List<IisSiteInfo> CollectCreatioSites(IReadOnlyList<IisSite> sites)
    {
        var results = new List<IisSiteInfo>();

        foreach (var site in sites)
        {
            var rootApp = site.Root;
            var subApp = site.Find("/0");
            var sitePath = rootApp?.PhysicalPath ?? string.Empty;
            var subAppPath = subApp?.PhysicalPath ?? string.Empty;
            var poolName = rootApp?.PoolName ?? string.Empty;

            if (!string.IsNullOrEmpty(sitePath) && !string.IsNullOrEmpty(subAppPath) && !string.IsNullOrEmpty(poolName)
                && File.Exists(Path.Combine(subAppPath, "Web.config"))
                && File.Exists(Path.Combine(sitePath, "ConnectionStrings.config"))
                && File.Exists(Path.Combine(sitePath, "Web.config")))
            {
                results.Add(new IisSiteInfo
                {
                    Id = site.Id,
                    Name = site.Name,
                    Path = sitePath,
                    PoolName = poolName,
                    Version = AppVersionHelper.GetAppVersion(sitePath),
                    Port = site.Port,
                    HostName = site.HostName,
                    IpAddress = site.IpAddress,
                    Protocol = site.Protocol
                });
            }

            foreach (var virtualApp in site.Applications.Where(a => a.Path != "/" && a.Path != "/0"))
            {
                var virtualPath = virtualApp.PhysicalPath;
                if (string.IsNullOrEmpty(virtualPath))
                {
                    continue;
                }

                if (!File.Exists(Path.Combine(virtualPath, "ConnectionStrings.config")))
                {
                    continue;
                }

                results.Add(new IisSiteInfo
                {
                    Id = site.Id,
                    Name = $"{site.Name}{virtualApp.Path}",
                    Path = virtualPath,
                    PoolName = virtualApp.PoolName,
                    ParentPoolName = rootApp?.PoolName ?? string.Empty,
                    Version = AppVersionHelper.GetAppVersion(virtualPath),
                    Port = site.Port,
                    HostName = site.HostName,
                    IpAddress = site.IpAddress,
                    Protocol = site.Protocol
                });
            }
        }

        return results;
    }
}
