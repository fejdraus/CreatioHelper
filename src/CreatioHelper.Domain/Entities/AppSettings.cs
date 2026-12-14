using System.Collections.ObjectModel;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities;

public class AppSettings
{
    public string? SitePath { get; set; }

    public string? ServiceName { get; set; }

    public string? SelectedIisSiteName { get; set; }

    public string? SelectedIisSitePath { get; set; }

    public string? PackagesPath { get; set; }

    public string? PackagesToDeleteBefore { get; set; }

    public string? PackagesToDeleteAfter { get; set; }


    public ObservableCollection<ServerInfo> ServerList { get; set; } = new();

    public bool IsIisMode { get; set; }

    public bool IsServerPanelVisible { get; set; }

    private int _rollingRestartBatchSize = 2;

    public int RollingRestartBatchSize
    {
        get => _rollingRestartBatchSize;
        set => _rollingRestartBatchSize = value < 1 ? 1 : value;
    }

    public bool CleanupEmptyWholeTables { get; set; }

    private int _cleanupBatchSize = 100000;

    public int CleanupBatchSize
    {
        get => _cleanupBatchSize;
        set => _cleanupBatchSize = value < 100 ? 100 : value > 1000000 ? 1000000 : value;
    }

    private int _orphanProbeLanes = 4;

    public int OrphanProbeLanes
    {
        get => _orphanProbeLanes;
        set => _orphanProbeLanes = value < 1 ? 1 : value > 16 ? 16 : value;
    }

    public bool SuspendUpdateTriggersOnRepoint { get; set; } = true;

    public bool RestoreDisabledIndexes { get; set; } = true;

    public bool RebuildEmptyFilteredIndexes { get; set; } = true;

    public bool EnableFileCopySynchronization { get; set; } = true;

    /// <summary>
    /// Use external Syncthing application for synchronization instead of built-in sync
    /// </summary>
    public bool UseSyncthingForSync { get; set; } = false;

    /// <summary>
    /// Syncthing REST API URL (e.g., http://localhost:8384)
    /// User must configure this explicitly
    /// </summary>
    public string? SyncthingApiUrl { get; set; }

    /// <summary>
    /// Syncthing REST API key (X-API-Key header)
    /// Found in Syncthing config.xml or GUI -> Actions -> Settings -> API Key
    /// </summary>
    public string? SyncthingApiKey { get; set; }

    public bool PrevalidateBeforeInstall { get; set; }

    public bool ResetUnlockedPackageFlags { get; set; }

    public bool SkipRedisClear { get; set; }

    public bool SkipServerRestart { get; set; }

    public bool UpdateCheckEnabled { get; set; } = true;

    public UpdateChannel UpdateChannel { get; set; } = UpdateChannel.Stable;

}
