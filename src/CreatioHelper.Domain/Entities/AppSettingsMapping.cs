using System.Collections.ObjectModel;

namespace CreatioHelper.Domain.Entities;

public static class AppSettingsMapping
{
    public static AppSettings ToSettings(this DtoAppSettings dto)
    {
        var settings = new AppSettings
        {
            SitePath = dto.SitePath,
            ServiceName = dto.ServiceName,
            SelectedIisSiteName = dto.SelectedIisSiteName,
            SelectedIisSitePath = dto.SelectedIisSitePath,
            PackagesPath = dto.PackagesPath,
            PackagesToDeleteBefore = dto.PackagesToDeleteBefore,
            PackagesToDeleteAfter = dto.PackagesToDeleteAfter,
            IsIisMode = dto.IsIisMode,
            IsServerPanelVisible = dto.IsServerPanelVisible,
            RollingRestartBatchSize = dto.RollingRestartBatchSize,
            OrphanProbeLanes = dto.OrphanProbeLanes,
            SuspendUpdateTriggersOnRepoint = dto.SuspendUpdateTriggersOnRepoint,
            RestoreDisabledIndexes = dto.RestoreDisabledIndexes,
            RebuildEmptyFilteredIndexes = dto.RebuildEmptyFilteredIndexes,
            EnableFileCopySynchronization = dto.EnableFileCopySynchronization,
            UseSyncthingForSync = dto.UseSyncthingForSync,
            SyncthingApiUrl = dto.SyncthingApiUrl,
            SyncthingApiKey = dto.SyncthingApiKey,
            PrevalidateBeforeInstall = dto.PrevalidateBeforeInstall,
            ResetUnlockedPackageFlags = dto.ResetUnlockedPackageFlags,
            SkipRedisClear = dto.SkipRedisClear,
            SkipServerRestart = dto.SkipServerRestart,
            UpdateCheckEnabled = dto.UpdateCheckEnabled,
            UpdateChannel = dto.UpdateChannel
        };

        settings.ServerList = new ObservableCollection<ServerInfo>(dto.ServerList.Select(ToServer));
        return settings;
    }

    public static DtoAppSettings ToDto(this AppSettings settings)
    {
        var dto = new DtoAppSettings
        {
            SitePath = settings.SitePath,
            ServiceName = settings.ServiceName,
            SelectedIisSiteName = settings.SelectedIisSiteName,
            SelectedIisSitePath = settings.SelectedIisSitePath,
            PackagesPath = settings.PackagesPath,
            PackagesToDeleteBefore = settings.PackagesToDeleteBefore,
            PackagesToDeleteAfter = settings.PackagesToDeleteAfter,
            IsIisMode = settings.IsIisMode,
            IsServerPanelVisible = settings.IsServerPanelVisible,
            RollingRestartBatchSize = settings.RollingRestartBatchSize,
            OrphanProbeLanes = settings.OrphanProbeLanes,
            SuspendUpdateTriggersOnRepoint = settings.SuspendUpdateTriggersOnRepoint,
            RestoreDisabledIndexes = settings.RestoreDisabledIndexes,
            RebuildEmptyFilteredIndexes = settings.RebuildEmptyFilteredIndexes,
            EnableFileCopySynchronization = settings.EnableFileCopySynchronization,
            UseSyncthingForSync = settings.UseSyncthingForSync,
            SyncthingApiUrl = settings.SyncthingApiUrl,
            SyncthingApiKey = settings.SyncthingApiKey,
            PrevalidateBeforeInstall = settings.PrevalidateBeforeInstall,
            ResetUnlockedPackageFlags = settings.ResetUnlockedPackageFlags,
            SkipRedisClear = settings.SkipRedisClear,
            SkipServerRestart = settings.SkipServerRestart,
            UpdateCheckEnabled = settings.UpdateCheckEnabled,
            UpdateChannel = settings.UpdateChannel
        };

        dto.ServerList = new ObservableCollection<DtoServerInfo>(settings.ServerList.Select(ToDtoServer));
        return dto;
    }

    private static ServerInfo ToServer(DtoServerInfo source)
    {
        var server = new ServerInfo();
        CopyServerFields(source, server);
        return server;
    }

    private static DtoServerInfo ToDtoServer(DtoServerInfo source)
    {
        var dto = new DtoServerInfo();
        CopyServerFields(source, dto);
        return dto;
    }

    private static void CopyServerFields(DtoServerInfo source, DtoServerInfo target)
    {
        target.Name = source.Name;
        target.NetworkPath = source.NetworkPath;
        target.PoolName = source.PoolName;
        target.SiteName = source.SiteName;
        target.SyncthingFolderIds = new List<string>(source.SyncthingFolderIds);
        target.SshHost = source.SshHost;
        target.SshPort = source.SshPort;
        target.SshUser = source.SshUser;
        target.SshPassword = source.SshPassword;
        target.SshKeyPath = source.SshKeyPath;
        target.FileCopyFolderPaths = new List<string>(source.FileCopyFolderPaths);
        target.FileCopyExcludePatterns = new List<string>(source.FileCopyExcludePatterns);
        target.SshSudoEnabled = source.SshSudoEnabled;
        target.SshSudoOwner = source.SshSudoOwner;
        target.SshSudoPassword = source.SshSudoPassword;
        target.SyncthingDeviceId = source.SyncthingDeviceId;
    }
}
