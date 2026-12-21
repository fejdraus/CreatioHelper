using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;

public static class MsSqlCleanup
{
    public static ICleanupExecutor Executor(IAppSettingsManager? appSettings = null)
    {
        return new CleanupExecutor(
            appSettings,
            new MsSqlCleanupJournalRepository(),
            new MsSqlCleanupSchemaRepository(),
            new MsSqlCleanupSessionFactory(),
            new MsSqlCleanupWorkingSetRepository(),
            new MsSqlCleanupDataRepository(),
            new MsSqlCleanupDbErrors(),
            new MsSqlCleanupMaintenanceRepository());
    }
}
