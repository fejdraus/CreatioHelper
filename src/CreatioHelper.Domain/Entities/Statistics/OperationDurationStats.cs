namespace CreatioHelper.Domain.Entities.Statistics;

public sealed record OperationDurationStats(
    int Count,
    double Average,
    double Min,
    double Max,
    double P95,
    double P99);
