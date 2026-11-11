namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupProductInfo(
    string Product,
    string ConfigurationVersion,
    string PrimaryCulture);
