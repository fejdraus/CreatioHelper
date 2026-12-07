using System.Collections.ObjectModel;
using System.Reflection;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Enums;
using Xunit;

namespace CreatioHelper.Tests;

public class AppSettingsMappingTests
{
    private static string Marker(string field) => field + "-value";

    private static DtoAppSettings FullyPopulatedDto()
    {
        var dto = new DtoAppSettings
        {
            SitePath = @"R:\Web\AstanaMotors",
            ServiceName = "CreatioService",
            SelectedIisSiteName = "AstanaMotors",
            SelectedIisSitePath = @"R:\Web\AstanaMotors",
            PackagesPath = @"C:\Install",
            PackagesToDeleteBefore = "Old.Package",
            PackagesToDeleteAfter = "Temp.Package",
            IsIisMode = true,
            IsServerPanelVisible = true,
            RollingRestartBatchSize = 3,
            OrphanProbeLanes = 7,
            SuspendUpdateTriggersOnRepoint = true,
            RestoreDisabledIndexes = true,
            RebuildEmptyFilteredIndexes = true,
            EnableFileCopySynchronization = false,
            UseSyncthingForSync = true,
            SyncthingApiUrl = "http://127.0.0.1:8384",
            SyncthingApiKey = Marker("api-key"),
            PrevalidateBeforeInstall = true,
            ResetUnlockedPackageFlags = true,
            SkipRedisClear = true,
            SkipServerRestart = true,
            UpdateCheckEnabled = false,
            UpdateChannel = UpdateChannel.Beta
        };

        dto.ServerList = new ObservableCollection<DtoServerInfo>
        {
            new()
            {
                Name = "junior",
                NetworkPath = @"\\junior\Web",
                PoolName = "AstanaMotors",
                SiteName = "AstanaMotors",
                SyncthingFolderIds = new List<string> { "folder-a", "folder-b" },
                SshHost = "192.168.0.43",
                SshPort = 2222,
                SshUser = "croot",
                SshPassword = Marker("ssh"),
                SshKeyPath = @"C:\keys\id_rsa",
                FileCopyFolderPaths = new List<string> { @"R:\Web" },
                FileCopyExcludePatterns = new List<string> { "*.log", "*.tmp" },
                SshSudoEnabled = true,
                SshSudoOwner = "www-data",
                SshSudoPassword = Marker("sudo"),
                SyncthingDeviceId = "AAAA-BBBB"
            }
        };

        return dto;
    }

    private static void AssertSameValues(object expected, object actual)
    {
        foreach (var property in expected.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.Name == "ServerList" || property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            Assert.Equal(property.GetValue(expected), property.GetValue(actual));
        }
    }

    [Fact]
    public void EverySettableSettingIsCarriedBothWays()
    {
        var dto = FullyPopulatedDto();

        var restored = dto.ToSettings().ToDto();

        AssertSameValues(dto, restored);
        var server = Assert.Single(restored.ServerList);
        AssertSameValues(dto.ServerList[0], server);
    }

    [Fact]
    public void ServerListIsCopiedNotShared()
    {
        var dto = FullyPopulatedDto();

        var settings = dto.ToSettings();
        settings.ServerList[0].SyncthingFolderIds.Add("folder-c");

        Assert.Equal(2, dto.ServerList[0].SyncthingFolderIds.Count);
    }
}
