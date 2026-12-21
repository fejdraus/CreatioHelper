using System.Text;
using CreatioHelper.Application.Extensions;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Operations;
using CreatioHelper.Cli;
using ConsoleOutputWriter = CreatioHelper.Cli.Services.ConsoleOutputWriter;
using CleanupIntrospectCommand = CreatioHelper.Cli.Services.CleanupIntrospectCommand;
using CleanupPlanCommand = CreatioHelper.Cli.Services.CleanupPlanCommand;
using CleanupRunCommand = CreatioHelper.Cli.Services.CleanupRunCommand;
using CleanupMaintainCommand = CreatioHelper.Cli.Services.CleanupMaintainCommand;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Infrastructure.Extensions;
using CreatioHelper.Infrastructure.Services;
using CreatioHelper.Infrastructure.Services.Workspace;
using CreatioHelper.Shared.Interfaces;
using CreatioHelper.Shared.Logging;
using CreatioHelper.Infrastructure.Services.Iis;
using CreatioHelper.Shared.Utils;
using Microsoft.Extensions.DependencyInjection;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
return await CliEntryPoint.RunAsync(args);

internal static class CliEntryPoint
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help")
        {
            PrintHelp();
            return args.Length == 0 ? 2 : 0;
        }

        if (args[0] == "--version")
        {
            var ver = typeof(CliEntryPoint).Assembly.GetName().Version?.ToString() ?? "unknown";
            Console.WriteLine($"creatio-helper-cli {ver}");
            return 0;
        }

        var cli = CliArgs.Parse(args);
        bool noColor = cli.HasFlag("no-color");
        bool quiet = cli.HasFlag("quiet");

        OutputWriterHandlers.WriteAction = _ => { };
        OutputWriterHandlers.ClearAction = () => { };

        var services = new ServiceCollection();
        services.AddSingleton<IOutputWriter>(new ConsoleOutputWriter(useColor: !noColor, quiet: quiet));
        services.AddInfrastructureServices();
        services.AddApplication();

        services.Remove(services.First(d => d.ServiceType == typeof(IOutputWriter)));
        services.AddSingleton<IOutputWriter>(new ConsoleOutputWriter(useColor: !noColor, quiet: quiet));

        await using var provider = services.BuildServiceProvider();
        var output = provider.GetRequiredService<IOutputWriter>();

        AppSettings settings = LoadSettings(cli, output);

        await NotifyOnNewerVersionAsync(provider, settings, cli, quiet);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            return (cli.Command?.ToLowerInvariant()) switch
            {
                "redis-clear" => await RunRedisClearAsync(provider, settings, cli, output, cts.Token),
                "iis" => await RunIisAsync(provider, settings, cli, output, cts.Token),
                "lic" => await RunLicAsync(provider, settings, cli, output, cts.Token),
                "restore" => await RunRestoreAsync(provider, settings, cli, output, cts.Token),
                "cleanup-introspect" => await RunCleanupIntrospectAsync(provider, cli, output, cts.Token),
                "cleanup-plan" => await RunCleanupPlanAsync(provider, cli, output, cts.Token),
                "cleanup-run" => await RunCleanupRunAsync(provider, cli, output, cts.Token),
                "cleanup-maintain" => await RunCleanupMaintainAsync(provider, cli, output, cts.Token),
                _ => await RunDeployAsync(provider, settings, cli, output, cts.Token)
            };
        }
        catch (OperationCanceledException)
        {
            output.WriteLine("[INFO] Operation was cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            output.WriteLine($"[ERROR] {ex.Message}");
            return 1;
        }
    }

    internal static bool ShouldCheckForUpdates(AppSettings settings, CliArgs cli, bool quiet)
    {
        if (quiet || cli.HasFlag("no-update-check"))
        {
            return false;
        }

        return settings.UpdateCheckEnabled;
    }

    private static async Task NotifyOnNewerVersionAsync(IServiceProvider provider, AppSettings settings, CliArgs cli, bool quiet)
    {
        if (!ShouldCheckForUpdates(settings, cli, quiet))
        {
            return;
        }

        try
        {
            var check = provider.GetService<ICliUpdateCheck>();
            if (check is null)
            {
                return;
            }

            var newer = await check.GetNewerVersionAsync(settings.UpdateChannel);
            if (newer is null)
            {
                return;
            }

            Console.WriteLine($"A newer version is available: {newer} (current {check.CurrentVersion})");
            Console.WriteLine("https://github.com/fejdraus/CreatioHelper/releases/latest");
            Console.WriteLine();
        }
        catch (Exception)
        {
        }
    }

    private static AppSettings LoadSettings(CliArgs cli, IOutputWriter output)
    {
        var settingsPath = cli.Get("settings");
        if (string.IsNullOrWhiteSpace(settingsPath))
        {
            return new AppSettings();
        }

        if (!File.Exists(settingsPath))
        {
            output.WriteLine($"[ERROR] Settings file not found: {settingsPath}");
            return new AppSettings();
        }

        return AppSettingsService.Load(settingsPath);
    }

    private static async Task<int> RunDeployAsync(IServiceProvider provider, AppSettings settings, CliArgs cli, IOutputWriter output, CancellationToken ct)
    {
        ApplyOverrides(settings, cli);

        if (string.IsNullOrWhiteSpace(settings.SitePath) && string.IsNullOrWhiteSpace(settings.SelectedIisSiteName))
        {
            output.WriteLine("[ERROR] No site is configured. Provide --site <path>, --iis-site <name>, or --settings <path>.");
            return 2;
        }

        var site = ResolveSiteContext(settings, output);
        if (site == null || string.IsNullOrWhiteSpace(site.Path))
        {
            return 2;
        }

        if (!Directory.Exists(site.Path))
        {
            output.WriteLine($"[ERROR] Site path does not exist: {site.Path}");
            return 2;
        }

        if (site.Version == new Version())
        {
            try
            {
                site.Version = AppVersionHelper.GetAppVersion(site.Path);
            }
            catch
            {
                site.Version = new Version();
            }
        }

        bool effectiveIisMode = settings.IsIisMode || !string.IsNullOrWhiteSpace(site.Name);
        var orchestrator = provider.GetRequiredService<IDeploymentOrchestrator>();
        var options = new DeploymentOptions
        {
            SitePath = site.Path,
            SiteVersion = site.Version,
            IsIisMode = effectiveIisMode,
            IisSiteName = site.SiteName,
            IisPoolName = site.PoolName,
            ServiceName = settings.ServiceName,
            PackagesPath = settings.PackagesPath,
            PackagesToDeleteBefore = settings.PackagesToDeleteBefore,
            PackagesToDeleteAfter = settings.PackagesToDeleteAfter,
            PrevalidateBeforeInstall = settings.PrevalidateBeforeInstall,
            ResetUnlockedPackageFlags = settings.ResetUnlockedPackageFlags,
            Compile = ParseCompileMode(cli.Get("compile")),
            Sync = ResolveSyncMode(settings, cli),
            Servers = settings.ServerList.ToArray(),
            HasRemoteServers = settings.IsServerPanelVisible && settings.ServerList.Count > 0,
            SkipRedisClear = cli.HasFlag("no-redis-clear"),
            SkipServerRestart = cli.HasFlag("no-iis-restart"),
            QuickInstall = cli.HasFlag("quick-install")
        };

        var result = await orchestrator.RunAsync(options, NullDeploymentUiCallbacks.Instance, ct).ConfigureAwait(false);
        if (result.Cancelled)
        {
            return 130;
        }
        return result.Success ? 0 : 1;
    }

    private static async Task<int> RunRedisClearAsync(IServiceProvider provider, AppSettings settings, CliArgs cli, IOutputWriter output, CancellationToken ct)
    {
        ApplyOverrides(settings, cli);
        var site = ResolveSiteContext(settings, output);
        if (site == null || string.IsNullOrWhiteSpace(site.Path))
        {
            return 2;
        }

        var factory = provider.GetRequiredService<IRedisManagerFactory>();
        var manager = factory.Create(site.Path);
        bool status = manager.CheckStatus();
        if (!status)
        {
            output.WriteLine("[ERROR] Redis is unavailable.");
            return 1;
        }
        manager.Clear();
        output.WriteLine("[OK] Redis cache cleared.");
        await Task.CompletedTask;
        return 0;
    }

    private static async Task<int> RunIisAsync(IServiceProvider provider, AppSettings settings, CliArgs cli, IOutputWriter output, CancellationToken ct)
    {
        ApplyOverrides(settings, cli);

        var action = cli.SubCommand?.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(action) || (action != "start" && action != "stop" && action != "restart"))
        {
            output.WriteLine("[ERROR] Use: creatio-helper-cli iis start|stop|restart");
            return 2;
        }

        var orchestrator = provider.GetRequiredService<IDeploymentOrchestrator>();
        IEnumerable<ServerInfo> servers = settings.ServerList;

        if (!servers.Any())
        {
            var site = ResolveSiteContext(settings, output);
            var local = BuildLocalServer(site, site?.Name ?? settings.SelectedIisSiteName, serviceName: null);
            if (local is not null)
            {
                servers = new[] { local };
            }
        }

        switch (action)
        {
            case "start":
                await orchestrator.StartAllIisAsync(servers, ct).ConfigureAwait(false);
                break;
            case "stop":
                await orchestrator.StopAllIisAsync(servers, ct).ConfigureAwait(false);
                break;
            case "restart":
                await orchestrator.RestartAllIisAsync(servers, null, ct).ConfigureAwait(false);
                break;
        }

        return 0;
    }

    private static async Task<int> RunLicAsync(IServiceProvider provider, AppSettings settings, CliArgs cli, IOutputWriter output, CancellationToken ct)
    {
        ApplyOverrides(settings, cli);

        var action = cli.SubCommand?.ToLowerInvariant();
        if (action != "load" && action != "request")
        {
            output.WriteLine("[ERROR] Use: creatio-helper-cli lic load|request");
            return 2;
        }

        var site = ResolveSiteContext(settings, output);
        if (site == null || string.IsNullOrWhiteSpace(site.Path))
        {
            return 2;
        }

        var preparer = provider.GetRequiredService<IWorkspacePreparer>();

        if (action == "load")
        {
            var licFile = cli.Get("lic-file");
            if (string.IsNullOrWhiteSpace(licFile))
            {
                output.WriteLine("[ERROR] Provide --lic-file <path>");
                return 2;
            }
            if (!File.Exists(licFile))
            {
                output.WriteLine($"[ERROR] License file not found: {licFile}");
                return 2;
            }
            int code = preparer.LoadLicResponse(site.Path, licFile);
            return code == 0 ? 0 : 1;
        }
        else
        {
            var destination = cli.Get("destination");
            var customerId = cli.Get("customer-id");
            if (string.IsNullOrWhiteSpace(destination))
            {
                output.WriteLine("[ERROR] Provide --destination <path>");
                return 2;
            }
            if (string.IsNullOrWhiteSpace(customerId))
            {
                output.WriteLine("[ERROR] Provide --customer-id <id>");
                return 2;
            }
            var fileName = cli.Get("file-name") ?? string.Empty;
            int code = preparer.SaveLicenseRequest(site.Path, destination, customerId, fileName);
            return code == 0 ? 0 : 1;
        }
    }

    private static bool CleanupDatabaseIsSupported(IServiceProvider provider, CliArgs cli, IOutputWriter output)
    {
        string? connectionString = cli.Get("connection");
        string dbType = string.Empty;
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            string? sitePath = cli.Get("site");
            if (string.IsNullOrWhiteSpace(sitePath))
            {
                return true;
            }

            var data = provider.GetRequiredService<IConnectionStringsEditor>().Read(sitePath);
            dbType = data.DbType;
            data.RawEntries.TryGetValue("db", out connectionString);
        }

        string? problem = CleanupDatabaseSupport.Describe(dbType, connectionString ?? string.Empty);
        if (problem is null)
        {
            return true;
        }

        output.WriteLine("[ERROR] " + problem);
        return false;
    }

    private static async Task<bool> StopSiteForCleanupAsync(IServiceProvider provider, CliArgs cli, IOutputWriter output, CancellationToken ct)
    {
        string? sitePath = cli.Get("site");
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            output.WriteLine("[WARN] No --site is given, so nothing of this machine was stopped: stop by hand every node that serves this database, or the rows it writes break the plan.");
            return true;
        }

        IisSiteInfo? served;
        try
        {
            served = FindIisSiteByPath(sitePath);
        }
        catch (Exception ex)
        {
            output.WriteLine($"[ERROR] The cleanup does not go on: the IIS configuration of this machine cannot be read, so the site serving {sitePath} cannot be stopped ({ex.Message.Trim()}). Run this command as an administrator, or stop the site and its application pool by hand.");
            return false;
        }

        var localServer = BuildLocalServer(served, served?.Name, cli.Get("service-name"));
        if (localServer is null)
        {
            output.WriteLine($"[WARN] Nothing of this machine was found to serve {sitePath}, so nothing was stopped: stop by hand every node that serves this database, or the rows it writes break the plan.");
            return true;
        }

        string what = !string.IsNullOrWhiteSpace(localServer.ServiceName)
            ? $"service {localServer.ServiceName}"
            : string.IsNullOrWhiteSpace(localServer.SiteName)
                ? $"pool {localServer.PoolName}, the site itself is left alone because this one is an application nested in it"
                : $"site {localServer.SiteName}, pool {localServer.PoolName}";
        output.WriteLine($"[INFO] Stopping what serves this database, and waiting until it is fully stopped, so that the database does not change between the plan and the run: {what}");

        var orchestrator = provider.GetRequiredService<IDeploymentOrchestrator>();
        bool stopped = await orchestrator.StopLocalServerAsync(localServer, sitePath, localServer.ServiceName, ct);
        if (!stopped)
        {
            output.WriteLine($"[ERROR] The cleanup does not go on: {what} did not reach the stopped state, and a running site writes rows the plan cannot see.");
            return false;
        }

        output.WriteLine("[INFO] It stays stopped when the cleanup finishes: start it by hand once the database is the way its owner wants it.");
        return true;
    }

    private static async Task<int> RunCleanupRunAsync(IServiceProvider provider, CliArgs cli, IOutputWriter output, CancellationToken ct)
    {
        if (!CleanupDatabaseIsSupported(provider, cli, output))
        {
            return 2;
        }

        if (!await StopSiteForCleanupAsync(provider, cli, output, ct))
        {
            return 1;
        }

        return await CleanupRunCommand.RunAsync(
            provider.GetRequiredService<IDbSchemaIntrospector>(),
            provider.GetRequiredService<ICleanupClassifier>(),
            provider.GetRequiredService<ICleanupPlanner>(),
            provider.GetRequiredService<ICleanupKeepResolver>(),
            provider.GetRequiredService<ICleanupKeepStore>(),
            provider.GetRequiredService<ICleanupOverrideStore>(),
            provider.GetRequiredService<ICleanupExecutor>(),
            provider.GetRequiredService<ICleanupDecisionStore>(),
            output,
            cli.Get("site"),
            cli.Get("connection"),
            cli.Get("roots"),
            cli.Get("out"),
            cli.Get("keep-file"),
            cli.Get("keep-out"),
            cli.Get("tables-file"),
            cli.Get("tables-out"),
            cli.HasFlag("execute"),
            cli.HasFlag("cancel-open-run"),
            cli.HasFlag("remove-journal"),
            cli.HasFlag("resume"),
            cli.HasFlag("keep-logs"),
            cli.HasFlag("keep-state"),
            cli.HasFlag("keep-orphans"),
            cli.Get("after-run"),
            cli.Get("broker"),
            ct);
    }

    private static async Task<int> RunCleanupMaintainAsync(IServiceProvider provider, CliArgs cli, IOutputWriter output, CancellationToken ct)
    {
        if (!CleanupDatabaseIsSupported(provider, cli, output))
        {
            return 2;
        }

        return await CleanupMaintainCommand.RunAsync(
            provider.GetRequiredService<ICleanupExecutor>(),
            provider.GetRequiredService<ICleanupDecisionStore>(),
            output,
            cli.Get("site"),
            cli.Get("connection"),
            cli.Get("after-run"),
            cli.Get("broker"),
            ct);
    }

    private static async Task<int> RunCleanupPlanAsync(IServiceProvider provider, CliArgs cli, IOutputWriter output, CancellationToken ct)
    {
        if (!CleanupDatabaseIsSupported(provider, cli, output))
        {
            return 2;
        }

        if (!await StopSiteForCleanupAsync(provider, cli, output, ct))
        {
            return 1;
        }

        return await CleanupPlanCommand.RunAsync(
            provider.GetRequiredService<IDbSchemaIntrospector>(),
            provider.GetRequiredService<ICleanupClassifier>(),
            provider.GetRequiredService<ICleanupPlanner>(),
            provider.GetRequiredService<ICleanupKeepResolver>(),
            provider.GetRequiredService<ICleanupKeepStore>(),
            provider.GetRequiredService<ICleanupOverrideStore>(),
            provider.GetRequiredService<ICleanupDecisionStore>(),
            output,
            cli.Get("site"),
            cli.Get("connection"),
            cli.Get("roots"),
            cli.Get("out"),
            cli.Get("keep-file"),
            cli.Get("keep-out"),
            cli.Get("tables-file"),
            cli.Get("tables-out"),
            cli.HasFlag("keep-logs"),
            cli.HasFlag("keep-state"),
            cli.HasFlag("keep-orphans"),
            ct);
    }

    private static async Task<int> RunCleanupIntrospectAsync(IServiceProvider provider, CliArgs cli, IOutputWriter output, CancellationToken ct)
    {
        if (!CleanupDatabaseIsSupported(provider, cli, output))
        {
            return 2;
        }

        var introspector = provider.GetRequiredService<IDbSchemaIntrospector>();
        var classifier = provider.GetRequiredService<ICleanupClassifier>();
        return await CleanupIntrospectCommand.RunAsync(
            introspector,
            classifier,
            output,
            cli.Get("site"),
            cli.Get("connection"),
            cli.Get("out"),
            ct);
    }

    private static async Task<int> RunRestoreAsync(IServiceProvider provider, AppSettings settings, CliArgs cli, IOutputWriter output, CancellationToken ct)
    {
        ApplyOverrides(settings, cli);

        var site = ResolveSiteContext(settings, output);
        if (site == null || string.IsNullOrWhiteSpace(site.Path))
        {
            return 2;
        }

        var backupService = provider.GetRequiredService<IConfigurationBackupService>();
        var backup = backupService.Read(site.Path);

        output.WriteLine($"Backup directory: {backup.Path}");
        if (!backup.Exists)
        {
            output.WriteLine("[ERROR] Backup directory not found.");
            return 1;
        }

        output.WriteLine($"Created on: {backup.CreatedOn:yyyy-MM-dd HH:mm:ss}");
        output.WriteLine($"Packages to roll back ({backup.ChangedPackages.Count}):");
        foreach (var package in backup.ChangedPackages)
        {
            output.WriteLine($"  {package.Name} ({package.SizeBytes / 1024} KB)");
        }

        output.WriteLine($"Packages to remove ({backup.PackagesToRemove.Count}):");
        foreach (var entry in backup.PackagesToRemove)
        {
            output.WriteLine($"  {entry.Name}");
        }

        if (cli.HasFlag("list"))
        {
            return 0;
        }

        if (backup.IsEmpty)
        {
            output.WriteLine("[ERROR] Backup contains nothing to restore.");
            return 1;
        }

        if (!backupService.IsRestoreSupported(site.Path))
        {
            output.WriteLine($"[ERROR] Restore requires Creatio {Constants.MinimumVersionForRestoreConfiguration} or later.");
            return 1;
        }

        if (!cli.HasFlag("yes"))
        {
            output.WriteLine("[ERROR] Restore overwrites current packages and cannot be undone. Re-run with --yes to confirm.");
            return 2;
        }

        bool effectiveIisMode = settings.IsIisMode || !string.IsNullOrWhiteSpace(site.Name);
        var orchestrator = provider.GetRequiredService<IDeploymentOrchestrator>();
        var options = new RestoreConfigurationOptions
        {
            SitePath = site.Path,
            IsIisMode = effectiveIisMode,
            IisSiteName = site.SiteName,
            IisPoolName = site.PoolName,
            ServiceName = settings.ServiceName,
            InstallPackageData = !cli.HasFlag("no-package-data"),
            IgnoreSqlScriptBackwardCompatibilityCheck = cli.HasFlag("ignore-sql-compatibility"),
            Compile = ParseCompileMode(cli.Get("compile")),
            Servers = settings.ServerList.ToArray(),
            HasRemoteServers = settings.IsServerPanelVisible && settings.ServerList.Count > 0,
            SkipRedisClear = cli.HasFlag("no-redis-clear")
        };

        var result = await orchestrator.RestoreConfigurationAsync(options, NullDeploymentUiCallbacks.Instance, ct).ConfigureAwait(false);
        if (result.Cancelled)
        {
            return 130;
        }
        return result.Success ? 0 : 1;
    }

    private static void ApplyOverrides(AppSettings s, CliArgs cli)
    {
        if (cli.Get("site") is { Length: > 0 } sitePath)
        {
            s.SitePath = sitePath;
            s.IsIisMode = false;
        }
        if (cli.Get("iis-site") is { Length: > 0 } iisSite)
        {
            s.SelectedIisSiteName = iisSite;
            s.IsIisMode = true;
        }
        if (cli.Get("service-name") is { } svc) s.ServiceName = svc;
        if (cli.Get("packages-path") is { } pkg) s.PackagesPath = pkg;
        if (cli.Get("delete-before") is { } db) s.PackagesToDeleteBefore = db;
        if (cli.Get("delete-after") is { } da) s.PackagesToDeleteAfter = da;
        if (cli.Get("prevalidate") is { } prev && bool.TryParse(prev, out var pb)) s.PrevalidateBeforeInstall = pb;
        if (cli.Get("reset-unlocked-flags") is { } ruf && bool.TryParse(ruf, out var rufv))
        {
            s.ResetUnlockedPackageFlags = rufv;
        }
        else if (cli.HasFlag("reset-unlocked-flags"))
        {
            s.ResetUnlockedPackageFlags = true;
        }

        var serverArgs = cli.GetAll("server");
        if (serverArgs.Length > 0)
        {
            s.ServerList.Clear();
            foreach (var arg in serverArgs)
            {
                var server = ParseServerArg(arg);
                if (server != null)
                {
                    s.ServerList.Add(server);
                }
            }
            s.IsServerPanelVisible = true;
            s.EnableFileCopySynchronization = true;
        }

        if (cli.Get("sync-folders") is { Length: > 0 } syncFolders)
        {
            var paths = syncFolders
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            foreach (var server in s.ServerList)
            {
                server.FileCopyFolderPaths = paths;
            }
        }

        if (cli.Get("sync-exclude") is { Length: > 0 } syncExclude)
        {
            var patterns = syncExclude
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            foreach (var server in s.ServerList)
            {
                server.FileCopyExcludePatterns = patterns;
            }
        }
    }

    private static ServerInfo? ParseServerArg(string arg)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in arg.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0)
            {
                dict[part[..eq].Trim()] = part[(eq + 1)..].Trim();
            }
        }

        if (!dict.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var server = new ServerInfo { Name = name };
        if (dict.TryGetValue("host", out var host)) server.SshHost = host;
        if (dict.TryGetValue("port", out var portStr) && int.TryParse(portStr, out var port)) server.SshPort = port;
        if (dict.TryGetValue("user", out var user)) server.SshUser = user;
        if (dict.TryGetValue("pass", out var pass)) server.SshPassword = pass;
        if (dict.TryGetValue("key", out var key)) server.SshKeyPath = key;
        if (dict.TryGetValue("path", out var path)) server.NetworkPath = path;
        if (dict.TryGetValue("service", out var service)) server.ServiceName = service;
        if (dict.TryGetValue("sudo", out var sudo) && sudo == "true") server.SshSudoEnabled = true;
        if (dict.TryGetValue("owner", out var owner)) server.SshSudoOwner = owner;
        if (dict.TryGetValue("sudo-pass", out var sudoPass)) server.SshSudoPassword = sudoPass;
        return server;
    }

    private static ServerInfo? BuildLocalServer(IisSiteInfo? site, string? resolvedName, string? serviceName)
    {
        if (!string.IsNullOrWhiteSpace(resolvedName))
        {
            return new ServerInfo
            {
                Name = new CreatioHelper.Domain.ValueObjects.ServerName(Environment.MachineName),
                SiteName = site is not null ? site.SiteName : resolvedName,
                PoolName = site?.PoolName ?? string.Empty
            };
        }

        if (!string.IsNullOrWhiteSpace(serviceName))
        {
            return new ServerInfo
            {
                Name = new CreatioHelper.Domain.ValueObjects.ServerName(Environment.MachineName),
                ServiceName = serviceName
            };
        }

        return null;
    }

    private static IisSiteInfo? ResolveSiteContext(AppSettings s, IOutputWriter output)
    {
        if (s.IsIisMode && !string.IsNullOrWhiteSpace(s.SelectedIisSiteName))
        {
            if (!OperatingSystem.IsWindows())
            {
                output.WriteLine("[ERROR] IIS mode requires Windows. Provide --site <path> instead.");
                return null;
            }

            try
            {
                return ResolveIisSiteByName(s.SelectedIisSiteName!);
            }
            catch (Exception ex)
            {
                output.WriteLine($"[ERROR] Cannot resolve IIS site '{s.SelectedIisSiteName}': {ex.Message}");
                return null;
            }
        }

        if (!string.IsNullOrWhiteSpace(s.SitePath) && OperatingSystem.IsWindows())
        {
            try
            {
                var match = FindIisSiteByPath(s.SitePath);
                if (match != null)
                {
                    return match;
                }
            }
            catch
            {
            }
        }

        return new IisSiteInfo { Path = s.SitePath ?? string.Empty };
    }

    private static IReadOnlyList<IisSite>? _iisSites;

    private static IReadOnlyList<IisSite> IisSites()
    {
        _iisSites ??= new AppCmdIisReader().ReadSitesAsync().GetAwaiter().GetResult();
        return _iisSites;
    }

    private static IisSiteInfo? FindIisSiteByPath(string sitePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sitePath));
        foreach (var site in IisSites())
        {
            foreach (var app in site.Applications)
            {
                foreach (var directory in app.VirtualDirectories)
                {
                    if (string.IsNullOrWhiteSpace(directory.PhysicalPath))
                    {
                        continue;
                    }

                    var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory.PhysicalPath));
                    if (string.Equals(current, normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        return new IisSiteInfo
                        {
                            Name = app.Path != "/" ? $"{site.Name}{app.Path}" : site.Name,
                            Path = sitePath,
                            PoolName = app.PoolName
                        };
                    }
                }
            }
        }

        return null;
    }

    private static IisSiteInfo ResolveIisSiteByName(string input)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("IIS is only supported on Windows.");
        }

        var slashIdx = input.IndexOf('/');
        string siteName = slashIdx > 0 ? input[..slashIdx] : input;
        string appPath = slashIdx > 0 ? input[slashIdx..] : "/";

        var site = IisSites().FirstOrDefault(s => string.Equals(s.Name, siteName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"IIS site '{siteName}' not found.");
        var app = site.Find(appPath)
            ?? throw new InvalidOperationException($"Application '{appPath}' not found in IIS site '{siteName}'.");

        var physical = app.PhysicalPath;
        Version version = new();
        if (!string.IsNullOrWhiteSpace(physical) && Directory.Exists(physical))
        {
            try { version = AppVersionHelper.GetAppVersion(physical); } catch (Exception ex) { Console.Error.WriteLine($"Could not read the product version in {physical}: {ex.Message}"); }
        }

        return new IisSiteInfo
        {
            Name = input,
            Path = physical,
            PoolName = app.PoolName,
            Version = version
        };
    }

    private static CompileMode ParseCompileMode(string? value)
    {
        return (value?.ToLowerInvariant()) switch
        {
            "full" => CompileMode.Full,
            "extra" => CompileMode.Extra,
            "incremental" => CompileMode.Incremental,
            "fast" => CompileMode.Fast,
            "none" => CompileMode.None,
            _ => CompileMode.Default
        };
    }

    private static SyncMode ResolveSyncMode(AppSettings settings, CliArgs cli)
    {
        var raw = cli.Get("sync")?.ToLowerInvariant();
        if (raw != null)
        {
            return raw switch
            {
                "files" => SyncMode.FileCopy,
                "syncthing" => SyncMode.Syncthing,
                _ => SyncMode.None
            };
        }
        if (settings.UseSyncthingForSync) return SyncMode.Syncthing;
        if (settings.EnableFileCopySynchronization) return SyncMode.FileCopy;
        return SyncMode.None;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("creatio-helper-cli — Creatio deployment CLI");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  creatio-helper-cli [options]                            Run deployment (only steps with non-empty values)");
        Console.WriteLine("  creatio-helper-cli redis-clear [options]                Clear Redis cache");
        Console.WriteLine("  creatio-helper-cli iis start|stop|restart [options]     Manage IIS pools/sites");
        Console.WriteLine("  creatio-helper-cli lic load [options]                   Load license response file into Creatio");
        Console.WriteLine("  creatio-helper-cli lic request [options]                Save license request file from Creatio");
        Console.WriteLine("  creatio-helper-cli restore --list [options]             Show what the last package installation backed up");
        Console.WriteLine("  creatio-helper-cli restore --yes [options]              Roll back to the state before the last package installation");
        Console.WriteLine("  creatio-helper-cli cleanup-introspect [options]         Read the database schema: tables, references, triggers, identifier anomalies");
        Console.WriteLine("  creatio-helper-cli cleanup-plan [options]               Build the cleanup plan and the two decision files, change nothing");
        Console.WriteLine("  creatio-helper-cli cleanup-run [options]                Run the cleanup plan (dry run unless --execute is given)");
        Console.WriteLine("  creatio-helper-cli cleanup-maintain [options]           Shrink the files and rebuild indexes without a cleanup");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --settings <path>            Load AppSettings from JSON (same format as Desktop settings.json)");
        Console.WriteLine("  --site <path>                Filesystem site path (overrides settings)");
        Console.WriteLine("  --iis-site <name>            IIS site name (Windows only)");
        Console.WriteLine("  --service-name <name>        Windows service name (Folder mode)");
        Console.WriteLine("  --packages-path <path>       Install packages from path");
        Console.WriteLine("  --delete-before \"A,B\"        Delete packages before installation");
        Console.WriteLine("  --delete-after  \"A,B\"        Delete packages after installation");
        Console.WriteLine("  --prevalidate true|false     Prevalidate before install");
        Console.WriteLine("  --reset-unlocked-flags       Reset IsLocked/IsChanged on unlocked packages (locked are reset by default)");
        Console.WriteLine("  --compile incremental|fast|full|extra   Compile strategy (default: full if packages, incremental otherwise)");
        Console.WriteLine("                                    fast and full use web Build/Rebuild and require Creatio 8.0.10 or later");
        Console.WriteLine("                                    extra is a documented full self-healing rebuild on any version");
        Console.WriteLine("  --sync none|files|syncthing  Sync mode for multi-server");
        Console.WriteLine("  --sync-folders \"A,B\"          Relative folder paths to sync (e.g. \"Terrasoft.Configuration,Terrasoft.WebApp/conf\")");
        Console.WriteLine("  --server \"name=X,...\"         Add target server (repeatable; replaces ServerList from settings)");
        Console.WriteLine("                               Keys: name, host, port, user, pass, key, path, service, sudo, owner");
        Console.WriteLine("                               sudo=true         upload via /tmp then sudo mv (for Linux targets with PermitRootLogin no)");
        Console.WriteLine("                               sudo-pass=PWD     sudo password (if not using NOPASSWD); passed via sudo -S");
        Console.WriteLine("                               owner=user:group  chown after sudo mv (default: root:root)");
        Console.WriteLine("  --no-redis-clear             Skip Redis cache clear (useful when attaching IDE to Creatio)");
        Console.WriteLine("  --no-iis-restart             Skip IIS stop/start during compile (keeps process alive for IDE attach)");
        Console.WriteLine("  --quick-install              Skip compilation after package install (faster, like clio)");
        Console.WriteLine("  --no-color                   Disable ANSI colors");
        Console.WriteLine();
        Console.WriteLine("restore options:");
        Console.WriteLine("  --list                       Only show the backup contents, restore nothing");
        Console.WriteLine("  --yes                        Confirm the restore (required; the operation cannot be undone)");
        Console.WriteLine("  --no-package-data            Do not reinstall package data");
        Console.WriteLine("  --ignore-sql-compatibility   Skip the SQL script backward compatibility check");
        Console.WriteLine("  --quiet                      Only print [ERROR] lines");
        Console.WriteLine("  --no-update-check            Do not check whether a newer release exists");
        Console.WriteLine();
        Console.WriteLine("cleanup options (cleanup-introspect, cleanup-plan, cleanup-run):");
        Console.WriteLine("  --connection <string>        Connection string of the database to work on");
        Console.WriteLine("  --site <path>                Read the connection string from the site's ConnectionStrings.config instead");
        Console.WriteLine("  --out <path>                 Write the introspection, plan or run report to this JSON file");
        Console.WriteLine("  --roots \"Contact,Account\"    Tables whose rows start the deletion closure (default: Contact, Account)");
        Console.WriteLine("  --keep-out <path>            Generate the keep file: the records the cleanup must not delete, with the reason each is held by");
        Console.WriteLine("  --keep-file <path>           Apply that keep file; edit Keep to false to drop a record the resolver wanted to save");
        Console.WriteLine("  --tables-out <path>          Generate the table file: every table with rows, its class and what the plan would do to it");
        Console.WriteLine("  --tables-file <path>         Apply that table file; set Action to keep or empty where the plan asks for a decision");
        Console.WriteLine();
        Console.WriteLine("cleanup-run options:");
        Console.WriteLine("  --execute                    Actually delete; without it the run is a dry run that only lists the rows that stay and counts the rest");
        Console.WriteLine("  --remove-journal             Delete the journal tables when the run finishes, leaving no trace of the cleanup in the database");
        Console.WriteLine("                                    without it the journal stays: it blocks a second concurrent run and records what was done");
        Console.WriteLine("  --keep-logs                  Do not empty log tables: only rows linked to the deleted records go");
        Console.WriteLine("  --keep-orphans               Do not collect rows that already pointed at nothing before this run");
        Console.WriteLine("  --keep-state                 Do not empty process state tables");
        Console.WriteLine("  --resume                     Continue the run left open by an interrupted process: steps already finished are skipped");
        Console.WriteLine("  --cancel-open-run            Close a run left open by an interrupted process, so a new run can start");
        Console.WriteLine("  --after-run <choice>         After a finished run: nothing, rebuild-indexes, shrink-then-rebuild, shrink-rebuild-shrink");
        Console.WriteLine("                                    (default: the choice saved with the decisions, else nothing)");
        Console.WriteLine("  --broker <choice>            With a shrink only: leave, close-dead-conversations, reset (NEW_BROKER drops every conversation)");
        Console.WriteLine();
        Console.WriteLine("cleanup-maintain options (--connection or --site, --after-run, --broker):");
        Console.WriteLine("  Runs the after-run steps alone, without a cleanup, for example after they failed or were interrupted");
        Console.WriteLine();
        Console.WriteLine("lic load options:");
        Console.WriteLine("  --lic-file <path>            Path to the license response file (.lic)");
        Console.WriteLine();
        Console.WriteLine("lic request options:");
        Console.WriteLine("  --destination <path>         Directory to save the license request file");
        Console.WriteLine("  --customer-id <id>           Customer ID for the license request");
        Console.WriteLine("  --file-name <name>           Output file name (optional)");
        Console.WriteLine();
        Console.WriteLine("Examples:");
        Console.WriteLine("  creatio-helper-cli --settings .\\deploy.json");
        Console.WriteLine("  creatio-helper-cli --site C:\\Site --compile full");
        Console.WriteLine("  creatio-helper-cli --site C:\\Site --packages-path C:\\Pkgs");
        Console.WriteLine("  creatio-helper-cli --site C:\\Site --packages-path C:\\Pkgs --quick-install");
        Console.WriteLine("  creatio-helper-cli --iis-site \"Default Web Site\"");
        Console.WriteLine("  creatio-helper-cli cleanup-plan --site C:\\Site --keep-out keep.json --tables-out tables.json");
        Console.WriteLine("  creatio-helper-cli cleanup-run --site C:\\Site --keep-file keep.json --tables-file tables.json");
        Console.WriteLine("  creatio-helper-cli cleanup-run --site C:\\Site --keep-file keep.json --tables-file tables.json --execute");
        Console.WriteLine("  creatio-helper-cli --iis-site \"Default Web Site/creatio\" --packages-path C:\\Pkgs");
        Console.WriteLine("  creatio-helper-cli iis restart --settings .\\deploy.json");
        Console.WriteLine("  creatio-helper-cli lic load --site C:\\Site --lic-file C:\\license.lic");
        Console.WriteLine("  creatio-helper-cli lic request --site C:\\Site --destination C:\\Out --customer-id 12345");
        Console.WriteLine();
        Console.WriteLine("  # Sync to Linux server where PermitRootLogin is disabled (passwordless sudo required):");
        Console.WriteLine("  creatio-helper-cli --site C:\\Site --sync files --compile none");
        Console.WriteLine("    --server \"name=prod,host=10.0.0.1,user=croot,key=/home/user/.ssh/id_rsa,path=/var/www/creatio,sudo=true,owner=root:root\"");
        Console.WriteLine("  # sudoers entry (restrictive): croot ALL=(ALL) NOPASSWD: /usr/bin/mv,/usr/bin/chown,/usr/bin/touch,/usr/bin/mkdir,/usr/bin/rm");
    }
}
