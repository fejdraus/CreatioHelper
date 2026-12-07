namespace CreatioHelper.Domain.Entities.Statistics;

using CreatioHelper.Domain.Entities;

public sealed record StatisticsExport(
    DateTime ExportedAt,
    DateTime? Since,
    SystemStatistics SystemStatistics,
    PerformanceStatistics PerformanceStatistics,
    Dictionary<string, DeviceStatistics> DeviceStatistics,
    Dictionary<string, FolderStatistics> FolderStatistics,
    UploadStatistics UploadStatistics);
