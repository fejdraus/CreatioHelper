namespace CreatioHelper.Domain.Entities;

public sealed record IisVirtualDirectory(string Path, string PhysicalPath);

public sealed record IisApplication(
    string Path,
    string PhysicalPath,
    string PoolName,
    IReadOnlyList<IisVirtualDirectory> VirtualDirectories);

public sealed record IisSite(
    long Id,
    string Name,
    string State,
    string Protocol,
    string IpAddress,
    string Port,
    string HostName,
    IReadOnlyList<IisApplication> Applications)
{
    public IisApplication? Root => Applications.FirstOrDefault(a => a.Path == "/");

    public IisApplication? Find(string path) =>
        Applications.FirstOrDefault(a => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase));
}
