using CreatioHelper.Domain.Entities;

namespace CreatioHelper.Application.Interfaces;

public interface IIisConfigurationReader
{
    bool IsAvailable();

    Task<IReadOnlyList<IisSite>> ReadSitesAsync(CancellationToken cancellationToken = default);

    Task<string> ReadSiteStateAsync(string siteName, CancellationToken cancellationToken = default);

    Task<string> ReadAppPoolStateAsync(string poolName, CancellationToken cancellationToken = default);
}
