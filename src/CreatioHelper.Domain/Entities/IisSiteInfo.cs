using System.Text.Json.Serialization;

namespace CreatioHelper.Domain.Entities;

public class IisSiteInfo
{
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("state")]
    public string State { get; set; } = "";

    [JsonPropertyName("Port")]
    public string Port { get; set; } = "";

    public string HostName { get; set; } = "";

    public string IpAddress { get; set; } = "";

    public string Protocol { get; set; } = "http";

    public string Path { get; set; } = "";

    public string PoolName { get; set; } = "";

    public Version Version { get; set; } = new();

    public string ParentPoolName { get; set; } = "";

    public bool IsVirtualApp => Name.Contains('/');

    public string SiteName => IsVirtualApp ? Name.Split('/')[0] : Name;

    public bool SharesParentPool => IsVirtualApp
        && !string.IsNullOrWhiteSpace(PoolName)
        && string.Equals(PoolName, ParentPoolName, StringComparison.OrdinalIgnoreCase);

    public string OwnPoolName => SharesParentPool ? string.Empty : PoolName;

    public string ShortName => IsVirtualApp ? Name.Split('/').Last() : Name;

    public string PathSuffix => IsVirtualApp ? $" ({Name})" : string.Empty;

    public override string ToString() => Name.Contains('/') ? $"{ShortName} ({Name})" : Name;
}