namespace CreatioHelper.Domain.Entities;

public sealed record CreatioProductInfo(
    string Product,
    string ConfigurationVersion,
    string PrimaryCulture)
{
    public static CreatioProductInfo Unknown { get; } = new(string.Empty, string.Empty, string.Empty);
}
