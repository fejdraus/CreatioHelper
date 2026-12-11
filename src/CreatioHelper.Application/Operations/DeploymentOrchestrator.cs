using System.Collections.Concurrent;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.ValueObjects;
using CreatioHelper.Shared.Interfaces;
using CreatioHelper.Shared.Utils;

namespace CreatioHelper.Application.Operations;

public class DeploymentOrchestrator : IDeploymentOrchestrator
{
    private readonly IOutputWriter _output;
    private readonly IIisManager _iisManager;
    private readonly ISiteSynchronizer _siteSynchronizer;
    private readonly IWorkspacePreparer _workspacePreparer;
    private readonly ICustomDescriptorUpdater _customDescriptorUpdater;
    private readonly IRedisManagerFactory _redisManagerFactory;
    private readonly IMetricsService _metricsService;
    private readonly IServerStatusService _statusService;
    private readonly IPackageFlagsResetter _packageFlagsResetter;
    private readonly IConfigurationBackupService _configurationBackupService;

    public DeploymentOrchestrator(
        IOutputWriter output,
        IIisManager iisManager,
        ISiteSynchronizer siteSynchronizer,
        IWorkspacePreparer workspacePreparer,
        ICustomDescriptorUpdater customDescriptorUpdater,
        IRedisManagerFactory redisManagerFactory,
        IMetricsService metricsService,
        IServerStatusService statusService,
        IPackageFlagsResetter packageFlagsResetter,
        IConfigurationBackupService configurationBackupService)
    {
        _configurationBackupService = configurationBackupService;
        _output = output;
        _iisManager = iisManager;
        _siteSynchronizer = siteSynchronizer;
        _workspacePreparer = workspacePreparer;
        _customDescriptorUpdater = customDescriptorUpdater;
        _redisManagerFactory = redisManagerFactory;
        _metricsService = metricsService;
        _statusService = statusService;
        _packageFlagsResetter = packageFlagsResetter;
    }

    public async Task<DeploymentResult> RunAsync(
        DeploymentOptions options,
        IDeploymentUiCallbacks? ui = null,
        CancellationToken cancellationToken = default)
    {
        ui ??= NullDeploymentUiCallbacks.Instance;
        ui.OnStopButtonEnabledChanged(false);
        _output.Clear();
        _output.WriteSeparator("Deployment");

        if (string.IsNullOrWhiteSpace(options.SitePath))
        {
            _output.WriteLine("The path to the site is not indicated.");
            return DeploymentResult.Fail("Site path is not specified.");
        }

        string sitePath = options.SitePath;
        bool quartzIsActiveOriginal = true;
        bool hadError = false;

        ui.OnBusyChanged(true);
        ui.OnStartButtonText("In process...");
        ui.OnServerControlsEnabledChanged(false);

        try
        {
            await Task.Run(async () =>
            {
                string packagesPath = options.PackagesPath ?? "";
                string packagesBefore = options.PackagesToDeleteBefore?.Trim() ?? "";
                string packagesAfter = options.PackagesToDeleteAfter?.Trim() ?? "";
                var serverList = options.HasRemoteServers ? options.Servers.ToArray() : Array.Empty<ServerInfo>();
                var preparer = _workspacePreparer;

                bool hasPackageOps = !string.IsNullOrWhiteSpace(packagesPath) ||
                                     !string.IsNullOrWhiteSpace(packagesBefore) ||
                                     !string.IsNullOrWhiteSpace(packagesAfter);

                bool fullRebuild = options.Compile == CompileMode.Full;
                bool extraCompile = options.Compile == CompileMode.Extra;
                bool fastCompile = options.Compile == CompileMode.Fast;

                _output.WriteLine("Prepare WorkspaceConsole ...");
                preparer.Prepare(sitePath, out quartzIsActiveOriginal);

                if (cancellationToken.IsCancellationRequested)
                {
                    _metricsService.IncrementCounter("deployment_cancelled");
                    return;
                }

                string nestedPath = Path.Combine(sitePath, "Terrasoft.WebApp", "bin", "Terrasoft.Common.dll");
                var poolName = options.IsIisMode ? options.IisPoolName : null;
                var siteName = options.IsIisMode ? options.IisSiteName : null;

                if (options.IsIisMode && string.IsNullOrWhiteSpace(poolName))
                {
                    _output.WriteLine("[INFO] No application pool is known for this site, so only the website is stopped and started.");
                }

                var appVersion = options.SiteVersion;

                if (appVersion == null || appVersion < new Version(7, 12, 0, 0))
                {
                    _output.WriteLine("[ERROR] Creatio application not found.");
                    hadError = true;
                    return;
                }

                var localServerInfo = new ServerInfo
                {
                    Name = new ServerName(Environment.MachineName),
                    PoolName = poolName ?? string.Empty,
                    SiteName = siteName ?? string.Empty,
                    ServiceName = options.ServiceName ?? string.Empty
                };
                var manager = _iisManager;

                ui.OnStopButtonEnabledChanged(true);

                bool schemaRebuildPerformed = false;
                bool serversAlreadyStopped = false;
                var startStates = new Dictionary<string, ServerStartState>(StringComparer.OrdinalIgnoreCase);

                async Task StopServersForChangeAsync(string what)
                {
                    if (serverList.Length > 0)
                    {
                        _output.WriteLine($"Stopping ALL servers (local + remote) before {what}...");
                        await StopAllServersBeforeInstallation(manager, localServerInfo, nestedPath, serverList, options.HasRemoteServers, options.SyncthingMonitor, startStates, cancellationToken).ConfigureAwait(false);
                        serversAlreadyStopped = true;
                    }
                    else
                    {
                        _output.WriteLine($"Stopping local server before {what}...");
                        await PerformIisOperationsAsync(manager, localServerInfo, nestedPath, options.IsIisMode, options.ServiceName, options.HasRemoteServers, cancellationToken).ConfigureAwait(false);
                    }
                }

                bool willDeletePackagesBefore = !string.IsNullOrWhiteSpace(packagesBefore) && appVersion >= Constants.MinimumVersionForDeletePackages;
                bool willInstallPackages = !string.IsNullOrWhiteSpace(packagesPath) && Directory.Exists(packagesPath);
                bool willDeletePackagesAfter = !string.IsNullOrWhiteSpace(packagesAfter) && appVersion >= Constants.MinimumVersionForDeletePackages;

                bool RunLightCompile()
                {
                    if (fastCompile)
                    {
                        return ExecutePreparerAction(() => preparer.CompileFast(sitePath), "[ERROR] Fast compile failed.", cancellationToken);
                    }
                    return ExecutePreparerAction(() => preparer.Compile(sitePath), "[ERROR] Compile failed.", cancellationToken);
                }

                bool CompilePackageStage(bool isLastStage)
                {
                    if (!isLastStage)
                    {
                        _output.WriteLine("Compiling to verify configuration integrity before the next stage...");
                        return RunLightCompile();
                    }

                    if (extraCompile)
                    {
                        return ExecutePreparerAction(() => preparer.CompileExtra(sitePath), "[ERROR] Extra compile failed.", cancellationToken);
                    }

                    if (!fullRebuild)
                    {
                        return RunLightCompile();
                    }

                    return ExecutePreparerAction(() => preparer.CompileAll(sitePath), "[ERROR] Compile all failed.", cancellationToken);
                }

                if (willDeletePackagesBefore)
                {
                    if (!willInstallPackages)
                    {
                        await StopServersForChangeAsync("deleting packages");
                    }

                    _output.WriteLine("Deleting packages BEFORE installation...");

                    bool success = false;
                    _metricsService.Measure("packages_delete_before", () =>
                    {
                        success = ExecutePreparerAction(() => preparer.DeletePackages(sitePath, packagesBefore), "[ERROR] Deleting packages failed.", cancellationToken);
                        if (!success) return;

                        _customDescriptorUpdater.RemoveDependencies(sitePath, packagesBefore);

                        success = CompilePackageStage(!willInstallPackages && !willDeletePackagesAfter);
                    });

                    if (!success)
                    {
                        _output.WriteLine("[ERROR] Package deletion BEFORE installation failed. Stopping execution.");
                        _metricsService.IncrementCounter("failed_deployments_count", new() { ["error_type"] = "packages_delete_before_failed" });
                        hadError = true;
                        return;
                    }

                    _metricsService.IncrementCounter("packages_deleted_before");
                }

                if (willInstallPackages)
                {
                    if (options.PrevalidateBeforeInstall)
                    {
                        _output.WriteLine("Running pre-validation before installation...");
                        bool prevalidateSuccess = ExecutePreparerAction(
                            () => preparer.PrevalidateInstallFromRepository(sitePath, packagesPath),
                            "[ERROR] Pre-validation failed. Installation aborted.",
                            cancellationToken);
                        if (!prevalidateSuccess)
                        {
                            _metricsService.IncrementCounter("failed_deployments_count", new() { ["error_type"] = "prevalidation_failed" });
                            hadError = true;
                            return;
                        }
                        _output.WriteLine("[OK] Pre-validation passed.");
                    }

                    if (options.SkipServerRestart)
                    {
                        _output.WriteLine("[INFO] Skip IIS Restart does not apply to package installation - files are locked while the site runs. Restarting anyway.");
                    }

                    _output.WriteLine("Stopping ALL servers before package installation...");
                    await StopAllServersBeforeInstallation(manager, localServerInfo, nestedPath, serverList, options.HasRemoteServers, options.SyncthingMonitor, startStates, cancellationToken).ConfigureAwait(false);
                    serversAlreadyStopped = true;

                    string resetScope = options.ResetUnlockedPackageFlags ? "all packages" : "locked packages (InstallType = 1)";
                    _output.WriteLine($"Resetting IsLocked/IsChanged on {resetScope} before installation...");
                    bool resetOk = _packageFlagsResetter.ResetFlags(sitePath, options.ResetUnlockedPackageFlags);
                    if (!resetOk)
                    {
                        _output.WriteLine("[ERROR] Resetting package flags failed. Stopping execution.");
                        _metricsService.IncrementCounter("failed_deployments_count", new() { ["error_type"] = "reset_flags_failed" });
                        hadError = true;
                        return;
                    }

                    _output.WriteLine("Start installation packages...");
                    if (options.QuickInstall)
                    {
                        _output.WriteLine("[INFO] Quick install mode: compilation after install will be skipped.");
                    }
                    bool success = false;
                    _metricsService.Measure("package_install", () =>
                    {
                        success = ExecutePreparerAction(() => preparer.InstallFromRepository(sitePath, packagesPath), "[ERROR] Failed to install packages.", cancellationToken);
                        if (!success || options.QuickInstall) return;

                        success = CompilePackageStage(!willDeletePackagesAfter);
                    });

                    if (!success)
                    {
                        _output.WriteLine("[ERROR] Package installation failed. Stopping execution.");
                        _metricsService.IncrementCounter("failed_deployments_count", new() { ["error_type"] = "package_install_failed" });
                        hadError = true;
                        return;
                    }

                    _metricsService.IncrementCounter("packages_installed_count");
                }

                if (willDeletePackagesAfter)
                {
                    bool wasStoppedEarlier = willDeletePackagesBefore || willInstallPackages;
                    if (!wasStoppedEarlier)
                    {
                        await StopServersForChangeAsync("deleting packages");
                    }

                    _output.WriteLine("Deleting packages AFTER installation...");

                    bool success = false;
                    _metricsService.Measure("packages_delete_after", () =>
                    {
                        success = ExecutePreparerAction(() => preparer.DeletePackages(sitePath, packagesAfter), "[ERROR] Deleting packages failed.", cancellationToken);
                        if (!success) return;

                        _customDescriptorUpdater.RemoveDependencies(sitePath, packagesAfter);

                        success = CompilePackageStage(isLastStage: true);
                    });

                    if (!success)
                    {
                        _output.WriteLine("[ERROR] Package deletion AFTER installation failed. Stopping execution.");
                        _metricsService.IncrementCounter("failed_deployments_count", new() { ["error_type"] = "packages_delete_after_failed" });
                        hadError = true;
                        return;
                    }

                    _metricsService.IncrementCounter("packages_deleted_after");
                }

                if (string.IsNullOrWhiteSpace(packagesPath) &&
                    string.IsNullOrWhiteSpace(packagesBefore) &&
                    string.IsNullOrWhiteSpace(packagesAfter) &&
                    options.Compile != CompileMode.None)
                {
                    schemaRebuildPerformed = true;

                    if (options.SkipServerRestart)
                    {
                        _output.WriteLine("[INFO] Skipping IIS stop/start (Skip IIS Restart enabled).");
                    }
                    else if (options.HasRemoteServers && serverList.Length > 0)
                    {
                        _output.WriteLine("Stopping ALL servers (local + remote) before schema rebuild...");
                        await StopAllServersBeforeInstallation(manager, localServerInfo, nestedPath, serverList, options.HasRemoteServers, options.SyncthingMonitor, startStates, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        _output.WriteLine("Stopping local server before schema rebuild...");
                        await PerformIisOperationsAsync(manager, localServerInfo, nestedPath, options.IsIisMode, options.ServiceName, options.HasRemoteServers, cancellationToken).ConfigureAwait(false);
                    }

                    ui.OnStopButtonEnabledChanged(true);

                    if (extraCompile)
                    {
                        _output.WriteLine("Performing schema regeneration and full compilation (Extra Compile)...");
                    }
                    else if (fullRebuild)
                    {
                        _output.WriteLine("Performing full compilation of all schemas (Compile All)...");
                    }
                    else if (fastCompile)
                    {
                        _output.WriteLine("Performing fast compilation of changed schemas (Fast Compile)...");
                    }
                    else
                    {
                        _output.WriteLine("Performing incremental compilation (Compile)...");
                    }

                    bool success = false;
                    if (extraCompile)
                    {
                        _metricsService.Measure("schema_compile_extra", () =>
                        {
                            success = ExecutePreparerAction(() => preparer.CompileExtra(sitePath), "[ERROR] Extra compile failed.", cancellationToken);
                        });
                    }
                    else if (fullRebuild)
                    {
                        _metricsService.Measure("schema_compile_all", () =>
                        {
                            success = ExecutePreparerAction(() => preparer.CompileAll(sitePath), "[ERROR] Compile all failed.", cancellationToken);
                        });
                    }
                    else if (fastCompile)
                    {
                        _metricsService.Measure("schema_compile_fast", () =>
                        {
                            success = ExecutePreparerAction(() => preparer.CompileFast(sitePath), "[ERROR] Fast compile failed.", cancellationToken);
                        });
                    }
                    else
                    {
                        _metricsService.Measure("schema_compile", () =>
                        {
                            success = ExecutePreparerAction(() => preparer.Compile(sitePath), "[ERROR] Compile failed.", cancellationToken);
                        });
                    }

                    if (!success)
                    {
                        _output.WriteLine("[ERROR] Schema operations failed. Stopping execution.");
                        _metricsService.IncrementCounter("failed_deployments_count", new() { ["error_type"] = "schema_operations_failed" });
                        hadError = true;
                        return;
                    }

                    _output.WriteLine(fullRebuild
                        ? "[OK] Schema regeneration and full compilation completed successfully."
                        : "[OK] Incremental compilation completed successfully.");
                }

                if (!options.SkipRedisClear)
                {
                    var redisManager = _redisManagerFactory.Create(sitePath);
                    var redisStatus = redisManager.CheckStatus();
                    if (redisStatus)
                    {
                        redisManager.Clear();
                        _output.WriteLine("[OK] Redis cache cleared.");
                    }
                }

                bool usedSyncthingOrchestration = false;
                bool usedManagePoolsOnly = false;

                bool skipServerStart = options.SkipServerRestart && !hasPackageOps;
                bool contentChanged = hasPackageOps || options.Compile != CompileMode.None;

                if (contentChanged && !skipServerStart && serverList.Length > 0 && options.HasRemoteServers)
                {
                    ui.OnStopButtonEnabledChanged(false);
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        if (options.Sync == SyncMode.Syncthing && OperatingSystem.IsWindows() && options.SyncthingMonitor != null)
                        {
                            await PerformSyncthingOrchestrationAsync(manager, localServerInfo, nestedPath, serverList, options.SyncthingMonitor, startStates, cancellationToken).ConfigureAwait(false);
                            usedSyncthingOrchestration = true;
                        }
                        else if (options.Sync == SyncMode.FileCopy)
                        {
                            var syncStatus = await _metricsService.MeasureAsync("server_sync", async () => await _siteSynchronizer.SynchronizeAsync(sitePath, serverList.ToList(), cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

                            if (syncStatus)
                            {
                                _output.WriteLine("[OK] All servers are successfully synchronized.");
                                _metricsService.IncrementCounter("successful_deployments_count");
                                _metricsService.SetGauge("servers_synchronized_count", serverList.Length);
                            }
                            else
                            {
                                _output.WriteLine("[ERROR] Failed to synchronize servers.");
                                _metricsService.IncrementCounter("failed_deployments_count");
                                hadError = true;
                                return;
                            }
                        }
                        else if (OperatingSystem.IsWindows())
                        {
                            await ManageServerPoolsOnlyAsync(new List<ServerInfo>(serverList), options.HasRemoteServers, serversAlreadyStopped, cancellationToken).ConfigureAwait(false);
                            usedManagePoolsOnly = true;
                        }
                    }
                    ui.OnStopButtonEnabledChanged(true);
                }

                ui.OnStopButtonEnabledChanged(false);

                if (!usedSyncthingOrchestration && !usedManagePoolsOnly)
                {
                    if (!skipServerStart)
                    {
                        bool hasRemoteServers = options.HasRemoteServers && serverList.Length > 0;

                        await _metricsService.MeasureAsync("startup_operations", async () =>
                        {
                            if ((schemaRebuildPerformed || serversAlreadyStopped) && hasRemoteServers)
                            {
                                await StartAllServersAfterRebuild(manager, localServerInfo, nestedPath, serverList, options.HasRemoteServers, cancellationToken).ConfigureAwait(false);
                            }
                            else
                            {
                                await PerformStartupOperationsAsync(manager, localServerInfo, nestedPath, options.HasRemoteServers, cancellationToken).ConfigureAwait(false);
                            }
                            return Task.CompletedTask;
                        }).ConfigureAwait(false);
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _output.WriteLine("[INFO] Operation was cancelled.");
            _metricsService.IncrementCounter("deployment_cancelled");
            ui.OnStopButtonEnabledChanged(false);
            return DeploymentResult.CancelledResult();
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] {ex.Message}");
            _metricsService.IncrementCounter("failed_deployments_count", new() { ["error_type"] = ex.GetType().Name });
            ui.OnStopButtonEnabledChanged(false);
            return DeploymentResult.Fail(ex.Message);
        }
        finally
        {
            ui.OnBusyChanged(false);
            ui.OnStartButtonText("Start");
            ui.OnServerControlsEnabledChanged(true);
            ui.OnStopButtonEnabledChanged(false);
            await RefreshServerPanelAsync(options.Servers, options.HasRemoteServers).ConfigureAwait(false);
            if (!quartzIsActiveOriginal)
            {
                string config = CreatioSiteLayout.GetRootConfigPath(sitePath);
                _workspacePreparer.UpdateOutConfig(config, quartzIsActiveOriginal);
            }
        }

        return hadError ? DeploymentResult.Fail() : DeploymentResult.Ok();
    }

    public async Task<DeploymentResult> RestoreConfigurationAsync(
        RestoreConfigurationOptions options,
        IDeploymentUiCallbacks? ui = null,
        CancellationToken cancellationToken = default)
    {
        ui ??= NullDeploymentUiCallbacks.Instance;
        ui.OnStopButtonEnabledChanged(false);
        _output.Clear();
        _output.WriteSeparator("Configuration rollback");

        if (string.IsNullOrWhiteSpace(options.SitePath))
        {
            _output.WriteLine("The path to the site is not indicated.");
            return DeploymentResult.Fail("Site path is not specified.");
        }

        string sitePath = options.SitePath;
        var backup = _configurationBackupService.Read(sitePath);

        if (!backup.Exists)
        {
            _output.WriteLine($"[ERROR] Backup directory not found: {backup.Path}");
            return DeploymentResult.Fail("Backup directory not found.");
        }

        if (backup.IsEmpty)
        {
            _output.WriteLine($"[ERROR] Backup directory contains nothing to restore: {backup.Path}");
            return DeploymentResult.Fail("Backup is empty.");
        }

        if (!_configurationBackupService.IsRestoreSupported(sitePath))
        {
            _output.WriteLine($"[ERROR] Restore requires Creatio {Constants.MinimumVersionForRestoreConfiguration} or later.");
            return DeploymentResult.Fail("Creatio version does not support restore.");
        }

        bool quartzIsActiveOriginal = true;
        bool hadError = false;

        ui.OnBusyChanged(true);
        ui.OnStartButtonText("In process...");
        ui.OnServerControlsEnabledChanged(false);

        try
        {
            await Task.Run(async () =>
            {
                var serverList = options.HasRemoteServers ? options.Servers.ToArray() : Array.Empty<ServerInfo>();
                var preparer = _workspacePreparer;

                _output.WriteLine($"Restoring configuration from {backup.Path}");
                _output.WriteLine($"Packages to roll back: {backup.ChangedPackages.Count}, packages to remove: {backup.PackagesToRemove.Count}");
                _output.WriteLine("[WARNING] Database structure changes are not reverted, and manual edits made after the installation will be lost.");

                _output.WriteLine("Prepare WorkspaceConsole ...");
                preparer.Prepare(sitePath, out quartzIsActiveOriginal);

                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                string nestedPath = Path.Combine(sitePath, "Terrasoft.WebApp", "bin", "Terrasoft.Common.dll");
                var poolName = options.IsIisMode ? options.IisPoolName : null;
                var siteName = options.IsIisMode ? options.IisSiteName : null;

                var localServerInfo = new ServerInfo
                {
                    Name = new ServerName(Environment.MachineName),
                    PoolName = poolName ?? string.Empty,
                    SiteName = siteName ?? string.Empty,
                    ServiceName = options.ServiceName ?? string.Empty
                };

                _output.WriteLine("Stopping local server before restore...");
                await PerformIisOperationsAsync(_iisManager, localServerInfo, nestedPath, options.IsIisMode, options.ServiceName, options.HasRemoteServers, cancellationToken).ConfigureAwait(false);

                ui.OnStopButtonEnabledChanged(true);

                bool success = false;
                _metricsService.Measure("configuration_restore", () =>
                {
                    success = ExecutePreparerAction(
                        () => preparer.RestoreConfiguration(sitePath, backup.Path, options.InstallPackageData, options.IgnoreSqlScriptBackwardCompatibilityCheck),
                        "[ERROR] Restore configuration failed.",
                        cancellationToken);
                });

                if (!success)
                {
                    _metricsService.IncrementCounter("failed_restores_count");
                    hadError = true;
                    return;
                }

                _output.WriteLine("[OK] Configuration restored.");

                if (options.Compile != CompileMode.None)
                {
                    _metricsService.Measure("restore_compile", () =>
                    {
                        success = options.Compile switch
                        {
                            CompileMode.Full => ExecutePreparerAction(() => preparer.CompileAll(sitePath), "[ERROR] Compile all failed.", cancellationToken),
                            CompileMode.Extra => ExecutePreparerAction(() => preparer.CompileExtra(sitePath), "[ERROR] Extra compile failed.", cancellationToken),
                            CompileMode.Fast => ExecutePreparerAction(() => preparer.CompileFast(sitePath), "[ERROR] Fast compile failed.", cancellationToken),
                            _ => ExecutePreparerAction(() => preparer.Compile(sitePath), "[ERROR] Compile failed.", cancellationToken)
                        };
                    });

                    if (!success)
                    {
                        hadError = true;
                        return;
                    }
                }

                if (!options.SkipRedisClear)
                {
                    var redisManager = _redisManagerFactory.Create(sitePath);
                    if (redisManager.CheckStatus())
                    {
                        redisManager.Clear();
                    }
                }

                await StartAllIisAsync(serverList.Length > 0 ? serverList : new[] { localServerInfo }, cancellationToken).ConfigureAwait(false);
                _metricsService.IncrementCounter("successful_restores_count");
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _output.WriteLine("[INFO] Operation was cancelled.");
            ui.OnStopButtonEnabledChanged(false);
            return DeploymentResult.CancelledResult();
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] {ex.Message}");
            _metricsService.IncrementCounter("failed_restores_count", new() { ["error_type"] = ex.GetType().Name });
            ui.OnStopButtonEnabledChanged(false);
            return DeploymentResult.Fail(ex.Message);
        }
        finally
        {
            ui.OnBusyChanged(false);
            ui.OnStartButtonText("Start");
            ui.OnServerControlsEnabledChanged(true);
            ui.OnStopButtonEnabledChanged(false);
            await RefreshServerPanelAsync(options.Servers, options.HasRemoteServers).ConfigureAwait(false);
            if (!quartzIsActiveOriginal)
            {
                string config = CreatioSiteLayout.GetRootConfigPath(sitePath);
                _workspacePreparer.UpdateOutConfig(config, quartzIsActiveOriginal);
            }
        }

        return hadError ? DeploymentResult.Fail() : DeploymentResult.Ok();
    }

    private bool ExecutePreparerAction(Func<int> action, string errorMessage, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return false;
        }

        int result = action();
        if (result != 0)
        {
            _output.WriteLine(errorMessage);
            return false;
        }
        return true;
    }

    private async Task RefreshServerPanelAsync(IReadOnlyList<ServerInfo> servers, bool isServerPanelVisible)
    {
        if (!isServerPanelVisible || servers.Count == 0 || !OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            await _statusService.RefreshMultipleServerStatusOnUIThreadAsync(servers.ToArray(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[WARNING] Could not refresh the server panel: {ex.Message}");
        }
    }

    private async Task RefreshServerStatusIfNeededAsync(ServerInfo server, bool isServerPanelVisible, CancellationToken cancellationToken)
    {
        if (isServerPanelVisible && OperatingSystem.IsWindows())
        {
            await Task.Delay(500, cancellationToken);
            await _statusService.RefreshServerStatusOnUIThreadAsync(server, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(bool poolStopped, bool siteStopped, bool serviceStopped)> StopServerAsync(
        ServerInfo server,
        bool isLocal,
        string? nestedPath,
        bool shouldRefreshUI,
        CancellationToken cancellationToken)
    {
        bool poolStopped = false;
        bool siteStopped = false;
        bool serviceStopped = false;

        string serverName = isLocal ? Environment.MachineName : (server.Name ?? "");
        string serverLabel = isLocal ? "Local" : (server.Name ?? "Remote");

        bool isIisMode = !isLocal || (nestedPath != null && File.Exists(nestedPath));

        if (OperatingSystem.IsWindows() && isIisMode)
        {
            if (!string.IsNullOrWhiteSpace(server.PoolName))
            {
                var result = await _iisManager.StopAppPoolAsync(serverName, server.PoolName, cancellationToken);
                poolStopped = result.IsSuccess;
                if (poolStopped)
                {
                    _output.WriteLine(isLocal ? $"[INFO] {serverLabel} Pool stopped." : $"[INFO] Stopped app pool '{server.PoolName}' on {server.Name}");
                }
                else
                {
                    _output.WriteLine($"[WARN] Failed to stop app pool '{server.PoolName}' on {serverLabel}: {result.ErrorMessage}");
                }
            }

            if (!string.IsNullOrWhiteSpace(server.SiteName))
            {
                var result = await _iisManager.StopWebsiteAsync(serverName, server.SiteName, cancellationToken);
                siteStopped = result.IsSuccess;
                if (siteStopped)
                {
                    _output.WriteLine(isLocal ? $"[INFO] {serverLabel} Website stopped." : $"[INFO] Stopped website '{server.SiteName}' on {server.Name}");
                }
                else
                {
                    _output.WriteLine($"[WARN] Failed to stop website '{server.SiteName}' on {serverLabel}: {result.ErrorMessage}");
                }
            }
        }

        if (!isIisMode && !string.IsNullOrWhiteSpace(server.ServiceName))
        {
            var result = await _iisManager.StopServiceAsync(serverName, server.ServiceName, cancellationToken);
            serviceStopped = result.IsSuccess;
            if (serviceStopped)
            {
                _output.WriteLine($"[INFO] Main Service stopped.");
            }
            else
            {
                _output.WriteLine($"[ERROR] Failed to stop service: {result.ErrorMessage}");
            }
        }

        await RefreshServerStatusIfNeededAsync(server, shouldRefreshUI, cancellationToken);

        return (poolStopped, siteStopped, serviceStopped);
    }

    private async Task StartServerAsync(
        ServerInfo server,
        bool isLocal,
        string? nestedPath,
        bool shouldRefreshUI,
        bool poolWasStopped,
        bool siteWasStopped,
        bool serviceWasStopped,
        CancellationToken cancellationToken)
    {
        string serverName = isLocal ? Environment.MachineName : (server.Name ?? "");
        string serverLabel = isLocal ? "Main" : (server.Name ?? "Remote");

        bool isIisMode = !isLocal || (nestedPath != null && File.Exists(nestedPath));

        if (OperatingSystem.IsWindows() && isIisMode)
        {
            if (poolWasStopped && !string.IsNullOrWhiteSpace(server.PoolName))
            {
                var result = await _iisManager.StartAppPoolAsync(serverName, server.PoolName, cancellationToken);
                if (result.IsSuccess)
                {
                    _output.WriteLine(isLocal ? $"[INFO] {serverLabel} Pool is running." : $"[INFO] Started app pool '{server.PoolName}' on {server.Name}");
                }
                else
                {
                    _output.WriteLine($"[WARN] Failed to start app pool '{server.PoolName}' on {serverLabel}: {result.ErrorMessage}");
                }
            }

            if (siteWasStopped && !string.IsNullOrWhiteSpace(server.SiteName))
            {
                var result = await _iisManager.StartWebsiteAsync(serverName, server.SiteName, cancellationToken);
                if (result.IsSuccess)
                {
                    _output.WriteLine(isLocal ? $"[INFO] {serverLabel} Website is running." : $"[INFO] Started website '{server.SiteName}' on {server.Name}");
                }
                else
                {
                    _output.WriteLine($"[WARN] Failed to start website '{server.SiteName}' on {serverLabel}: {result.ErrorMessage}");
                }
            }
        }

        if (serviceWasStopped && !string.IsNullOrWhiteSpace(server.ServiceName))
        {
            var result = await _iisManager.StartServiceAsync(serverName, server.ServiceName, cancellationToken);
            if (result.IsSuccess)
            {
                _output.WriteLine($"[INFO] Main Service is running.");
            }
            else
            {
                _output.WriteLine($"[WARNING] Failed to start main service.");
            }
        }

        await RefreshServerStatusIfNeededAsync(server, shouldRefreshUI, cancellationToken);
    }

    private async Task<(bool poolStopped, bool siteStopped, bool serviceStopped)> PerformIisOperationsAsync(IIisManager manager, ServerInfo localServerInfo, string nestedPath, bool isIisMode, string? serviceName, bool shouldRefreshUI, CancellationToken cancellationToken)
    {
        if (!File.Exists(nestedPath) && !string.IsNullOrWhiteSpace(serviceName))
        {
            localServerInfo.ServiceName = serviceName;
        }

        return await StopServerAsync(localServerInfo, isLocal: true, nestedPath, shouldRefreshUI, cancellationToken);
    }

    public async Task<bool> StopLocalServerAsync(ServerInfo localServer, string sitePath, string? serviceName, CancellationToken cancellationToken = default)
    {
        var stopped = await PerformIisOperationsAsync(_iisManager, localServer, NestedMarkerPath(sitePath), isIisMode: true, serviceName, shouldRefreshUI: false, cancellationToken).ConfigureAwait(false);
        bool poolDone = string.IsNullOrWhiteSpace(localServer.PoolName) || stopped.poolStopped;
        bool siteDone = string.IsNullOrWhiteSpace(localServer.SiteName) || stopped.siteStopped;
        bool serviceDone = string.IsNullOrWhiteSpace(localServer.ServiceName) || stopped.serviceStopped;
        return poolDone && siteDone && serviceDone;
    }

    public async Task RestartLocalServerAsync(ServerInfo localServer, string sitePath, string? serviceName, CancellationToken cancellationToken = default)
    {
        string nestedPath = NestedMarkerPath(sitePath);
        await PerformIisOperationsAsync(_iisManager, localServer, nestedPath, isIisMode: true, serviceName, shouldRefreshUI: false, cancellationToken).ConfigureAwait(false);
        await PerformStartupOperationsAsync(_iisManager, localServer, nestedPath, shouldRefreshUI: false, cancellationToken).ConfigureAwait(false);
    }

    private static string NestedMarkerPath(string sitePath)
    {
        return Path.Combine(sitePath, CreatioSiteLayout.WebAppDirectoryName, "bin", CreatioSiteLayout.ApplicationDllName);
    }

    private async Task PerformStartupOperationsAsync(IIisManager manager, ServerInfo localServerInfo, string nestedPath, bool shouldRefreshUI, CancellationToken cancellationToken)
    {
        await StartServerAsync(localServerInfo, isLocal: true, nestedPath, shouldRefreshUI,
            poolWasStopped: true, siteWasStopped: true, serviceWasStopped: true, cancellationToken);
    }

    private async Task ManageServerPoolsOnlyAsync(List<ServerInfo> targetServers, bool shouldRefreshUI, bool serversAlreadyStopped, CancellationToken cancellationToken)
    {
        _output.WriteLine("[INFO] Managing server pools without file synchronization...");

        var stopResults = new Dictionary<ServerInfo, (bool poolStopped, bool siteStopped, bool serviceStopped)>();

        if (!serversAlreadyStopped)
        {
            foreach (var server in targetServers)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    _output.WriteLine("[INFO] Pool management was cancelled.");
                    return;
                }

                var result = await StopServerAsync(server, isLocal: false, nestedPath: null, shouldRefreshUI, cancellationToken);
                stopResults[server] = result;
            }

            _output.WriteLine("[INFO] Verifying services are stopped...");
            await Task.Delay(3000, cancellationToken);
        }
        else
        {
            foreach (var server in targetServers)
            {
                stopResults[server] = (true, true, false);
            }
            _output.WriteLine("[INFO] Servers already stopped from package operations.");
        }

        foreach (var server in targetServers)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                _output.WriteLine("[INFO] Pool management restart was cancelled.");
                return;
            }

            var (poolWasStopped, siteWasStopped, serviceWasStopped) = stopResults[server];
            await StartServerAsync(server, isLocal: false, nestedPath: null, shouldRefreshUI,
                poolWasStopped, siteWasStopped, serviceWasStopped, cancellationToken);
        }

        _output.WriteLine("[OK] Server pool management completed.");
        _metricsService.IncrementCounter("pool_management_completed");
    }

    private async Task StopAllServersBeforeInstallation(IIisManager manager, ServerInfo localServerInfo, string nestedPath, ServerInfo[] remoteServers, bool shouldRefreshUI, ISyncthingMonitorService? syncthingMonitor, Dictionary<string, ServerStartState> startStates, CancellationToken cancellationToken)
    {
        await CaptureStartStatesAsync(manager, remoteServers, syncthingMonitor, startStates, cancellationToken).ConfigureAwait(false);

        await StopServerAsync(localServerInfo, isLocal: true, nestedPath, shouldRefreshUI, cancellationToken);

        foreach (var server in remoteServers)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                _output.WriteLine("[INFO] Stopping servers was cancelled.");
                return;
            }

            await Task.Delay(1000, cancellationToken);
            await StopServerAsync(server, isLocal: false, nestedPath: null, shouldRefreshUI, cancellationToken);
        }

        _output.WriteLine("[INFO] Waiting for ALL services to fully stop...");
        await Task.Delay(3000, cancellationToken);

        _output.WriteLine("[OK] All servers (local + remote) stopped successfully.");
    }

    private async Task StartAllServersAfterRebuild(IIisManager manager, ServerInfo localServerInfo, string nestedPath, ServerInfo[] remoteServers, bool shouldRefreshUI, CancellationToken cancellationToken)
    {
        _output.WriteLine("Starting ALL servers (local + remote) after schema rebuild...");

        await PerformStartupOperationsAsync(manager, localServerInfo, nestedPath, shouldRefreshUI, cancellationToken).ConfigureAwait(false);

        foreach (var server in remoteServers)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                _output.WriteLine("[INFO] Starting servers was cancelled.");
                return;
            }

            await Task.Delay(1000, cancellationToken);
            await StartServerAsync(server, isLocal: false, nestedPath: null, shouldRefreshUI,
                poolWasStopped: true, siteWasStopped: true, serviceWasStopped: false, cancellationToken);
        }

        _output.WriteLine("[OK] All servers (local + remote) started successfully.");
    }

    public async Task StartAllIisAsync(IEnumerable<ServerInfo> servers, CancellationToken cancellationToken = default)
    {
        if (!_iisManager.IsSupported())
        {
            _output.WriteLine("[ERROR] IIS is not supported on this platform");
            return;
        }

        var serverList = servers.Where(s => !string.IsNullOrEmpty(s.PoolName) || !string.IsNullOrEmpty(s.SiteName)).ToList();

        if (!serverList.Any())
        {
            _output.WriteLine("[INFO] No servers have IIS sites or pools configured");
            return;
        }

        try
        {
            _output.WriteLine($"[INFO] Starting {serverList.Count} IIS servers...");

            var tasks = serverList.Select(async server =>
            {
                await StartServerAsync(server, isLocal: false, nestedPath: null, shouldRefreshUI: true,
                    poolWasStopped: true, siteWasStopped: true, serviceWasStopped: false, cancellationToken);
            });

            await Task.WhenAll(tasks);
            _output.WriteLine("[OK] All IIS servers started.");
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to start IIS: {ex.Message}");
        }
    }

    public async Task StopAllIisAsync(IEnumerable<ServerInfo> servers, CancellationToken cancellationToken = default)
    {
        if (!_iisManager.IsSupported())
        {
            _output.WriteLine("[ERROR] IIS is not supported on this platform");
            return;
        }

        var serverList = servers.Where(s => !string.IsNullOrEmpty(s.PoolName) || !string.IsNullOrEmpty(s.SiteName)).ToList();

        if (!serverList.Any())
        {
            _output.WriteLine("[INFO] No servers have IIS sites or pools configured");
            return;
        }

        try
        {
            _output.WriteLine($"[INFO] Stopping {serverList.Count} IIS servers...");

            var tasks = serverList.Select(async server =>
            {
                await StopServerAsync(server, isLocal: false, nestedPath: null, shouldRefreshUI: true, cancellationToken);
            });

            await Task.WhenAll(tasks);
            _output.WriteLine("[OK] All IIS servers stopped.");
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to stop IIS: {ex.Message}");
        }
    }

    public async Task SetAppPoolStateAsync(ServerInfo server, bool start, CancellationToken cancellationToken = default)
    {
        if (!_iisManager.IsSupported())
        {
            _output.WriteLine("[ERROR] IIS is not supported on this platform");
            return;
        }

        if (string.IsNullOrWhiteSpace(server.PoolName))
        {
            _output.WriteLine("[INFO] No application pool is configured for this site");
            return;
        }

        string serverName = string.IsNullOrWhiteSpace(server.Name) ? Environment.MachineName : server.Name;
        _output.WriteLine($"[INFO] {(start ? "Starting" : "Stopping")} application pool {server.PoolName}...");
        var result = start
            ? await _iisManager.StartAppPoolAsync(serverName, server.PoolName, cancellationToken).ConfigureAwait(false)
            : await _iisManager.StopAppPoolAsync(serverName, server.PoolName, cancellationToken).ConfigureAwait(false);
        _output.WriteLine(result.IsSuccess
            ? $"[OK] Application pool {server.PoolName} is {(start ? "started" : "stopped")}."
            : $"[ERROR] Application pool {server.PoolName} did not change state: {result.ErrorMessage}");
    }

    public async Task SetWebsiteStateAsync(ServerInfo server, bool start, CancellationToken cancellationToken = default)
    {
        if (!_iisManager.IsSupported())
        {
            _output.WriteLine("[ERROR] IIS is not supported on this platform");
            return;
        }

        if (string.IsNullOrWhiteSpace(server.SiteName))
        {
            _output.WriteLine("[INFO] No website is configured for this site");
            return;
        }

        string serverName = string.IsNullOrWhiteSpace(server.Name) ? Environment.MachineName : server.Name;
        _output.WriteLine($"[INFO] {(start ? "Starting" : "Stopping")} website {server.SiteName}...");
        var result = start
            ? await _iisManager.StartWebsiteAsync(serverName, server.SiteName, cancellationToken).ConfigureAwait(false)
            : await _iisManager.StopWebsiteAsync(serverName, server.SiteName, cancellationToken).ConfigureAwait(false);
        _output.WriteLine(result.IsSuccess
            ? $"[OK] Website {server.SiteName} is {(start ? "started" : "stopped")}."
            : $"[ERROR] Website {server.SiteName} did not change state: {result.ErrorMessage}");
    }

    public async Task RestartAllIisAsync(IEnumerable<ServerInfo> servers, IDeploymentUiCallbacks? ui = null, CancellationToken cancellationToken = default)
    {
        ui ??= NullDeploymentUiCallbacks.Instance;

        if (!_iisManager.IsSupported())
        {
            _output.WriteLine("[ERROR] IIS is not supported on this platform");
            return;
        }

        var serverList = servers.Where(s => !string.IsNullOrEmpty(s.PoolName) || !string.IsNullOrEmpty(s.SiteName)).ToList();

        if (!serverList.Any())
        {
            _output.WriteLine("[INFO] No servers have IIS sites or pools configured");
            return;
        }

        ui.OnBusyChanged(true);
        ui.OnStartButtonText("In process...");
        ui.OnServerControlsEnabledChanged(false);
        try
        {
            await StopAllIisAsync(serverList, cancellationToken).ConfigureAwait(false);
            await Task.Delay(2000, cancellationToken).ConfigureAwait(false);
            await StartAllIisAsync(serverList, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ui.OnBusyChanged(false);
            ui.OnStartButtonText("Start");
            ui.OnServerControlsEnabledChanged(true);
        }
    }

    private async Task CaptureStartStatesAsync(
        IIisManager manager,
        ServerInfo[] remoteServers,
        ISyncthingMonitorService? syncthingMonitor,
        Dictionary<string, ServerStartState> startStates,
        CancellationToken cancellationToken)
    {
        foreach (var server in remoteServers)
        {
            var name = server.Name ?? string.Empty;
            if (startStates.ContainsKey(name))
            {
                continue;
            }

            string? poolStatus = null;
            string? siteStatus = null;

            if (!string.IsNullOrWhiteSpace(server.PoolName))
            {
                var pool = await manager.GetAppPoolStatusAsync(name, server.PoolName, cancellationToken).ConfigureAwait(false);
                poolStatus = pool.IsSuccess ? pool.Value : null;
            }

            if (!string.IsNullOrWhiteSpace(server.SiteName))
            {
                var site = await manager.GetWebsiteStatusAsync(name, server.SiteName, cancellationToken).ConfigureAwait(false);
                siteStatus = site.IsSuccess ? site.Value : null;
            }

            var readiness = SyncReadiness.UpToDate;
            if (syncthingMonitor != null)
            {
                try
                {
                    var snapshot = await syncthingMonitor.GetSyncStatusAsync(server, cancellationToken).ConfigureAwait(false);
                    readiness = snapshot.Readiness;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _output.WriteLine($"[WARNING] Could not read the Syncthing state of {name} before stopping it: {ex.Message}");
                    readiness = SyncReadiness.Unknown;
                }
            }

            startStates[name] = new ServerStartState(readiness, poolStatus, siteStatus);
        }
    }

    private async Task PerformSyncthingOrchestrationAsync(
        IIisManager manager,
        ServerInfo localServerInfo,
        string nestedPath,
        ServerInfo[] remoteServers,
        ISyncthingMonitorService syncthingMonitor,
        Dictionary<string, ServerStartState> startStates,
        CancellationToken cancellationToken)
    {
        _output.WriteLine("=== SYNCTHING ORCHESTRATION MODE ===");
        _output.WriteLine($"[INFO] Monitoring {remoteServers.Length} remote servers for Syncthing sync completion...");

        var serversWithoutConfig = remoteServers
            .Where(s => string.IsNullOrEmpty(s.SyncthingDeviceId) || s.SyncthingFolderIds.Count == 0)
            .ToList();

        if (serversWithoutConfig.Any())
        {
            _output.WriteLine($"[WARNING] {serversWithoutConfig.Count} servers missing Syncthing configuration:");
            foreach (var server in serversWithoutConfig)
            {
                var folderIdsStr = string.Join(", ", server.SyncthingFolderIds);
                _output.WriteLine($"    - {server.Name}: DeviceId={server.SyncthingDeviceId}, FolderIds=[{folderIdsStr}]");
            }
        }

        var serversToMonitor = remoteServers
            .Where(s => !string.IsNullOrEmpty(s.SyncthingDeviceId) && s.SyncthingFolderIds.Count > 0)
            .ToList();

        if (serversToMonitor.Count == 0)
        {
            _output.WriteLine("[ERROR] No servers with valid Syncthing configuration found!");
            return;
        }

        var excluded = new List<(ServerInfo Server, SyncWaitExclusion Reason)>();
        foreach (var server in serversToMonitor.ToList())
        {
            if (!startStates.TryGetValue(server.Name ?? string.Empty, out var state))
            {
                continue;
            }

            var reason = SyncWaitEligibility.Decide(state);
            if (reason == SyncWaitExclusion.None)
            {
                continue;
            }

            excluded.Add((server, reason));
            serversToMonitor.Remove(server);
        }

        foreach (var (server, reason) in excluded)
        {
            _output.WriteLine($"[INFO] Not waiting for {server.Name}: {SyncWaitEligibility.Explain(reason)}. Its pool and site are left as they were.");
        }

        if (serversToMonitor.Count == 0)
        {
            _output.WriteLine($"[WARNING] Every remote server was excluded from the wait ({excluded.Count} of them), so there is nothing to wait for.");
            return;
        }

        _output.WriteLine($"[INFO] Monitoring {serversToMonitor.Count} servers with valid Syncthing configuration");

        var completedServers = new ConcurrentBag<ServerInfo>();

        await _metricsService.MeasureAsync("syncthing_orchestration", async () =>
        {
            var completedList = await syncthingMonitor.WaitForMultipleServersAsync(
                serversToMonitor,
                async (completedServer) =>
                {
                    _output.WriteLine($"[ORCHESTRATION] Server {completedServer.Name} sync completed! Starting services...");

                    if (!string.IsNullOrWhiteSpace(completedServer.PoolName))
                    {
                        var startPoolResult = await manager.StartAppPoolAsync(
                            completedServer.Name ?? "",
                            completedServer.PoolName,
                            cancellationToken);

                        if (startPoolResult.IsSuccess)
                        {
                            _output.WriteLine($"[OK] Started app pool '{completedServer.PoolName}' on {completedServer.Name}");
                        }
                        else
                        {
                            _output.WriteLine($"[ERROR] Failed to start app pool '{completedServer.PoolName}' on {completedServer.Name}: {startPoolResult.ErrorMessage}");
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(completedServer.SiteName))
                    {
                        var startSiteResult = await manager.StartWebsiteAsync(
                            completedServer.Name ?? "",
                            completedServer.SiteName,
                            cancellationToken);

                        if (startSiteResult.IsSuccess)
                        {
                            _output.WriteLine($"[OK] Started website '{completedServer.SiteName}' on {completedServer.Name}");
                        }
                        else
                        {
                            _output.WriteLine($"[ERROR] Failed to start website '{completedServer.SiteName}' on {completedServer.Name}: {startSiteResult.ErrorMessage}");
                        }
                    }

                    await RefreshServerStatusIfNeededAsync(completedServer, true, cancellationToken).ConfigureAwait(false);

                    completedServers.Add(completedServer);
                },
                cancellationToken);

            _output.WriteLine($"[INFO] Sync monitoring completed for {completedList.Count}/{serversToMonitor.Count} servers");

            _metricsService.SetGauge("syncthing_completed_servers", completedList.Count);
            _metricsService.SetGauge("syncthing_monitored_servers", serversToMonitor.Count);

            return Task.CompletedTask;
        }).ConfigureAwait(false);

        _output.WriteLine("[OK] All remote servers synchronized and started!");
        _output.WriteLine($"[INFO] Successfully started {completedServers.Count} remote servers");

        _output.WriteLine("[INFO] Starting local server...");
        await PerformStartupOperationsAsync(manager, localServerInfo, nestedPath, true, cancellationToken).ConfigureAwait(false);

        _output.WriteLine("=== SYNCTHING ORCHESTRATION COMPLETED ===");
        _metricsService.IncrementCounter("syncthing_orchestration_completed");
        _metricsService.IncrementCounter("successful_deployments_count");
    }
}
