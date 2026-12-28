using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Statistics;
using CreatioHelper.Models;
using CreatioHelper.Services;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Shared.Interfaces;
using CreatioHelper.Infrastructure.Services;
using CreatioHelper.Application.Operations;
using System.Threading;
using CreatioHelper.Domain.ValueObjects;
using CreatioHelper.Shared.Utils;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using SkiaSharp;
using System.Text.Json;
using Avalonia.Threading;
using Version = System.Version;

namespace CreatioHelper.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    private bool _isInitializing;
    private bool _settingsLoaded = false;
    private readonly Dictionary<ServerInfo, PropertyChangedEventHandler> _serverHandlers = new();
    private readonly IServerStatusService _statusService;
    private readonly IIisManager _iisManager;
    private readonly IisService _iisService;
    private readonly ISettingsService _settingsService;
    private readonly IAppSettingsManager _appSettingsManager;
    private readonly IOperationsService _operationsService;
    private readonly IDialogService _dialogService;
    private readonly IConfigurationBackupService _configurationBackupService;
    private readonly ISystemServiceManager _systemServiceManager;
    private readonly IRedisManagerFactory _redisManagerFactory;
    private readonly IWorkspacePreparer _workspacePreparer;
    private readonly IPackageCleaner _packageCleaner;
    private Version _sitePathWithVersion = new();
    private readonly IOutputWriter _output;
    private readonly IMetricsService _metricsService;
    private int _isLocalStatusRefreshing;
    private CancellationTokenSource? _localStatusCts;
    private IDisposable? _localStatusTimer;
    private readonly IUIDispatcher _uiDispatcher;
    private readonly IConnectionStringsEditor _connStringsEditor;
    private readonly SiteProductCache _siteProductCache;
    private readonly ICreatioProductReader _productReader;

    private static readonly System.Net.Http.HttpClient _healthClient = new(new System.Net.Http.HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = System.Net.Http.HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
    })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    [ObservableProperty] private bool _isLocalStatusVisible;
    [ObservableProperty] private string _localVersionText = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartLocalIis))]
    [NotifyPropertyChangedFor(nameof(CanStopLocalIis))]
    [NotifyPropertyChangedFor(nameof(CanStartLocalPool))]
    [NotifyPropertyChangedFor(nameof(CanStopLocalPool))]
    private string _localPoolStatus = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartLocalIis))]
    [NotifyPropertyChangedFor(nameof(CanStopLocalIis))]
    [NotifyPropertyChangedFor(nameof(CanStartLocalSite))]
    [NotifyPropertyChangedFor(nameof(CanStopLocalSite))]
    private string _localSiteStatus = "";
    [ObservableProperty] private string _localServiceStatus = "";
    [ObservableProperty] private string _localAppHealth = "";
    [ObservableProperty] private string _localDbName = "";
    [ObservableProperty] private string _localRedisDb = "";
    [ObservableProperty] private bool _isMsSqlSite;

    public ToolsViewModel ToolsVm { get; }
    public ScriptsViewModel ScriptsVm { get; }
    public ConnectionStringsViewModel ConnStrVm { get; }
    public CleanupViewModel CleanupVm { get; }

    public MainWindowViewModel(
        IOutputWriter output,
        ISettingsService settingsService,
        IOperationsService operationsService,
        IDialogService dialogService,
        IConfigurationBackupService configurationBackupService,
        IServerStatusService statusService,
        IIisManager iisManager,
        IisService iisService,
        ISystemServiceManager systemServiceManager,
        IRedisManagerFactory redisManagerFactory,
        IWorkspacePreparer workspacePreparer,
        IPackageCleaner packageCleaner,
        IMetricsService metricsService,
        IWebConfigEditor webConfigEditor,
        IConnectionStringsEditor connStringsEditor,
        IModuleCleanupService moduleCleanup,
        IWindowsFeaturesService windowsFeatures,
        ITerrasoftSvnCleanupService svnCleanup,
        IUIDispatcher uiDispatcher,
        IAppSettingsManager appSettingsManager,
        IDbSchemaIntrospector schemaIntrospector,
        ICleanupClassifier cleanupClassifier,
        ICleanupPlanner cleanupPlanner,
        ICleanupKeepResolver cleanupKeepResolver,
        ICleanupKeepStore cleanupKeepStore,
        ICleanupOverrideStore cleanupOverrideStore,
        ICleanupExecutor cleanupExecutor,
        ICleanupDecisionStore cleanupDecisionStore,
        ICleanupSettingsProfileStore cleanupSettingsProfiles,
        ICreatioProductReader productReader)
    {
        _output = output;
        _uiDispatcher = uiDispatcher;
        _connStringsEditor = connStringsEditor;
        _siteProductCache = new SiteProductCache(productReader, output);
        _productReader = productReader;
        ToolsVm = new ToolsViewModel(webConfigEditor, GetResolvedSitePath);
        ScriptsVm = new ScriptsViewModel(_output, windowsFeatures, moduleCleanup, svnCleanup, GetResolvedSitePath);
        ConnStrVm = new ConnectionStringsViewModel(connStringsEditor, webConfigEditor, GetResolvedSitePath, GetResolvedSiteVersion);
        CleanupVm = new CleanupViewModel(schemaIntrospector, cleanupClassifier, cleanupPlanner, cleanupKeepResolver, cleanupKeepStore, cleanupOverrideStore, cleanupExecutor, cleanupDecisionStore, cleanupSettingsProfiles, connStringsEditor, dialogService, output, operationsService, GetResolvedSitePath, ResolveLocalIisServer);
        ConnStrVm.ConfigSaved += (_, _) => RefreshDataStores();
        CleanupVm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(CleanupViewModel.IsBusy))
            {
                OnPropertyChanged(nameof(CanUseSiteTabs));
                OnPropertyChanged(nameof(CanRefreshIisSites));
                ScriptsVm.CanRunSiteTools = CanUseSiteTabs;
            }
        };
        _metricsService = metricsService;
        _settingsService = settingsService;
        _appSettingsManager = appSettingsManager;
        _operationsService = operationsService;
        _operationsService.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(IOperationsService.IsBusy))
            {
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(AreControlsEnabled));
                RefreshSiteOperationsAvailability();
                OnPropertyChanged(nameof(CanRestartLocalIis));
                NotifyIisControlsChanged();
                OnPropertyChanged(nameof(CanRestartLocalService));
                if (!_operationsService.IsBusy)
                {
                    _ = Dispatcher.UIThread.InvokeAsync(RefreshMetricsAsync);
                    _ = RefreshLocalStatusAsync();
                }
            }
            else if (args.PropertyName == nameof(IOperationsService.StartButtonText))
                OnPropertyChanged(nameof(StartButtonText));
            else if (args.PropertyName == nameof(IOperationsService.IsStopButtonEnabled))
                OnPropertyChanged(nameof(IsStopButtonEnabled));
        };
        _dialogService = dialogService;
        _configurationBackupService = configurationBackupService;
        _statusService = statusService;
        _isInitializing = true;
        _iisManager = iisManager;
        _iisService = iisService;
        _systemServiceManager = systemServiceManager;
        _redisManagerFactory = redisManagerFactory;
        _workspacePreparer = workspacePreparer;
        _packageCleaner = packageCleaner;

        // Initialize Syncthing commands
        ResumeAllSyncthingFoldersCommand = new AsyncRelayCommand(ResumeAllSyncthingFolders);
        PauseAllSyncthingFoldersCommand = new AsyncRelayCommand(PauseAllSyncthingFolders);

        // Initialize IIS bulk commands
        StartAllIisCommand = new AsyncRelayCommand(StartAllIis);
        StopAllIisCommand = new AsyncRelayCommand(StopAllIis);
        RollingRestartCommand = new AsyncRelayCommand(RollingRestartAsync);

        // Subscribe to invalid sync data events for diagnostics
        ServerInfo.OnInvalidSyncDataReceived += (serverName, folderId, needBytes, needItems, completion) =>
        {
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            var message = $"[{timestamp}] WARNING: Invalid sync data received - Server: {serverName}, Folder: {folderId}, NeedBytes: {needBytes}, NeedItems: {needItems}, Completion: {completion:F2}%";
            FileLogService.AppendLine(message);
            _output.WriteLine(message);
        };

        _metricsService.MetricsUpdated += (_, _) =>
            Dispatcher.UIThread.Post(() => _ = RefreshMetricsAsync());

        if (_output is INotifyCleared notifyCleared)
        {
            notifyCleared.Cleared += () => Dispatcher.UIThread.InvokeAsync(ClearCharts);
        }

        if (Avalonia.Application.Current is { } app)
        {
            app.ActualThemeVariantChanged += (_, _) =>
                Dispatcher.UIThread.Post(() => { ClearChartSeries(); _ = RefreshMetricsAsync(); });
        }

        // Initialize asynchronously after construction
        _ = InitializeAsync();

        foreach (var server in ServerList)
        {
            var handler = new PropertyChangedEventHandler((_, args) =>
            {
                SaveServerSettings();
                // Notify when IIS properties change
                if (args.PropertyName == nameof(ServerInfo.PoolName) || args.PropertyName == nameof(ServerInfo.SiteName))
                {
                    OnPropertyChanged(nameof(CanUseIisBulkOperations));
                }
            });
            _serverHandlers[server] = handler;
            server.PropertyChanged += handler;
        }

        ServerList.CollectionChanged += (_, e) =>
        {
            if (e.NewItems != null)
            {
                foreach (ServerInfo item in e.NewItems)
                {
                    var handler = new PropertyChangedEventHandler((_, args) =>
                    {
                        SaveServerSettings();
                        // Notify when IIS properties change
                        if (args.PropertyName == nameof(ServerInfo.PoolName) || args.PropertyName == nameof(ServerInfo.SiteName))
                        {
                            OnPropertyChanged(nameof(CanUseIisBulkOperations));
                        }
                    });
                    _serverHandlers[item] = handler;
                    item.PropertyChanged += handler;
                }
            }

            if (e.OldItems != null)
            {
                foreach (ServerInfo item in e.OldItems)
                {
                    if (_serverHandlers.TryGetValue(item, out var handler))
                    {
                        item.PropertyChanged -= handler;
                        _serverHandlers.Remove(item);
                    }
                }
            }

            if (!_isInitializing)
            {
                SaveServerSettings();
                // Notify when ServerList changes (items added/removed)
                OnPropertyChanged(nameof(CanUseSyncthingBulkOperations));
                OnPropertyChanged(nameof(CanUseIisBulkOperations));
                OnPropertyChanged(nameof(CanRefreshServerStatuses));
            }
        };

        _isInitializing = false;

        _localStatusTimer = DispatcherTimer.Run(() =>
        {
            _ = RefreshLocalStatusAsync(fromTimer: true);
            return true;
        }, TimeSpan.FromSeconds(10));
    }

    public void StopLocalStatusTimer()
    {
        _localStatusTimer?.Dispose();
        _localStatusTimer = null;
    }

    private async Task InitializeAsync()
    {
        try
        {
            var settings = _settingsService.Load();
            
            if (OperatingSystem.IsWindows())
            {
                if (!string.IsNullOrWhiteSpace(settings.SelectedIisSitePath))
                {
                    IsFileDesignModeEnabled = _workspacePreparer.IsFileDesignModeEnabled(settings.SelectedIisSitePath);
                }
                LoadIisSites(settings);
            }
            else
            {
                ApplyServerSettings(settings);
                IsFolderMode = true;
                OnPropertyChanged(nameof(IsFolderMode));
                OnPropertyChanged(nameof(IsIisMode));
            }
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to initialize settings: {ex.Message}");
        }
        finally
        {
            _isInitializing = false;

            // Notify UI about Syncthing bulk operations availability after initialization
            OnPropertyChanged(nameof(CanUseSyncthingBulkOperations));

            // Note: InitializeSyncthingEventsListener() is called in ApplyServerSettings after settings are loaded
        }
    }
    
    public Version SitePathWithVersion
    {
        get => _sitePathWithVersion;
        set
        {
            if (SetProperty(ref _sitePathWithVersion, value))
            {
                OnPropertyChanged(nameof(SupportsFastCompile));
            }
        }
    }

    public bool IsWindows => OperatingSystem.IsWindows();
    public string ServerPanelButtonText => IsServerPanelVisible ? "Servers sync ◂" : "Servers sync ▸";

    [ObservableProperty]
    private bool _isFolderMode;

    public bool IsIisMode => !IsFolderMode;

    [ObservableProperty]
    private IisSiteInfo? _selectedIisSite;

    [ObservableProperty]
    private string? _sitePath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestartLocalService))]
    private string? _serviceName;

    [ObservableProperty]
    private string? _packagesPath;

    [ObservableProperty]
    private bool _prevalidateBeforeInstall;

    [ObservableProperty]
    private bool _resetUnlockedPackageFlags;

    [ObservableProperty]
    private string? _packagesToDeleteBefore;

    [ObservableProperty]
    private string? _packagesToDeleteAfter;

    [ObservableProperty]
    private string _newServerName = string.Empty;

    [ObservableProperty]
    private bool _isServerPanelVisible;
    
    [ObservableProperty]
    private bool _isAutoScrollEnabled = true;
    
    [ObservableProperty]
    private bool _isWrapTextEnabled;
    
    [ObservableProperty]
    private bool _isLogToFileEnabled;

    [ObservableProperty]
    private bool _skipRedisClear;

    [ObservableProperty]
    private bool _skipServerRestart;

    [ObservableProperty]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    private bool _isFileDesignModeEnabled;


    [ObservableProperty]
    private bool _isServerControlsEnabled = true;

    [ObservableProperty]
    private bool _isLoadingServerStatuses = false;

    partial void OnIsLoadingServerStatusesChanged(bool value)
    {
        OnPropertyChanged(nameof(AreControlsEnabled));
        RefreshSiteOperationsAvailability();
    }

    [ObservableProperty]
    private bool _enableFileCopySynchronization = true;

    [ObservableProperty]
    private bool _useSyncthingForSync = false;

    [ObservableProperty]
    private string? _syncthingApiUrl;

    [ObservableProperty]
    private string? _syncthingApiKey;

    [ObservableProperty]
    private string _redisServiceStatus = "";

    [ObservableProperty]
    private string? _redisServiceName;

    public bool IsBusy => _operationsService.IsBusy;

    /// <summary>
    /// Returns true when UI controls should be enabled (not busy and not loading statuses)
    /// </summary>
    private bool _isValidating;
    public bool AreControlsEnabled => !IsBusy && !IsLoadingServerStatuses && !_isValidating;

    [ObservableProperty]
    private string? _siteUrl;

    public bool HasSiteUrl => !string.IsNullOrWhiteSpace(SiteUrl);

    partial void OnSiteUrlChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSiteUrl));
    }

    [ObservableProperty]
    private string? _siteProduct;

    public bool HasSiteProduct => !string.IsNullOrWhiteSpace(SiteProduct);

    partial void OnSiteProductChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSiteProduct));
    }

    [ObservableProperty]
    private string? _iisSiteText;

    private bool _lastIisSiteTextValid = true;

    partial void OnIisSiteTextChanged(string? value)
    {
        RefreshSiteOperationsAvailability();

        var valid = IsIisSiteTextValid;
        if (valid == _lastIisSiteTextValid)
        {
            return;
        }

        _lastIisSiteTextValid = valid;
        RefreshFileDesignMode();
        InvalidateLocalStatus();
    }

    public bool IsIisSiteTextValid =>
        SelectedIisSite != null &&
        (IisSiteText == null ||
         string.Equals(SelectedIisSite.Name, IisSiteText.Trim(), StringComparison.OrdinalIgnoreCase));

    public bool HasResolvedSite =>
        IsIisMode
            ? IsIisSiteTextValid && !string.IsNullOrWhiteSpace(SelectedIisSite!.Path)
            : !string.IsNullOrWhiteSpace(SitePath);

    public bool AreSiteOperationsEnabled => AreControlsEnabled && HasResolvedSite;

    public bool CanUseSiteTabs => AreSiteOperationsEnabled && !CleanupVm.IsBusy;

    private bool CanReadIisSites => IsWindows && IsIisMode && AreControlsEnabled && !CleanupVm.IsBusy;

    public bool CanRefreshIisSites => CanReadIisSites && !IsRefreshingIisSites;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRefreshIisSites))]
    private bool _isRefreshingIisSites;

    [RelayCommand]
    private async Task RefreshIisSitesAsync()
    {
        if (!CanRefreshIisSites)
        {
            return;
        }

        IsRefreshingIisSites = true;
        _localStatusCts?.Cancel();
        try
        {
            var sites = await _iisService.ReadCreatioSitesAsync();
            if (!CanReadIisSites)
            {
                return;
            }

            var selectedName = SelectedIisSite?.Name;
            _localStatusCts?.Cancel();
            _siteProductCache.Invalidate();
            IisSites.Clear();
            foreach (var site in sites)
            {
                IisSites.Add(site);
            }

            SelectedIisSite = sites.FirstOrDefault(site => string.Equals(site.Name, selectedName, StringComparison.OrdinalIgnoreCase))
                ?? sites.FirstOrDefault();
            IisSiteText = SelectedIisSite?.Name;
            OnPropertyChanged(nameof(HasIisSites));
            RefreshFileDesignMode();
            await RefreshLocalStatusAsync(fromTimer: false, checkAppHealth: false);
            if (_localStatusCts is { } statusCts)
            {
                _ = RefreshIisHealthAsync(statusCts.Token);
            }
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Could not refresh IIS sites: {ex.Message}");
        }
        finally
        {
            IsRefreshingIisSites = false;
        }
    }

    [RelayCommand]
    private void OpenSiteUrl()
    {
        var url = SiteUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Could not open {url}: {ex.Message}");
        }
    }

    [RelayCommand]
    private void OpenSiteFolder()
    {
        var path = GetResolvedSitePath();
        if (string.IsNullOrWhiteSpace(path))
        {
            _output.WriteLine("[WARN] No site is selected.");
            return;
        }

        if (!Directory.Exists(path))
        {
            _output.WriteLine($"[ERROR] Site folder does not exist: {path}");
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Could not open {path}: {ex.Message}");
        }
    }

    private void RefreshSiteOperationsAvailability()
    {
        OnPropertyChanged(nameof(CanRefreshIisSites));
        OnPropertyChanged(nameof(IsIisSiteTextValid));
        OnPropertyChanged(nameof(HasResolvedSite));
        OnPropertyChanged(nameof(AreSiteOperationsEnabled));
        OnPropertyChanged(nameof(CanUseSiteTabs));
        ScriptsVm.CanRunSiteTools = CanUseSiteTabs;
    }

    public string SyncModeButtonText
    {
        get
        {
            if (UseSyncthingForSync)
                return "SyncSystem: Syncthing";
            if (EnableFileCopySynchronization)
                return "SyncSystem: File Copy";
            return "SyncSystem: Built-in";
        }
    }

    public bool HasSyncthingApiUrl => !string.IsNullOrEmpty(SyncthingApiUrl);

    public string StartButtonText => _operationsService.StartButtonText;

    public bool IsStopButtonEnabled => _operationsService.IsStopButtonEnabled;

    public bool HasIisSites => IisSites.Any(site => !string.IsNullOrEmpty(site.Path) && !string.IsNullOrEmpty(site.PoolName));

    public bool CanRestartLocalIis =>
        IsWindows &&
        IsIisMode &&
        SelectedIisSite != null &&
        !string.IsNullOrWhiteSpace(SelectedIisSite.PoolName) &&
        !IsBusy;

    public bool CanRestartLocalService =>
        IsWindows &&
        IsFolderMode &&
        !string.IsNullOrWhiteSpace(ServiceName) &&
        !IsBusy;

    private static bool IsStarted(string status) => string.Equals(status, "Started", StringComparison.OrdinalIgnoreCase);

    private static bool IsStopped(string status) => string.Equals(status, "Stopped", StringComparison.OrdinalIgnoreCase);

    public bool CanStartLocalPool => CanRestartLocalIis && IsStopped(LocalPoolStatus);

    public bool CanStopLocalPool => CanRestartLocalIis && IsStarted(LocalPoolStatus);

    public bool CanStartLocalSite => CanRestartLocalIis && IsStopped(LocalSiteStatus);

    public bool CanStopLocalSite => CanRestartLocalIis && IsStarted(LocalSiteStatus);

    public bool CanStartLocalIis => CanStartLocalPool && CanStartLocalSite;

    public bool CanStopLocalIis => CanStopLocalPool && CanStopLocalSite;

    private void NotifyIisControlsChanged()
    {
        OnPropertyChanged(nameof(CanStartLocalPool));
        OnPropertyChanged(nameof(CanStopLocalPool));
        OnPropertyChanged(nameof(CanStartLocalSite));
        OnPropertyChanged(nameof(CanStopLocalSite));
        OnPropertyChanged(nameof(CanStartLocalIis));
        OnPropertyChanged(nameof(CanStopLocalIis));
    }


    public ObservableCollection<IisSiteInfo> IisSites { get; } = new();

    public ObservableCollection<ServerInfo> ServerList { get; } = new();

    [RelayCommand]
    private void AddServer()
    {
        if (!string.IsNullOrWhiteSpace(NewServerName) && ServerList.All(s => s.Name?.Equals(NewServerName.Trim(), StringComparison.OrdinalIgnoreCase) != true))
        {
            ServerList.Add(new ServerInfo
            {
                Name = new ServerName(NewServerName.Trim()),
                NetworkPath = new NetworkPath(NewServerName.Trim())
            });

            NewServerName = string.Empty;
        }
    }

    [RelayCommand]
    private async Task RemoveServerAsync(ServerInfo server)
    {
        if (!ServerList.Contains(server))
        {
            return;
        }

        var confirmed = await _dialogService.ConfirmAsync(
            "Remove server",
            $"Remove \"{server.Name}\" from the server list?\n\nThe server itself is not affected - only this list entry is removed.");

        if (!confirmed)
        {
            return;
        }

        ServerList.Remove(server);
    }
    
    [RelayCommand]
    private void ToggleServerPanel()
    {
        IsServerPanelVisible = !IsServerPanelVisible;
    }

    public void ClearLogCommand()
    {
        _output.Clear();
    }

    private void ClearCharts()
    {
        _metricsService.ClearHistory();
        ClearChartSeries();
    }

    private void ClearChartSeries()
    {
        _sessionColorMap.Clear();
        foreach (var key in _pieSeriesMap.Keys.ToList())
        {
            _pieSeriesCollection.Remove(_pieSeriesMap[key].Series);
            _pieSeriesMap.Remove(key);
        }
        foreach (var key in _pipelineSeriesMap.Keys.ToList())
        {
            _pipelineSeriesCollection.Remove(_pipelineSeriesMap[key].Series);
            _pipelineSeriesMap.Remove(key);
        }
        PipelineXAxes = new[] { new Axis() };
        PipelineYAxes = new[] { new Axis() };
        TotalDurationText = string.Empty;
        LegendItems.Clear();
    }
    
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RefreshServerStatus(ServerInfo server)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        await _statusService.RefreshServerStatusOnUIThreadAsync(server);
    }

    [RelayCommand]
    private async Task RefreshAllServersStatus()
    {
        if (ServerList.Count == 0) return;
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            IsLoadingServerStatuses = true;
            await _statusService.RefreshMultipleServerStatusOnUIThreadAsync(ServerList.ToArray());
        }
        finally
        {
            IsLoadingServerStatuses = false;
        }
    }
    
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StopPool(ServerInfo server)
    {
        if (string.IsNullOrWhiteSpace(server.PoolName))
        {
            _output.WriteLine($"[ERROR] Pool name is not configured for server '{server.Name ?? "Unknown"}'");
            return;
        }

        server.IsStatusLoading = true;
        
        try
        {
            _output.WriteSeparator($"Stop pool - {server.Name ?? "Unknown"}");
            _output.WriteLine($"[INFO] Stopping application pool '{server.PoolName}' on server '{server.Name ?? "Unknown"}'...");
            var result = await _iisManager.StopAppPoolAsync(server.Name ?? Environment.MachineName, server.PoolName, CancellationToken.None);
            if (result.IsSuccess)
            {
                if (OperatingSystem.IsWindows())
                {
                    var serverInfo = await _statusService.RefreshServerStatusOnUIThreadAsync(server);
                    _output.WriteLine($"[SUCCESS] Application pool '{server.PoolName}' status {serverInfo.PoolStatus} on server '{server.Name ?? "Unknown"}'.");
                }
            }
            else
            {
                _output.WriteLine($"[ERROR] Failed to stop application pool: {result.ErrorMessage}");
            }
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to stop application pool '{server.PoolName}': {ex.Message}");
        }
        finally
        {
            server.IsStatusLoading = false;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StartPool(ServerInfo server)
    {
        if (string.IsNullOrWhiteSpace(server.PoolName))
        {
            _output.WriteLine($"[ERROR] Pool name is not configured for server '{server.Name ?? "Unknown"}'");
            return;
        }

        server.IsStatusLoading = true;
        
        try
        {
            _output.WriteSeparator($"Start pool - {server.Name ?? "Unknown"}");
            _output.WriteLine($"[INFO] Starting application pool '{server.PoolName}' on server '{server.Name ?? "Unknown"}'...");
            
            var result = await _iisManager.StartAppPoolAsync(server.Name ?? Environment.MachineName, server.PoolName, CancellationToken.None);
            if (result.IsSuccess)
            {
                if (OperatingSystem.IsWindows())
                {
                    var serverInfo = await _statusService.RefreshServerStatusOnUIThreadAsync(server);
                    _output.WriteLine($"[SUCCESS] Application pool '{server.SiteName}' status {serverInfo.SiteStatus} on server '{server.Name ?? "Unknown"}'.");
                }
            }
            else
            {
                _output.WriteLine($"[ERROR] Failed to start application pool: {result.ErrorMessage}");
            }
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to start application pool '{server.PoolName}': {ex.Message}");
        }
        finally
        {
            server.IsStatusLoading = false;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StopSite(ServerInfo server)
    {
        if (string.IsNullOrWhiteSpace(server.SiteName))
        {
            _output.WriteLine($"[ERROR] Site name is not configured for server '{server.Name ?? "Unknown"}'");
            return;
        }

        server.IsStatusLoading = true;
        
        try
        {
            _output.WriteSeparator($"Stop site - {server.Name ?? "Unknown"}");
            _output.WriteLine($"[INFO] Stopping website '{server.SiteName}' on server '{server.Name ?? "Unknown"}'...");
            
            var result = await _iisManager.StopWebsiteAsync(server.Name ?? Environment.MachineName, server.SiteName, CancellationToken.None);
            if (result.IsSuccess)
            {
                if (OperatingSystem.IsWindows())
                {
                    var serverInfo = await _statusService.RefreshServerStatusOnUIThreadAsync(server);
                    _output.WriteLine($"[SUCCESS] Website '{server.SiteName}' status {serverInfo.SiteStatus} on server '{server.Name ?? "Unknown"}'.");
                }
            }
            else
            {
                _output.WriteLine($"[ERROR] Failed to stop website: {result.ErrorMessage}");
            }
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to stop website '{server.SiteName}': {ex.Message}");
        }
        finally
        {
            server.IsStatusLoading = false;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StartSite(ServerInfo server)
    {
        if (string.IsNullOrWhiteSpace(server.SiteName))
        {
            _output.WriteLine($"[ERROR] Site name is not configured for server '{server.Name ?? "Unknown"}'");
            return;
        }

        server.IsStatusLoading = true;

        try
        {
            _output.WriteSeparator($"Start site - {server.Name ?? "Unknown"}");
            _output.WriteLine($"[INFO] Starting website '{server.SiteName}' on server '{server.Name ?? "Unknown"}'...");

            var result = await _iisManager.StartWebsiteAsync(server.Name ?? Environment.MachineName, server.SiteName, CancellationToken.None);
            if (result.IsSuccess)
            {
                if (OperatingSystem.IsWindows())
                {
                    var serverInfo = await _statusService.RefreshServerStatusOnUIThreadAsync(server);
                    _output.WriteLine($"[SUCCESS] Website '{server.SiteName}' status {serverInfo.SiteStatus} on server '{server.Name ?? "Unknown"}'.");
                }
            }
            else
            {
                _output.WriteLine($"[ERROR] Failed to start website: {result.ErrorMessage}");
            }
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to start website '{server.SiteName}': {ex.Message}");
        }
        finally
        {
            server.IsStatusLoading = false;
        }
    }
    
    [RelayCommand]
    private async Task Start()
    {
        await _operationsService.StartOperation(this, CompileMode.Incremental);
    }

    [RelayCommand]
    private async Task StartFull()
    {
        await _operationsService.StartOperation(this, CompileMode.Full);
    }

    [RelayCommand]
    private async Task StartFast()
    {
        await _operationsService.StartOperation(this, CompileMode.Fast);
    }

    [RelayCommand]
    private async Task StartExtra()
    {
        await _operationsService.StartOperation(this, CompileMode.Extra);
    }

    public bool SupportsFastCompile
    {
        get
        {
            var version = GetResolvedSiteVersion();
            return version != null && version >= Constants.MinimumVersionForFastCompile;
        }
    }

    [RelayCommand]
    private void Stop()
    {
        _operationsService.StopOperation();
    }

    [RelayCommand]
    private async Task RestoreConfiguration()
    {
        string? sitePath = IsIisMode ? SelectedIisSite?.Path : SitePath;
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            await _dialogService.ConfirmAsync("Restore configuration", "Select a site first.");
            return;
        }

        var backup = _configurationBackupService.Read(sitePath);
        if (!backup.Exists || backup.IsEmpty)
        {
            await _dialogService.ConfirmAsync("Restore configuration",
                $"Nothing to restore.\n\nNo backup was found in:\n{backup.Path}\n\nA backup is created automatically by every package installation.");
            return;
        }

        if (!_configurationBackupService.IsRestoreSupported(sitePath))
        {
            await _dialogService.ConfirmAsync("Restore configuration",
                $"Restore requires Creatio {Constants.MinimumVersionForRestoreConfiguration} or later.");
            return;
        }

        var message = new StringBuilder();
        message.AppendLine($"Roll back to the state before the last package installation of {backup.CreatedOn:yyyy-MM-dd HH:mm}?");
        message.AppendLine();
        message.AppendLine($"Packages to roll back ({backup.ChangedPackages.Count}):");
        foreach (var package in backup.ChangedPackages.Take(10))
        {
            message.AppendLine($"  • {package.Name}");
        }
        if (backup.ChangedPackages.Count > 10)
        {
            message.AppendLine($"  … and {backup.ChangedPackages.Count - 10} more");
        }

        if (backup.PackagesToRemove.Count > 0)
        {
            message.AppendLine();
            message.AppendLine($"Packages to remove ({backup.PackagesToRemove.Count}):");
            foreach (var entry in backup.PackagesToRemove.Take(10))
            {
                message.AppendLine($"  • {entry.Name}");
            }
        }

        message.AppendLine();
        message.AppendLine("This cannot be undone. Database structure changes are not reverted, and any manual edits made after the installation will be lost.");

        if (!await _dialogService.ConfirmAsync("Restore configuration", message.ToString()))
        {
            return;
        }

        await _operationsService.RestoreConfiguration(this);
    }

    [RelayCommand]
    private async Task RestartLocalIis()
    {
        if (SelectedIisSite == null || string.IsNullOrWhiteSpace(SelectedIisSite.PoolName))
        {
            _output.WriteLine("[INFO] No IIS site selected — cannot restart pool/site.");
            return;
        }

        _output.Clear();
        _output.WriteSeparator("Restart IIS pool and site");
        var local = BuildIisServer();
        if (local is null)
        {
            _output.WriteLine("[INFO] No IIS site selected — cannot restart pool/site.");
            return;
        }
        await _operationsService.RestartAllIisAsync(new[] { local });
    }

    [RelayCommand]
    private Task StartLocalIis() => ChangeLocalIisStateAsync(start: true, pool: true, site: true, "Start IIS pool and site");

    [RelayCommand]
    private Task StopLocalIis() => ChangeLocalIisStateAsync(start: false, pool: true, site: true, "Stop IIS pool and site");

    [RelayCommand]
    private Task StartLocalPool() => ChangeLocalIisStateAsync(start: true, pool: true, site: false, "Start IIS pool");

    [RelayCommand]
    private Task StopLocalPool() => ChangeLocalIisStateAsync(start: false, pool: true, site: false, "Stop IIS pool");

    [RelayCommand]
    private Task StartLocalSite() => ChangeLocalIisStateAsync(start: true, pool: false, site: true, "Start IIS site");

    [RelayCommand]
    private Task StopLocalSite() => ChangeLocalIisStateAsync(start: false, pool: false, site: true, "Stop IIS site");

    private async Task ChangeLocalIisStateAsync(bool start, bool pool, bool site, string title)
    {
        var local = BuildIisServer();
        if (local is null)
        {
            _output.WriteLine("[INFO] No IIS site selected — cannot change its state.");
            return;
        }

        _output.Clear();
        _output.WriteSeparator(title);
        if (pool && start)
        {
            await _operationsService.SetAppPoolStateAsync(local, start: true);
        }

        if (site)
        {
            await _operationsService.SetWebsiteStateAsync(local, start);
        }

        if (pool && !start)
        {
            await _operationsService.SetAppPoolStateAsync(local, start: false);
        }

        await RefreshLocalStatusAsync();
    }

    [RelayCommand]
    private async Task RestartLocalService()
    {
        if (!CanRestartLocalService)
        {
            _output.WriteLine("[INFO] No service is configured — cannot restart it.");
            return;
        }

        var local = new ServerInfo
        {
            Name = new ServerName(Environment.MachineName),
            ServiceName = ServiceName
        };

        _output.Clear();
        _output.WriteSeparator("Restart service");
        await _operationsService.RestartLocalServerAsync(local, SitePath ?? string.Empty, ServiceName);
    }

    private ServerInfo? BuildIisServer()
    {
        if (SelectedIisSite is null)
        {
            return null;
        }

        return new ServerInfo
        {
            Name = new ServerName(Environment.MachineName),
            SiteName = SelectedIisSite.SiteName,
            PoolName = SelectedIisSite.PoolName
        };
    }

    private ServerInfo? ResolveLocalIisServer()
    {
        if (IsIisMode)
        {
            return BuildIisServer();
        }

        if (string.IsNullOrWhiteSpace(ServiceName))
        {
            return null;
        }

        return new ServerInfo
        {
            Name = new ServerName(Environment.MachineName),
            ServiceName = ServiceName
        };
    }

    [RelayCommand]
    private async Task BrowseSitePath()
    {
        var path = await _dialogService.OpenFolderPickerAsync("Select Site Path");
        if (path != null)
        {
            SitePath = path;
        }
    }

    [RelayCommand]
    private async Task BrowsePackagesPath()
    {
        var path = await _dialogService.OpenFolderPickerAsync("Select Packages Path");
        if (path != null)
        {
            PackagesPath = path;
        }
    }

    [RelayCommand]
    private async Task LoadLicense()
    {
        var sitePath = GetResolvedSitePath();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            _output.WriteLine("[ERROR] Site path is not configured.");
            return;
        }

        var licFilePath = await _dialogService.OpenFilePickerAsync("Select license file", new[] { "*.tls" });
        if (string.IsNullOrWhiteSpace(licFilePath)) return;

        await _operationsService.ExecuteWscOperationAsync(sitePath, "LoadLicResponse",
            () => _workspacePreparer.LoadLicResponse(sitePath, licFilePath));
    }

    public static bool IsCustomerIdChanged(string? stored, string entered)
    {
        return stored is not null && !string.Equals(stored.Trim(), entered.Trim(), StringComparison.Ordinal);
    }

    public async Task<string?> ReadCustomerIdAsync()
    {
        var sitePath = GetResolvedSitePath();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            return null;
        }

        try
        {
            return await _productReader.ReadCustomerIdForSiteAsync(sitePath);
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Could not read Customer ID from the database: {ex.Message}");
            return null;
        }
    }

    public async Task ExecuteSaveLicenseRequest(string customerId, string filePath, string? storedCustomerId)
    {
        var sitePath = GetResolvedSitePath();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            _output.WriteLine("[ERROR] Site path is not configured.");
            return;
        }

        if (IsCustomerIdChanged(storedCustomerId, customerId)
            && await _dialogService.ConfirmAsync("Customer ID",
                $"Customer ID \"{customerId}\" differs from \"{storedCustomerId}\" in the database. Write the new value to the database?"))
        {
            try
            {
                await _productReader.WriteCustomerIdForSiteAsync(sitePath, customerId);
                _output.WriteLine($"Customer ID in the database changed to \"{customerId}\".");
            }
            catch (Exception ex)
            {
                _output.WriteLine($"[ERROR] Could not write Customer ID to the database: {ex.Message}");
            }
        }

        var destinationPath = Path.GetDirectoryName(filePath) ?? "";
        var fileName = Path.GetFileName(filePath);

        await _operationsService.ExecuteWscOperationAsync(sitePath, "SaveLicenseRequest",
            () => _workspacePreparer.SaveLicenseRequest(sitePath, destinationPath, customerId, fileName));
    }

    [RelayCommand]
    private async Task DownloadPackagesOp()
    {
        var sitePath = GetResolvedSitePath();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            _output.WriteLine("[ERROR] Site path is not configured.");
            return;
        }

        await _metricsService.MeasureAsync("creatio_to_fs", async () =>
        {
            await _operationsService.ExecuteWscOperationAsync(sitePath, "LoadPackagesToFileSystem",
                () => _workspacePreparer.DownloadPackages(sitePath, string.Empty));
            return true;
        });
    }

    [RelayCommand]
    private async Task ValidatePackagesOp()
    {
        if (_operationsService.IsBusy)
        {
            _output.WriteLine("[WARN] Another operation is already running.");
            return;
        }

        var sitePath = GetResolvedSitePath();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            _output.WriteLine("[ERROR] Site path is not configured.");
            return;
        }

        var pkgPath = _workspacePreparer.GetPkgPath(sitePath);
        if (string.IsNullOrWhiteSpace(pkgPath))
        {
            _output.WriteLine("[ERROR] Packages path is not configured.");
            return;
        }

        _output.Clear();
        _output.WriteSeparator("Package cleaning & validation");
        _isValidating = true;
        OnPropertyChanged(nameof(AreControlsEnabled));
        RefreshSiteOperationsAvailability();

        try
        {
            await _metricsService.MeasureAsync("clean_validate", async () =>
            {
                await Task.Run(() =>
                {
                    var cleanResult = _packageCleaner.CleanPackages(pkgPath);
                    if (!cleanResult.HasIssues)
                    {
                        _output.WriteLine("No issues found.");
                    }
                });
                return true;
            });
        }
        finally
        {
            _isValidating = false;
            OnPropertyChanged(nameof(AreControlsEnabled));
            RefreshSiteOperationsAvailability();
        }
    }

    [RelayCommand]
    private async Task LoadPackagesToDBOp()
    {
        var sitePath = GetResolvedSitePath();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            _output.WriteLine("[ERROR] Site path is not configured.");
            return;
        }

        await _metricsService.MeasureAsync("fs_to_creatio", async () =>
        {
            await _operationsService.ExecuteWscOperationAsync(sitePath, "LoadPackagesToDB",
                () => _workspacePreparer.LoadPackagesToDb(sitePath));
            return true;
        });
    }

    private string? GetResolvedSitePath()
    {
        if (IsIisMode)
            return IsIisSiteTextValid ? SelectedIisSite?.Path : null;
        return SitePath;
    }

    private Version? GetResolvedSiteVersion()
    {
        if (IsIisMode)
        {
            return SelectedIisSite?.Version;
        }
        if (SitePathWithVersion.Major > 0)
        {
            return SitePathWithVersion;
        }
        var sitePath = GetResolvedSitePath();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            return null;
        }
        var resolved = ResolveFolderSite(sitePath);
        return resolved is { Version.Major: > 0 } ? resolved.Version : null;
    }

    partial void OnIsFolderModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsIisMode));
        OnPropertyChanged(nameof(SupportsFastCompile));
        OnPropertyChanged(nameof(CanUseIisBulkOperations));
        OnPropertyChanged(nameof(CanRestartLocalIis));
        NotifyIisControlsChanged();
        OnPropertyChanged(nameof(CanRestartLocalService));
        OnPropertyChanged(nameof(SkipServerRestartText));
        OnPropertyChanged(nameof(IsSkipServerRestartAvailable));
        RefreshSiteOperationsAvailability();
        SaveServerSettings();
        InvalidateLocalStatus();
    }

    partial void OnIsServerPanelVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(ServerPanelButtonText));
        SaveServerSettings();
    }

    partial void OnPackagesPathChanged(string? value) => SaveServerSettings();
    partial void OnPrevalidateBeforeInstallChanged(bool value) => SaveServerSettings();
    partial void OnResetUnlockedPackageFlagsChanged(bool value) => SaveServerSettings();
    partial void OnSkipRedisClearChanged(bool value) => SaveServerSettings();
    partial void OnSkipServerRestartChanged(bool value) => SaveServerSettings();
    partial void OnPackagesToDeleteBeforeChanged(string? value) => SaveServerSettings();
    partial void OnPackagesToDeleteAfterChanged(string? value) => SaveServerSettings();
    partial void OnSitePathChanged(string? value)
    {
        CleanupVm.ForgetSite();
        _ = CleanupVm.ShowOpenRunAsync();
        _ = CleanupVm.ShowStoredPlanAsync(quiet: true);
        _ = CleanupVm.ShowStoredDecisionsAsync(quiet: true);
        RefreshSiteOperationsAvailability();
        SaveServerSettings();
        RefreshFileDesignMode();
        SitePathWithVersion = new Version();
        InvalidateLocalStatus();
    }
    partial void OnServiceNameChanged(string? value)
    {
        SaveServerSettings();
        OnPropertyChanged(nameof(IsSkipServerRestartAvailable));
        InvalidateLocalStatus();
    }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStatusBarVisible))]
    private bool _isCleanupTabSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStatusBarVisible))]
    private bool _isDeploymentTabSelected = true;

    public bool IsStatusBarVisible => IsDeploymentTabSelected || IsCleanupTabSelected;

    partial void OnIsCleanupTabSelectedChanged(bool value)
    {
        if (!value)
        {
            return;
        }

        _ = CleanupVm.ShowOpenRunAsync();
        _ = CleanupVm.ShowStoredPlanAsync();
    }

    private string _cleanupSiteKey = string.Empty;

    partial void OnSelectedIisSiteChanged(IisSiteInfo? value)
    {
        if (value is not null && !string.Equals(value.Name, _cleanupSiteKey, StringComparison.OrdinalIgnoreCase))
        {
            _cleanupSiteKey = value.Name;
            CleanupVm.ForgetSite();
            _ = CleanupVm.ShowStoredDecisionsAsync(quiet: true);
            _ = CleanupVm.ShowOpenRunAsync();
            _ = CleanupVm.ShowStoredPlanAsync(quiet: true);
        }

        OnPropertyChanged(nameof(SelectedIisSiteVersion));
        OnPropertyChanged(nameof(SupportsFastCompile));
        OnPropertyChanged(nameof(CanRestartLocalIis));
        NotifyIisControlsChanged();
        RefreshSiteOperationsAvailability();
        SaveServerSettings();
        RefreshFileDesignMode();
        InvalidateLocalStatus();
    }

    private void RefreshFileDesignMode()
    {
        var sitePath = GetResolvedSitePath();
        IsFileDesignModeEnabled = !string.IsNullOrWhiteSpace(sitePath) && _workspacePreparer.IsFileDesignModeEnabled(sitePath);
    }

    public void InvalidateLocalStatus()
    {
        LocalVersionText = "";
        LocalPoolStatus = "";
        LocalSiteStatus = "";
        LocalServiceStatus = "";
        LocalAppHealth = "";
        LocalDbName = "";
        LocalRedisDb = "";
        IsMsSqlSite = false;
        SiteUrl = null;
        SiteProduct = null;
        if (!IsRefreshingIisSites)
        {
            _ = RefreshLocalStatusAsync();
        }
    }

    internal const string AppHealthDuringOperation = "Paused during operation";

    public Task RefreshLocalStatusAsync() => RefreshLocalStatusAsync(fromTimer: false);

    private async Task RefreshIisHealthAsync(CancellationToken cancellationToken)
    {
        var site = SelectedIisSite;
        if (!IsIisMode || site is null || _operationsService.IsBusy || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        bool StillCurrent() => IsIisMode && ReferenceEquals(SelectedIisSite, site);
        Interlocked.Increment(ref _isLocalStatusRefreshing);
        try
        {
            await _uiDispatcher.InvokeAsync(() =>
            {
                if (!cancellationToken.IsCancellationRequested && StillCurrent())
                {
                    LocalAppHealth = "Checking...";
                }
            });
            await ApplyWhenReady(CheckAppHealthAsync(BuildIisAppUrl(site), cancellationToken), StillCurrent,
                health => LocalAppHealth = health, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to check site availability: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _isLocalStatusRefreshing);
        }
    }

    private async Task RefreshLocalStatusAsync(bool fromTimer, bool checkAppHealth = true)
    {
        if (fromTimer && (IsRefreshingIisSites || Volatile.Read(ref _isLocalStatusRefreshing) != 0))
        {
            return;
        }

        var previousCts = Interlocked.Exchange(ref _localStatusCts, new CancellationTokenSource());
        previousCts?.Cancel();
        previousCts?.Dispose();
        var cancellationToken = _localStatusCts!.Token;

        Interlocked.Increment(ref _isLocalStatusRefreshing);
        try
        {
            var isIis = IsIisMode;
            var site = SelectedIisSite;
            var sitePath = SitePath;
            var serviceName = ServiceName;
            var probeApp = !_operationsService.IsBusy;

            if (isIis && site is not null)
            {
                await _uiDispatcher.InvokeAsync(() =>
                {
                    IsLocalStatusVisible = true;
                    LocalServiceStatus = "";
                    LocalVersionText = FormatVersion(site.Version);
                    LocalPoolStatus = KeepOrChecking(LocalPoolStatus);
                    LocalSiteStatus = KeepOrChecking(LocalSiteStatus);
                    if (checkAppHealth)
                    {
                        LocalAppHealth = probeApp ? KeepOrChecking(LocalAppHealth) : AppHealthDuringOperation;
                    }
                });

                var siteName = site.IsVirtualApp ? site.Name.Split('/')[0] : site.Name;
                bool StillCurrent() => IsIisMode && ReferenceEquals(SelectedIisSite, site);

                var iisPending = new List<Task>
                {
                    ApplyWhenReady(Task.Run(() => _iisService.GetLocalStatus(siteName, site.PoolName)), StillCurrent, status =>
                    {
                        LocalPoolStatus = status.PoolStatus;
                        LocalSiteStatus = status.SiteStatus;
                    }, cancellationToken),
                };

                iisPending.Add(ApplyWhenReady(Task.Run(() => ReadDataStores(site.Path)), StillCurrent, stores =>
                {
                    IsMsSqlSite = IsMsSql(stores.DbType);
                    if (!probeApp)
                    {
                        return;
                    }

                    LocalDbName = stores.DbName;
                    LocalRedisDb = stores.RedisDb;
                }, cancellationToken));

                if (probeApp)
                {
                    iisPending.Add(ApplyWhenReady(ReadSiteProductAsync(site.Path, cancellationToken), StillCurrent,
                        product => SiteProduct = product, cancellationToken));

                    var iisUrl = BuildIisAppUrl(site);
                    SiteUrl = iisUrl;
                    if (checkAppHealth)
                    {
                        iisPending.Add(ApplyWhenReady(CheckAppHealthAsync(iisUrl, cancellationToken), StillCurrent,
                            health => LocalAppHealth = health, cancellationToken));
                    }
                }

                await Task.WhenAll(iisPending);
            }
            else if (!isIis && !string.IsNullOrWhiteSpace(sitePath))
            {
                var folder = await Task.Run(() => ResolveFolderSite(sitePath));
                if (folder is null)
                {
                    await _uiDispatcher.InvokeAsync(ClearLocalStatus);
                    return;
                }

                await _uiDispatcher.InvokeAsync(() =>
                {
                    IsLocalStatusVisible = true;
                    LocalPoolStatus = "";
                    LocalSiteStatus = "";
                    if (folder.Version.Major > 0)
                    {
                        SitePathWithVersion = folder.Version;
                    }
                    LocalVersionText = FormatVersion(folder.Version);
                    LocalDbName = folder.Stores.DbName;
                    LocalRedisDb = folder.Stores.RedisDb;
                    IsMsSqlSite = IsMsSql(folder.Stores.DbType);
                    LocalServiceStatus = string.IsNullOrWhiteSpace(serviceName) ? "" : KeepOrChecking(LocalServiceStatus);
                    if (checkAppHealth)
                    {
                        LocalAppHealth = folder.AppUrl is null ? "" : probeApp ? KeepOrChecking(LocalAppHealth) : AppHealthDuringOperation;
                    }
                    SiteUrl = folder.AppUrl;
                });

                bool StillCurrent() => !IsIisMode
                    && string.Equals(SitePath, sitePath, StringComparison.Ordinal)
                    && string.Equals(ServiceName ?? "", serviceName ?? "", StringComparison.Ordinal);

                var pending = new List<Task>
                {
                    ApplyWhenReady(ReadSiteProductAsync(sitePath, cancellationToken), StillCurrent,
                        product => SiteProduct = product, cancellationToken),
                };
                if (!string.IsNullOrWhiteSpace(serviceName))
                {
                    pending.Add(ApplyWhenReady(_systemServiceManager.GetServiceStateAsync(serviceName), StillCurrent,
                        state => LocalServiceStatus = string.IsNullOrWhiteSpace(state) ? "Unknown" : state, cancellationToken));
                }
                if (folder.AppUrl is not null && probeApp && checkAppHealth)
                {
                    pending.Add(ApplyWhenReady(CheckAppHealthAsync(folder.AppUrl, cancellationToken), StillCurrent,
                        health => LocalAppHealth = health, cancellationToken));
                }
                await Task.WhenAll(pending);
            }
            else
            {
                await _uiDispatcher.InvokeAsync(ClearLocalStatus);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to refresh local status: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _isLocalStatusRefreshing);
        }
    }

    private async Task ApplyWhenReady<T>(Task<T> task, Func<bool> isStillCurrent, Action<T> apply, CancellationToken cancellationToken)
    {
        T result;
        try
        {
            result = await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        await _uiDispatcher.InvokeAsync(() =>
        {
            if (!cancellationToken.IsCancellationRequested && isStillCurrent())
            {
                apply(result);
            }
        });
    }

    private void ClearLocalStatus()
    {
        IsLocalStatusVisible = false;
        SiteProduct = null;
        LocalVersionText = "";
        LocalPoolStatus = "";
        LocalSiteStatus = "";
        LocalServiceStatus = "";
        LocalAppHealth = "";
        LocalDbName = "";
        LocalRedisDb = "";
        IsMsSqlSite = false;
    }

    private static string KeepOrChecking(string current) => current.Length == 0 ? "Checking..." : current;

    private static bool IsMsSql(string? dbType)
    {
        return string.Equals(dbType, MsSqlServerDbType, StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatVersion(Version? version) => version is { Major: > 0 } ? version.ToString() : "";

    private const string MsSqlServerDbType = "MS SQL Server";

    private sealed record DataStoreInfo(string DbName, string RedisDb, string DbType);

    private sealed record FolderSiteInfo(Version Version, string? AppUrl, DataStoreInfo Stores);

    private FolderSiteInfo? ResolveFolderSite(string sitePath)
    {
        try
        {
            if (!Directory.Exists(sitePath))
            {
                return null;
            }
            var version = CreatioHelper.Shared.Utils.AppVersionHelper.GetAppVersion(sitePath);
            return new FolderSiteInfo(version, BuildKestrelAppUrl(sitePath), ReadDataStores(sitePath));
        }
        catch
        {
            return null;
        }
    }

    private void RefreshDataStores()
    {
        if (!IsLocalStatusVisible)
        {
            return;
        }
        var sitePath = GetResolvedSitePath();
        _ = Task.Run(() => ReadDataStores(sitePath)).ContinueWith(t =>
            _uiDispatcher.InvokeAsync(() =>
            {
                LocalDbName = t.Result.DbName;
                LocalRedisDb = t.Result.RedisDb;
                IsMsSqlSite = IsMsSql(t.Result.DbType);
            }), TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    private Task<string> ReadSiteProductAsync(string? sitePath, CancellationToken cancellationToken)
        => _siteProductCache.ReadAsync(sitePath, cancellationToken);

    private DataStoreInfo ReadDataStores(string? sitePath)
    {
        if (string.IsNullOrWhiteSpace(sitePath) || !File.Exists(Path.Combine(sitePath, "ConnectionStrings.config")))
        {
            return new DataStoreInfo("", "", "");
        }

        try
        {
            var data = _connStringsEditor.Read(sitePath);
            var redisDb = data.RedisMode switch
            {
                RedisConnectionMode.Cluster => "Cluster",
                RedisConnectionMode.Sentinel => $"Sentinel ({data.SentinelDb})",
                _ => data.RedisDb.ToString(),
            };
            return new DataStoreInfo(data.DbCatalog, redisDb, data.DbType);
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[WARN] Could not read the connection settings of {sitePath}: {ex.Message}");
            return new DataStoreInfo("", "", "");
        }
    }

    private static string ResolveHost(IisSiteInfo site)
    {
        if (!string.IsNullOrWhiteSpace(site.HostName))
        {
            return site.HostName;
        }

        var ip = site.IpAddress?.Trim() ?? string.Empty;
        if (ip.Length == 0 || ip == "*" || ip == "0.0.0.0" || ip == "::")
        {
            return "localhost";
        }

        return ip.Contains(':') ? $"[{ip}]" : ip;
    }

    private static string BuildIisAppUrl(IisSiteInfo site)
    {
        var port = int.TryParse(site.Port, out var parsed) && parsed > 0 ? parsed : 80;
        var scheme = string.IsNullOrWhiteSpace(site.Protocol) ? "http" : site.Protocol;
        var host = ResolveHost(site);
        var appPath = site.IsVirtualApp ? "/" + string.Join('/', site.Name.Split('/').Skip(1)) : "";
        return $"{scheme}://{host}:{port}{appPath}";
    }

    private static string? BuildKestrelAppUrl(string sitePath)
    {
        try
        {
            var path = Path.Combine(sitePath, "appsettings.json");
            if (!File.Exists(path))
            {
                return null;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("Kestrel", out var kestrel)
                || !kestrel.TryGetProperty("Endpoints", out var endpoints))
            {
                return null;
            }
            string? httpsUrl = null;
            foreach (var endpoint in endpoints.EnumerateObject())
            {
                if (!endpoint.Value.TryGetProperty("Url", out var urlProp))
                {
                    continue;
                }
                var normalized = NormalizeKestrelUrl(urlProp.GetString() ?? "");
                if (normalized is null)
                {
                    continue;
                }
                if (normalized.StartsWith("http://", StringComparison.Ordinal))
                {
                    return normalized;
                }
                httpsUrl ??= normalized;
            }
            return httpsUrl;
        }
        catch
        {
            return null;
        }
    }

    private static string? NormalizeKestrelUrl(string url)
    {
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return null;
        }
        var scheme = url[..schemeEnd];
        var portIdx = url.LastIndexOf(':');
        if (portIdx <= schemeEnd || !int.TryParse(url[(portIdx + 1)..].TrimEnd('/'), out var port))
        {
            return null;
        }
        return $"{scheme}://localhost:{port}";
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _healthEndpointCache = new();

    private static async Task<string> CheckAppHealthAsync(string baseUrl, CancellationToken cancellationToken)
    {
        var cachedPath = _healthEndpointCache.GetValueOrDefault(baseUrl);
        var paths = cachedPath is not null ? new[] { cachedPath } : new[] { "/ping", "/" };

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var lastStatus = 0;
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                stopwatch.Restart();
                using var response = await _healthClient.GetAsync(baseUrl + path, cancellationToken);
                stopwatch.Stop();
                if (response.IsSuccessStatusCode)
                {
                    _healthEndpointCache[baseUrl] = path;
                    return $"Healthy ({stopwatch.ElapsedMilliseconds} ms)";
                }
                lastStatus = (int)response.StatusCode;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TaskCanceledException)
            {
                _healthEndpointCache.TryRemove(baseUrl, out _);
                return "No response (timeout)";
            }
            catch (Exception)
            {
                _healthEndpointCache.TryRemove(baseUrl, out _);
                return "No response";
            }
        }

        _healthEndpointCache.TryRemove(baseUrl, out _);
        return $"Unhealthy (HTTP {lastStatus})";
    }

    public Version? SelectedIisSiteVersion => SelectedIisSite?.Version;

    public string SkipServerRestartText => IsIisMode ? "Skip IIS Restart" : "Skip Service Restart";

    public bool IsSkipServerRestartAvailable => IsIisMode || !string.IsNullOrWhiteSpace(ServiceName);

    partial void OnEnableFileCopySynchronizationChanged(bool value)
    {
        SaveServerSettings();
        OnPropertyChanged(nameof(SyncModeButtonText));
        OnPropertyChanged(nameof(CanUseSyncthingBulkOperations));
    }

    partial void OnUseSyncthingForSyncChanged(bool value)
    {
        SaveServerSettings();
        OnPropertyChanged(nameof(SyncModeButtonText));
        OnPropertyChanged(nameof(CanUseSyncthingBulkOperations));

        // Reinitialize events listener when Syncthing is enabled/disabled (only after initial settings load)
        if (_settingsLoaded)
        {
            InitializeSyncthingEventsListener();
        }
    }

    partial void OnSyncthingApiUrlChanged(string? value)
    {
        SaveServerSettings();
        OnPropertyChanged(nameof(HasSyncthingApiUrl));
        OnPropertyChanged(nameof(CanUseSyncthingBulkOperations));

        // Reinitialize events listener when API URL changes (only after initial settings load)
        if (_settingsLoaded)
        {
            InitializeSyncthingEventsListener();
        }
    }

    partial void OnSyncthingApiKeyChanged(string? value)
    {
        SaveServerSettings();
        OnPropertyChanged(nameof(CanUseSyncthingBulkOperations));

        // Reinitialize events listener when API Key changes (only after initial settings load)
        if (_settingsLoaded)
        {
            InitializeSyncthingEventsListener();
        }
    }

    private void LoadIisSites(AppSettings? settings)
    {
        _iisService.LoadIisSites(IisSites, success =>
        {
            OnPropertyChanged(nameof(HasIisSites));
            if (success && settings != null)
            {
                ApplyServerSettings(settings);
            }
        });
    }

    private void ApplyServerSettings(AppSettings settings)
    {
        SitePath = settings.SitePath;
        ServiceName = settings.ServiceName;
        PackagesPath = settings.PackagesPath;
        PrevalidateBeforeInstall = settings.PrevalidateBeforeInstall;
        ResetUnlockedPackageFlags = settings.ResetUnlockedPackageFlags;
        SkipRedisClear = settings.SkipRedisClear;
        SkipServerRestart = settings.SkipServerRestart;
        PackagesToDeleteBefore = settings.PackagesToDeleteBefore;
        PackagesToDeleteAfter = settings.PackagesToDeleteAfter;

        if (!string.IsNullOrWhiteSpace(settings.SelectedIisSiteName))
        {
            var match = IisSites.FirstOrDefault(x => x.Name == settings.SelectedIisSiteName);
            SelectedIisSite = match ?? (IisSites.Count > 0 ? IisSites[0] : null);
        }
        else if (IisSites.Count > 0)
        {
            SelectedIisSite = IisSites[0];
        }

        IsFolderMode = !settings.IsIisMode;
        IsServerPanelVisible = settings.IsServerPanelVisible;
        RollingRestartBatchSize = settings.RollingRestartBatchSize;
        EnableFileCopySynchronization = settings.EnableFileCopySynchronization;
        UseSyncthingForSync = settings.UseSyncthingForSync;
        SyncthingApiUrl = settings.SyncthingApiUrl;
        SyncthingApiKey = settings.SyncthingApiKey;

        ServerList.Clear();
        foreach (var server in settings.ServerList)
            ServerList.Add(server);

        // Notify UI about Syncthing bulk operations availability after settings are applied
        if (!_isInitializing)
        {
            OnPropertyChanged(nameof(CanUseSyncthingBulkOperations));
        }

        // On Windows, settings are applied asynchronously via LoadIisSites callback
        // Mark settings as loaded and initialize listener only once after first load
        if (!_settingsLoaded)
        {
            _settingsLoaded = true;
            InitializeSyncthingEventsListener();
            _ = RefreshLocalStatusAsync();

            // Refresh server statuses at startup if panel is visible
            if (IsServerPanelVisible && ServerList.Any() && OperatingSystem.IsWindows())
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(500); // Small delay to let UI finish loading

                        // Block buttons during initial status refresh
                        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            IsLoadingServerStatuses = true;
                        });

                        await _statusService.RefreshMultipleServerStatusOnUIThreadAsync(ServerList.ToArray(), CancellationToken.None);

                        // Unblock buttons after refresh
                        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            IsLoadingServerStatuses = false;
                        });
                    }
                    catch (Exception ex)
                    {
                        _output.WriteLine($"[WARNING] Failed to refresh server statuses at startup: {ex.Message}");

                        // Ensure buttons are unblocked even on error
                        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            IsLoadingServerStatuses = false;
                        });
                    }
                });
            }
        }
    }

    private void SaveServerSettings()
    {
        if (_isInitializing) return;

        var settings = _appSettingsManager.Load();

        settings.SitePath = IsFolderMode ? SitePath : null;
        settings.ServiceName = IsFolderMode ? ServiceName : null;
        settings.SelectedIisSiteName = IsIisMode ? SelectedIisSite?.Name : null;
        settings.SelectedIisSitePath = IsIisMode ? SelectedIisSite?.Path : null;
        settings.PackagesPath = PackagesPath;
        settings.PrevalidateBeforeInstall = PrevalidateBeforeInstall;
        settings.ResetUnlockedPackageFlags = ResetUnlockedPackageFlags;
        settings.SkipRedisClear = SkipRedisClear;
        settings.SkipServerRestart = SkipServerRestart;
        settings.PackagesToDeleteBefore = PackagesToDeleteBefore;
        settings.PackagesToDeleteAfter = PackagesToDeleteAfter;
        settings.ServerList = new ObservableCollection<ServerInfo>(ServerList.Select(s => new ServerInfo
        {
            Name = s.Name,
            NetworkPath = s.NetworkPath,
            PoolName = s.PoolName,
            SiteName = s.SiteName,
            SyncthingFolderIds = new List<string>(s.SyncthingFolderIds),
            SyncthingDeviceId = s.SyncthingDeviceId
        }));
        settings.IsIisMode = IsIisMode;
        settings.IsServerPanelVisible = IsServerPanelVisible;
        settings.RollingRestartBatchSize = RollingRestartBatchSize;
        settings.EnableFileCopySynchronization = EnableFileCopySynchronization;
        settings.UseSyncthingForSync = UseSyncthingForSync;
        settings.SyncthingApiUrl = SyncthingApiUrl;
        settings.SyncthingApiKey = SyncthingApiKey;

        _settingsService.Save(settings);
    }

    [RelayCommand]
    private async Task StartService(ServerInfo server)
    {
        if (string.IsNullOrWhiteSpace(server.ServiceName))
        {
            _output.WriteLine($"[ERROR] Service name is not configured for server '{server.Name ?? "Unknown"}'");
            return;
        }

        _output.WriteSeparator($"Start service - {server.Name ?? "Unknown"}");
        var result = await _iisManager.StartServiceAsync(server.Name ?? Environment.MachineName, server.ServiceName, CancellationToken.None);
        if (result.IsSuccess)
        {
            await _statusService.RefreshServerStatusOnUIThreadAsync(server);
        }
        else
        {
            _output.WriteLine($"[ERROR] Failed to start service: {result.ErrorMessage}");
        }
    }

    [RelayCommand]
    private async Task StopService(ServerInfo server)
    {
        if (string.IsNullOrWhiteSpace(server.ServiceName))
        {
            _output.WriteLine($"[ERROR] Service name is not configured for server '{server.Name ?? "Unknown"}'");
            return;
        }

        _output.WriteSeparator($"Stop service - {server.Name ?? "Unknown"}");
        var result = await _iisManager.StopServiceAsync(server.Name ?? Environment.MachineName, server.ServiceName, CancellationToken.None);
        if (result.IsSuccess)
        {
            await _statusService.RefreshServerStatusOnUIThreadAsync(server);
        }
        else
        {
            _output.WriteLine($"[ERROR] Failed to stop service: {result.ErrorMessage}");
        }
    }

    [RelayCommand]
    private async Task StartMainService()
    {
        if (string.IsNullOrWhiteSpace(ServiceName))
        {
            _output.WriteLine("[ERROR] Service name is not specified. Please enter a service name.");
            return;
        }

        try
        {
            _output.WriteSeparator($"Start service - {ServiceName}");
            var result = await _systemServiceManager.StartServiceAsync(ServiceName);
            
            if (result)
            {
                _output.WriteLine($"[SUCCESS] Service '{ServiceName}' started successfully.");
            }
            else
            {
                _output.WriteLine($"[ERROR] Failed to start service '{ServiceName}'.");
            }
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to start service '{ServiceName}': {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task StopMainService()
    {
        if (string.IsNullOrWhiteSpace(ServiceName))
        {
            _output.WriteLine("[ERROR] Service name is not specified. Please enter a service name.");
            return;
        }

        try
        {
            _output.WriteSeparator($"Stop service - {ServiceName}");
            var result = await _systemServiceManager.StopServiceAsync(ServiceName);

            if (result)
            {
                _output.WriteLine($"[SUCCESS] Service '{ServiceName}' stopped successfully.");
            }
            else
            {
                _output.WriteLine($"[ERROR] Failed to stop service '{ServiceName}'.");
            }
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to stop service '{ServiceName}': {ex.Message}");
        }
    }

    [RelayCommand]
    private void ClearRedis()
    {
        var manager = CreateRedisManager();
        if (manager == null)
        {
            _output.WriteLine("[ERROR] Could not initialize Redis manager.");
            return;
        }

        _output.WriteSeparator("Clear Redis");
        manager.Clear();
    }

    [RelayCommand]
    private void CheckRedisStatus()
    {
        var manager = CreateRedisManager();
        if (manager == null)
        {
            _output.WriteLine("[ERROR] Could not initialize Redis manager.");
            return;
        }

        _output.WriteSeparator("Redis status");
        manager.CheckStatus();
    }

    private IRedisManager? CreateRedisManager()
    {
        string? path = null;
        if (IsFolderMode && !string.IsNullOrWhiteSpace(SitePath))
            path = SitePath;
        else if (IsIisMode && !string.IsNullOrWhiteSpace(SelectedIisSite?.Path))
            path = SelectedIisSite!.Path;

        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return null;

        try
        {
            return _redisManagerFactory.Create(path);
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to create Redis manager: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Property to check if bulk Syncthing operations are available
    /// </summary>
    public bool CanUseSyncthingBulkOperations =>
        UseSyncthingForSync &&
        !string.IsNullOrEmpty(SyncthingApiUrl) &&
        !string.IsNullOrEmpty(SyncthingApiKey) &&
        ServerList.Any(s => s.SyncthingFolderIds.Count > 0);

    public IAsyncRelayCommand ResumeAllSyncthingFoldersCommand { get; }
    public IAsyncRelayCommand PauseAllSyncthingFoldersCommand { get; }

    private async Task ResumeAllSyncthingFolders()
    {
        if (!UseSyncthingForSync)
        {
            _output.WriteLine("[INFO] Syncthing sync is not enabled");
            return;
        }

        var serversWithSyncthing = ServerList
            .Where(s => s.SyncthingFolderIds.Count > 0)
            .ToList();

        if (!serversWithSyncthing.Any())
        {
            _output.WriteLine("[INFO] No servers have Syncthing folders configured");
            return;
        }

        // Count total folders across all servers
        var totalFolders = serversWithSyncthing.Sum(s => s.SyncthingFolderIds.Count);
        _output.WriteSeparator("Resume sync");
        _output.WriteLine($"[INFO] ▶️ Resuming synchronization for {totalFolders} Syncthing folders across {serversWithSyncthing.Count} servers...");

        var monitor = _operationsService.GetSyncthingMonitor();
        if (monitor == null)
        {
            _output.WriteLine("[ERROR] Syncthing monitor is not configured");
            return;
        }

        var successCount = 0;
        foreach (var server in serversWithSyncthing)
        {
            foreach (var folderId in server.SyncthingFolderIds)
            {
                var result = await monitor.ResumeFolderAsync(folderId, CancellationToken.None);
                if (result)
                {
                    successCount++;
                }
            }
        }

        _output.WriteLine($"[OK] ✅ Resumed {successCount}/{totalFolders} folders");

        // Refresh status for all servers
        await Task.Delay(1000); // Give Syncthing a moment to update
        await _statusService.RefreshMultipleServerStatusOnUIThreadAsync(serversWithSyncthing.ToArray(), CancellationToken.None);
    }

    private async Task PauseAllSyncthingFolders()
    {
        if (!UseSyncthingForSync)
        {
            _output.WriteLine("[INFO] Syncthing sync is not enabled");
            return;
        }

        var serversWithSyncthing = ServerList
            .Where(s => s.SyncthingFolderIds.Count > 0)
            .ToList();

        if (!serversWithSyncthing.Any())
        {
            _output.WriteLine("[INFO] No servers have Syncthing folders configured");
            return;
        }

        // Count total folders across all servers
        var totalFolders = serversWithSyncthing.Sum(s => s.SyncthingFolderIds.Count);
        _output.WriteSeparator("Pause sync");
        _output.WriteLine($"[INFO] ⏸️ Pausing synchronization for {totalFolders} Syncthing folders across {serversWithSyncthing.Count} servers...");

        var monitor = _operationsService.GetSyncthingMonitor();
        if (monitor == null)
        {
            _output.WriteLine("[ERROR] Syncthing monitor is not configured");
            return;
        }

        var successCount = 0;
        foreach (var server in serversWithSyncthing)
        {
            foreach (var folderId in server.SyncthingFolderIds)
            {
                var result = await monitor.PauseFolderAsync(folderId, CancellationToken.None);
                if (result)
                {
                    successCount++;
                }
            }
        }

        _output.WriteLine($"[OK] ⏸️ Paused {successCount}/{serversWithSyncthing.Count} folders");

        // Refresh status for all servers
        await Task.Delay(1000); // Give Syncthing a moment to update
        await _statusService.RefreshMultipleServerStatusOnUIThreadAsync(serversWithSyncthing.ToArray(), CancellationToken.None);
    }

    #region IIS Bulk Operations

    /// <summary>
    /// Command properties for IIS bulk operations
    /// </summary>
    public IAsyncRelayCommand StartAllIisCommand { get; }
    public IAsyncRelayCommand StopAllIisCommand { get; }
    public IAsyncRelayCommand RollingRestartCommand { get; }

    /// <summary>
    /// Property to control visibility of IIS bulk operation buttons
    /// Only visible on Windows when IIS mode is enabled and there are servers with IIS configured
    /// </summary>
    public bool CanRefreshServerStatuses => IsWindows && ServerList.Count > 0;

    public bool CanUseIisBulkOperations =>
        IsWindows &&
        IsIisMode &&
        ServerList.Any(s => !string.IsNullOrEmpty(s.PoolName) || !string.IsNullOrEmpty(s.SiteName));

    /// <summary>
    /// Start all IIS sites and application pools for servers in the list
    /// </summary>
    [ObservableProperty] private int _rollingRestartBatchSize = 2;

    partial void OnRollingRestartBatchSizeChanged(int value)
    {
        if (value < 1)
        {
            RollingRestartBatchSize = 1;
            return;
        }

        SaveServerSettings();
    }

    private async Task RollingRestartAsync()
    {
        if (!IsWindows)
        {
            _output.WriteLine("[INFO] IIS is only available on Windows");
            return;
        }

        if (!IsIisMode)
        {
            _output.WriteLine("[INFO] IIS mode is not enabled");
            return;
        }

        var serversWithIis = ServerList
            .Where(s => !string.IsNullOrEmpty(s.PoolName) || !string.IsNullOrEmpty(s.SiteName))
            .ToList();

        if (serversWithIis.Count == 0)
        {
            _output.WriteLine("[INFO] No servers have IIS sites or pools configured");
            return;
        }

        _output.WriteSeparator("Rolling restart");
        var batchSize = Math.Clamp(RollingRestartBatchSize, 1, serversWithIis.Count);
        var batchCount = (serversWithIis.Count + batchSize - 1) / batchSize;

        _output.WriteLine($"Rolling restart of {serversWithIis.Count} servers, {batchSize} at a time ({batchCount} batches).");

        for (var index = 0; index < serversWithIis.Count; index += batchSize)
        {
            var batch = serversWithIis.Skip(index).Take(batchSize).ToList();
            var names = string.Join(", ", batch.Select(s => s.Name));
            var batchNumber = (index / batchSize) + 1;

            _output.WriteLine($"[INFO] Batch {batchNumber}/{batchCount}: {names}");

            await _operationsService.StopAllIisAsync(batch);
            await _operationsService.StartAllIisAsync(batch);
        }

        _output.WriteLine("[OK] Rolling restart completed.");
    }

    private async Task StartAllIis()
    {
        if (!IsWindows)
        {
            _output.WriteLine("[INFO] IIS is only available on Windows");
            return;
        }

        if (!IsIisMode)
        {
            _output.WriteLine("[INFO] IIS mode is not enabled");
            return;
        }

        var serversWithIis = ServerList
            .Where(s => !string.IsNullOrEmpty(s.PoolName) || !string.IsNullOrEmpty(s.SiteName))
            .ToList();

        if (!serversWithIis.Any())
        {
            _output.WriteLine("[INFO] No servers have IIS sites or pools configured");
            return;
        }

        _output.WriteSeparator("Start all IIS");
        await _operationsService.StartAllIisAsync(serversWithIis);
        // UI is automatically updated inside StartAllIisAsync for each server
    }

    /// <summary>
    /// Stop all IIS sites and application pools for servers in the list
    /// </summary>
    private async Task StopAllIis()
    {
        if (!IsWindows)
        {
            _output.WriteLine("[INFO] IIS is only available on Windows");
            return;
        }

        if (!IsIisMode)
        {
            _output.WriteLine("[INFO] IIS mode is not enabled");
            return;
        }

        var serversWithIis = ServerList
            .Where(s => !string.IsNullOrEmpty(s.PoolName) || !string.IsNullOrEmpty(s.SiteName))
            .ToList();

        if (!serversWithIis.Any())
        {
            _output.WriteLine("[INFO] No servers have IIS sites or pools configured");
            return;
        }

        _output.WriteSeparator("Stop all IIS");
        await _operationsService.StopAllIisAsync(serversWithIis);
        // UI is automatically updated inside StopAllIisAsync for each server
    }

    #endregion

    #region Syncthing Events Listener

    private SyncthingEventsListener? _syncthingEventsListener;

    /// <summary>
    /// Initialize and start Syncthing Events Listener for real-time synchronization monitoring
    /// </summary>
    private void InitializeSyncthingEventsListener()
    {
        // Stop existing listener if any
        if (_syncthingEventsListener != null)
        {
            _ = _syncthingEventsListener.StopAsync();
            _syncthingEventsListener.Dispose();
            _syncthingEventsListener = null;
        }
        
        if (!UseSyncthingForSync)
        {
            return;
        }

        // Only start if Syncthing is enabled and configured
        if (string.IsNullOrEmpty(SyncthingApiUrl) ||
            string.IsNullOrEmpty(SyncthingApiKey))
        {
            _output.WriteLine("[INFO] Syncthing Events Listener not started (not configured)");
            return;
        }

        try
        {
            var httpClientFactory = App.Services?.GetService(typeof(System.Net.Http.IHttpClientFactory))
                as System.Net.Http.IHttpClientFactory;

            if (httpClientFactory == null)
            {
                _output.WriteLine("[ERROR] HttpClientFactory not available");
                return;
            }

            _syncthingEventsListener = new SyncthingEventsListener(
                httpClientFactory,
                _output,
                SyncthingApiUrl,
                SyncthingApiKey
            );

            // Subscribe to StateChanged events
            _syncthingEventsListener.OnStateChanged += async (data) =>
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    UpdateServerStateFromEvent(data);
                });
            };

            // Subscribe to FolderCompletion events
            _syncthingEventsListener.OnFolderCompletion += async (data) =>
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    UpdateServerCompletionFromEvent(data);
                });
            };

            // Subscribe to ItemFinished events
            _syncthingEventsListener.OnItemFinished += async (data) =>
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    UpdateServerLastSyncedFile(data);
                });
            };

            // Subscribe to DeviceConnected/Disconnected events
            _syncthingEventsListener.OnDeviceConnected += async (data) =>
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    UpdateServerDeviceStatus(data.Id, connected: true);
                });
            };

            _syncthingEventsListener.OnDeviceDisconnected += async (data) =>
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    UpdateServerDeviceStatus(data.Id, connected: false);
                });
            };

            // Start listening
            _syncthingEventsListener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(500); // Small delay to let listener initialize

                    var syncthingServers = ServerList
                        .Where(s => !string.IsNullOrEmpty(s.SyncthingDeviceId) &&
                                   s.SyncthingFolderIds.Count > 0)
                        .ToArray();

                    if (syncthingServers.Any())
                    {
                        // Block buttons during initial status refresh
                        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            IsLoadingServerStatuses = true;
                        });

                        await _statusService.RefreshMultipleServerStatusOnUIThreadAsync(syncthingServers, CancellationToken.None);

                        // Unblock buttons after refresh
                        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            IsLoadingServerStatuses = false;
                        });
                    }
                }
                catch (Exception ex)
                {
                    _output.WriteLine($"[ERROR] Failed to perform initial status refresh: {ex.Message}");

                    // Ensure buttons are unblocked even on error
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        IsLoadingServerStatuses = false;
                    });
                }
            });
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to initialize Syncthing Events Listener: {ex.Message}");
        }
    }

    /// <summary>
    /// Update server state from StateChanged event
    /// </summary>
    private void UpdateServerStateFromEvent(StateChangedEventData data)
    {
        // Find server that contains this folder ID
        var server = ServerList.FirstOrDefault(s => s.SyncthingFolderIds.Contains(data.Folder));
        if (server == null)
            return;

        server.UpdateFolderState(data.Folder, data.To);
        server.SyncthingStatus = server.DescribeSyncState();
    }

    /// <summary>
    /// Update server completion from FolderCompletion event
    /// </summary>
    private void UpdateServerCompletionFromEvent(FolderCompletionEventData data)
    {
        // Find server that contains this folder ID and has matching device ID
        var server = ServerList.FirstOrDefault(s =>
            s.SyncthingFolderIds.Contains(data.Folder) &&
            s.SyncthingDeviceId == data.Device);

        if (server == null)
            return;

        server.UpdateFolderCompletion(
            data.Folder,
            data.Completion,
            data.NeedBytes,
            data.NeedItems,
            server.GetFolderSyncStates().TryGetValue(data.Folder, out var known) ? known.RemoteState : "valid");

        server.SyncthingStatus = server.DescribeSyncState();

        // Notify UI about changes to formatted property
        server.OnPropertyChanged(nameof(ServerInfo.SyncthingRemainingFormatted));
    }

    /// <summary>
    /// Update last synced file from ItemFinished event
    /// </summary>
    private void UpdateServerLastSyncedFile(ItemFinishedEventData data)
    {
        // Find server that contains this folder ID
        var server = ServerList.FirstOrDefault(s => s.SyncthingFolderIds.Contains(data.Folder));
        if (server == null)
            return;

        // Only show successful syncs (no error)
        if (string.IsNullOrEmpty(data.Error))
        {
            // Extract filename from path
            var fileName = System.IO.Path.GetFileName(data.Item);

            server.UpdateFolderLastSyncedFile(data.Folder, fileName);
        }
    }

    /// <summary>
    /// Update server device connection status
    /// </summary>
    private void UpdateServerDeviceStatus(string deviceId, bool connected)
    {
        var server = ServerList.FirstOrDefault(s => s.SyncthingDeviceId == deviceId);
        if (server == null)
            return;

        if (!connected)
        {
            server.SyncthingStatus = "❌ Offline";
            server.SyncthingCurrentState = "offline";
            // Clear stale folder sync states to prevent data accumulation
            server.ClearAllFolderSyncStates();
        }
        else
        {
            // Device reconnected, refresh status
            _ = Task.Run(async () =>
            {
                await _statusService.RefreshServerStatusOnUIThreadAsync(server, CancellationToken.None);
            });
        }
    }

    #endregion

    [ObservableProperty]
    private string _totalDurationText = string.Empty;

    [ObservableProperty]
    private IEnumerable<ISeries> _durationsSeries = Array.Empty<ISeries>();

    private readonly ObservableCollection<ISeries> _pieSeriesCollection = new();
    private readonly Dictionary<string, (PieSeries<ObservableValue> Series, ObservableValue Value)> _pieSeriesMap = new(StringComparer.Ordinal);

    private readonly ObservableCollection<ISeries> _pipelineSeriesCollection = new();
    private readonly Dictionary<string, (ColumnSeries<ObservablePoint> Series, ObservableCollection<ObservablePoint> Values)> _pipelineSeriesMap = new(StringComparer.Ordinal);

    [ObservableProperty]
    private IEnumerable<ISeries> _pipelineSeries = Array.Empty<ISeries>();

    [ObservableProperty]
    private IEnumerable<Axis> _pipelineYAxes = new[] { new Axis() };

    [ObservableProperty]
    private IEnumerable<Axis> _pipelineXAxes = new[] { new Axis() };

    public record LegendItem(string Name, string Duration, Avalonia.Media.SolidColorBrush Brush);

    [ObservableProperty]
    private ObservableCollection<LegendItem> _legendItems = new();

    private static readonly HashSet<string> _excludedOperations = new(StringComparer.OrdinalIgnoreCase)
    {
        "server_status_refresh",
        "startup_operations"
    };

    private static bool IsExcludedOperation(string rawName)
    {
        var baseName = System.Text.RegularExpressions.Regex.Replace(rawName, @"\[.*?\]", "").TrimEnd('_', ' ');
        return _excludedOperations.Contains(baseName);
    }

    // Light theme: Okabe-Ito (Nature Methods 2011) + Paul Tol bright supplements
    private static readonly SKColor[] _chartPaletteLight =
    {
        new SKColor(68,  170, 153),  // teal            #44AA99
        new SKColor(86,  180, 233),  // sky blue        #56B4E9
        new SKColor(0,   158, 115),  // bluish green    #009E73
        new SKColor(0,   114, 178),  // blue            #0072B2
        new SKColor(180, 30,  60),   // crimson         #B41E3C
        new SKColor(204, 121, 167),  // reddish purple  #CC79A7
        new SKColor(85,  68,  204),  // indigo          #5544CC
        new SKColor(68,  119, 170),  // Tol blue        #4477AA
        new SKColor(238, 102, 119),  // Tol red         #EE6677
        new SKColor(34,  136, 51),   // Tol green       #228833
        new SKColor(170, 51,  119),  // Tol purple      #AA3377
        new SKColor(102, 204, 238),  // Tol cyan        #66CCEE
    };

    private static readonly SKColor[] _chartPaletteDark = _chartPaletteLight;

    private static SKColor[] GetActivePalette()
    {
        var variant = Avalonia.Application.Current?.ActualThemeVariant;
        return variant == Avalonia.Styling.ThemeVariant.Light
            ? _chartPaletteLight
            : _chartPaletteDark;
    }

    private static SolidColorPaint GetLabelPaint() =>
        Avalonia.Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light
            ? new SolidColorPaint(new SKColor(30, 30, 30))
            : new SolidColorPaint(SKColors.White);

    private readonly Dictionary<string, SKColor> _sessionColorMap = new(StringComparer.Ordinal);

    private static double ColorDistance(SKColor a, SKColor b)
    {
        double dr = a.Red - b.Red, dg = a.Green - b.Green, db = a.Blue - b.Blue;
        return dr * dr + dg * dg + db * db;
    }

    private Dictionary<string, SKColor> BuildColorMap(
        IReadOnlyList<OperationRecord> history,
        IEnumerable<string> durKeys)
    {
        var palette = GetActivePalette();

        // collect names in pipeline order (first appearance)
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var orderedNames = new List<string>();
        foreach (var op in history.Where(op => !IsExcludedOperation(op.Name)))
        {
            var n = FormatMetricName(op.Name);
            if (seen.Add(n)) { orderedNames.Add(n); }
        }
        foreach (var k in durKeys.Where(k => !IsExcludedOperation(k)))
        {
            var n = FormatMetricName(k);
            if (seen.Add(n)) { orderedNames.Add(n); }
        }

        // assign: reuse session color if known, else greedy max-distance pick
        foreach (var name in orderedNames.Where(n => !_sessionColorMap.ContainsKey(n)))
        {
            var used = _sessionColorMap.Values.ToList();
            SKColor best = palette[0];
            double bestScore = -1;
            foreach (var candidate in palette)
            {
                if (used.Contains(candidate)) { continue; }
                double score = used.Count == 0
                    ? double.MaxValue
                    : used.Min(u => ColorDistance(candidate, u));
                if (score > bestScore) { bestScore = score; best = candidate; }
            }
            _sessionColorMap[name] = best;
        }

        return orderedNames.ToDictionary(n => n, n => _sessionColorMap[n], StringComparer.Ordinal);
    }

    [RelayCommand]
    private async Task RefreshMetricsAsync()
    {
        try
        {
            var metrics = await _metricsService.GetMetricsAsync();
            var history = _metricsService.GetOperationHistory();

            // Build shared color map: greedy max-distance, pipeline order
            metrics.TryGetValue("durations", out var durObj);
            var durDict = durObj as Dictionary<string, object>;
            var colorMap = BuildColorMap(history, durDict?.Keys ?? Enumerable.Empty<string>());

            var legendData = new Dictionary<string, (double AvgMs, SKColor Color)>();

            // ── Pie chart ──────────────────────────────────────────────────
            if (!ReferenceEquals(DurationsSeries, _pieSeriesCollection))
            {
                DurationsSeries = _pieSeriesCollection;
            }

            if (metrics.TryGetValue("durations", out var durationsObj) && durationsObj is Dictionary<string, object> durations)
            {
                var activeKeys = new HashSet<string>();
                foreach (var kvp in durations.Where(kvp => !IsExcludedOperation(kvp.Key)))
                {
                    double avg = 0;
                    if (kvp.Value is OperationDurationStats stats)
                    {
                        avg = stats.Average;
                    }
                    else if (kvp.Value is JsonElement je && je.TryGetProperty("Average", out var avgProp))
                    {
                        avg = avgProp.GetDouble();
                    }
                    else if (kvp.Value is Dictionary<string, object> dict && dict.TryGetValue("Average", out var avgObj))
                    {
                        avg = Convert.ToDouble(avgObj);
                    }

                    if (avg <= 0) { continue; }

                    var newValue = Math.Round(avg / 1000.0, 2);
                    var name = FormatMetricName(kvp.Key);
                    var color = colorMap.GetValueOrDefault(name);
                    activeKeys.Add(name);
                    legendData[name] = (avg, color);

                    if (_pieSeriesMap.TryGetValue(name, out var existing))
                    {
                        existing.Value.Value = newValue;
                    }
                    else
                    {
                        var obsVal = new ObservableValue(newValue);
                        var pieSeries = new PieSeries<ObservableValue>
                        {
                            Values = new[] { obsVal },
                            Name = name,
                            Fill = new SolidColorPaint(color),
                            DataLabelsSize = 15,
                            DataLabelsPaint = GetLabelPaint(),
                            DataLabelsPosition = LiveChartsCore.Measure.PolarLabelsPosition.Middle,
                            DataLabelsFormatter = p => DurationFormatter.Format(p.Coordinate.PrimaryValue * 1000),
                            ToolTipLabelFormatter = p => $"{p.Context.Series.Name}  {DurationFormatter.Format(p.Coordinate.PrimaryValue * 1000)}"
                        };
                        _pieSeriesMap[name] = (pieSeries, obsVal);
                        _pieSeriesCollection.Add(pieSeries);
                    }
                }

                foreach (var key in _pieSeriesMap.Keys.Where(k => !activeKeys.Contains(k)).ToList())
                {
                    _pieSeriesCollection.Remove(_pieSeriesMap[key].Series);
                    _pieSeriesMap.Remove(key);
                }
            }

            // ── Pipeline chart ─────────────────────────────────────────────
            var filteredHistory = history
                .Where(op => !IsExcludedOperation(op.Name))
                .ToList();

            var totalMs = filteredHistory.Where(op => op.Success).Sum(op => op.DurationMs);
            TotalDurationText = totalMs > 0 ? $"Total: {DurationFormatter.Format(totalMs)}" : string.Empty;

            if (!ReferenceEquals(PipelineSeries, _pipelineSeriesCollection))
            {
                PipelineSeries = _pipelineSeriesCollection;
            }

            if (filteredHistory.Count > 0)
            {
                var uniqueNames = filteredHistory.Select(op => FormatMetricName(op.Name)).Distinct().ToList();
                var activeKeys = new HashSet<string>(uniqueNames);

                foreach (var opName in uniqueNames)
                {
                    var color = colorMap.GetValueOrDefault(opName);
                    var newPoints = filteredHistory
                        .Select((op, i) => FormatMetricName(op.Name) == opName && op.Success
                            ? (idx: i, dur: Math.Round(op.DurationMs, 1))
                            : ((int idx, double dur)?)null)
                        .Where(p => p.HasValue)
                        .Select(p => p!.Value)
                        .ToList();

                    if (newPoints.Count == 0) { continue; }

                    if (_pipelineSeriesMap.TryGetValue(opName, out var existing))
                    {
                        var vals = existing.Values;
                        for (int i = 0; i < Math.Min(vals.Count, newPoints.Count); i++)
                        {
                            vals[i].X = newPoints[i].idx;
                            vals[i].Y = newPoints[i].dur;
                        }
                        while (vals.Count > newPoints.Count) { vals.RemoveAt(vals.Count - 1); }
                        for (int i = vals.Count; i < newPoints.Count; i++)
                        {
                            vals.Add(new ObservablePoint(newPoints[i].idx, newPoints[i].dur));
                        }
                    }
                    else
                    {
                        var valuesCollection = new ObservableCollection<ObservablePoint>(
                            newPoints.Select(p => new ObservablePoint(p.idx, p.dur)));
                        var series = new ColumnSeries<ObservablePoint>
                        {
                            Values = valuesCollection,
                            Name = opName,
                            Fill = new SolidColorPaint(color),
                            Stroke = null,
                            MaxBarWidth = 24,
                            IgnoresBarPosition = true,
                            DataLabelsSize = 15,
                            DataLabelsPaint = GetLabelPaint(),
                            DataLabelsFormatter = p =>
                            {
                                var v = p.Coordinate.PrimaryValue;
                                return v > 0 ? DurationFormatter.Format(v) : string.Empty;
                            }
                        };
                        _pipelineSeriesMap[opName] = (series, valuesCollection);
                        _pipelineSeriesCollection.Add(series);
                    }
                }

                // Error series
                const string errorKey = "__error__";
                var newErrorPoints = filteredHistory
                    .Select((op, i) => !op.Success
                        ? (idx: i, dur: Math.Round(op.DurationMs, 1))
                        : ((int idx, double dur)?)null)
                    .Where(p => p.HasValue)
                    .Select(p => p!.Value)
                    .ToList();

                if (newErrorPoints.Count > 0)
                {
                    activeKeys.Add(errorKey);
                    if (_pipelineSeriesMap.TryGetValue(errorKey, out var existingErr))
                    {
                        var vals = existingErr.Values;
                        for (int i = 0; i < Math.Min(vals.Count, newErrorPoints.Count); i++)
                        {
                            vals[i].X = newErrorPoints[i].idx;
                            vals[i].Y = newErrorPoints[i].dur;
                        }
                        while (vals.Count > newErrorPoints.Count) { vals.RemoveAt(vals.Count - 1); }
                        for (int i = vals.Count; i < newErrorPoints.Count; i++)
                        {
                            vals.Add(new ObservablePoint(newErrorPoints[i].idx, newErrorPoints[i].dur));
                        }
                    }
                    else
                    {
                        var valuesCollection = new ObservableCollection<ObservablePoint>(
                            newErrorPoints.Select(p => new ObservablePoint(p.idx, p.dur)));
                        var series = new ColumnSeries<ObservablePoint>
                        {
                            Values = valuesCollection,
                            Name = "Error",
                            Fill = new SolidColorPaint(new SKColor(220, 80, 80, 210)),
                            Stroke = null,
                            MaxBarWidth = 24,
                            IgnoresBarPosition = true,
                            DataLabelsSize = 15,
                            DataLabelsPaint = GetLabelPaint(),
                            DataLabelsFormatter = p =>
                            {
                                var v = p.Coordinate.PrimaryValue;
                                return v > 0 ? DurationFormatter.Format(v) : string.Empty;
                            }
                        };
                        _pipelineSeriesMap[errorKey] = (series, valuesCollection);
                        _pipelineSeriesCollection.Add(series);
                    }
                }

                // Remove series no longer present
                foreach (var key in _pipelineSeriesMap.Keys.Where(k => !activeKeys.Contains(k)).ToList())
                {
                    _pipelineSeriesCollection.Remove(_pipelineSeriesMap[key].Series);
                    _pipelineSeriesMap.Remove(key);
                }
                var count = filteredHistory.Count;
                PipelineXAxes = new[]
                {
                    new Axis
                    {
                        Labeler = v =>
                        {
                            var idx = (int)Math.Round(v);
                            return (Math.Abs(v - idx) < 0.01 && idx >= 0 && idx < count)
                                ? (idx + 1).ToString()
                                : string.Empty;
                        },
                        MinStep = 1,
                        ForceStepToMin = true,
                        MinZoomDelta = 1,
                        TextSize = 14,
                        LabelsPaint = GetLabelPaint()
                    }
                };
                var maxDuration = filteredHistory.Where(op => op.Success).Select(op => op.DurationMs).DefaultIfEmpty(0).Max();
                PipelineYAxes = new[]
                {
                    new Axis
                    {
                        Labeler = v => DurationFormatter.Format(v),
                        MinLimit = 0,
                        MaxLimit = maxDuration * 1.3,
                        LabelsPaint = GetLabelPaint()
                    }
                };
            }
            else
            {
                foreach (var key in _pipelineSeriesMap.Keys.ToList())
                {
                    _pipelineSeriesCollection.Remove(_pipelineSeriesMap[key].Series);
                    _pipelineSeriesMap.Remove(key);
                }
            }

            // Update shared legend with name + duration
            var legendNames = legendData.Keys.ToHashSet();
            foreach (var item in LegendItems.Where(i => !legendNames.Contains(i.Name)).ToList())
            {
                LegendItems.Remove(item);
            }
            foreach (var kvp in legendData)
            {
                var existing = LegendItems.FirstOrDefault(i => i.Name == kvp.Key);
                var dur = DurationFormatter.Format(kvp.Value.AvgMs);
                var c = kvp.Value.Color;
                var brush = new Avalonia.Media.SolidColorBrush(
                    Avalonia.Media.Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue));
                if (existing == null)
                {
                    LegendItems.Add(new LegendItem(kvp.Key, dur, brush));
                }
                else if (existing.Duration != dur)
                {
                    var idx = LegendItems.IndexOf(existing);
                    LegendItems[idx] = new LegendItem(kvp.Key, dur, brush);
                }
            }
        }
        catch (Exception ex)
        {
            _output.WriteLine($"[ERROR] Failed to refresh metrics: {ex.Message}");
        }
    }

    private static readonly Dictionary<string, string> _displayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["schema_regeneration"]      = "Regeneration",
        ["schema_rebuild_workspace"] = "Rebuild Workspace",
        ["schema_compile_all"]       = "Compile All",
        ["schema_compile_extra"]     = "Extra Compile",
        ["schema_compile_fast"]      = "Fast Compile",
        ["schema_compile"]           = "Compile",
        ["creatio_to_fs"]            = "Creatio to FS",
        ["fs_to_creatio"]            = "FS to Creatio",
        ["clean_validate"]           = "Clean & Validate",
    };

    private static string FormatMetricName(string name)
    {
        var cleaned = System.Text.RegularExpressions.Regex.Replace(name, @"\[.*?\]", "").TrimEnd('_', ' ');
        if (cleaned.EndsWith("_success", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^"_success".Length];
        }
        cleaned = cleaned.TrimEnd('_');
        if (_displayNames.TryGetValue(cleaned, out var display))
        {
            return display;
        }
        return string.Join(" ", cleaned.Split('_')
            .Select(w => string.Equals(w, "iis", StringComparison.OrdinalIgnoreCase)
                ? "IIS"
                : (w.Length > 0 ? char.ToUpper(w[0]) + w[1..] : w)));
    }
}
