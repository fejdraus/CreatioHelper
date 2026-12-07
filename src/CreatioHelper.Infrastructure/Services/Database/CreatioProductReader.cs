using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;

namespace CreatioHelper.Infrastructure.Services.Database;

public sealed class CreatioProductReader : ICreatioProductReader
{
    private readonly IConnectionStringsEditor _connectionStrings;
    private readonly IReadOnlyList<ICreatioProductRepository> _repositories;

    public CreatioProductReader(
        IConnectionStringsEditor connectionStrings,
        IEnumerable<ICreatioProductRepository> repositories)
    {
        _connectionStrings = connectionStrings;
        _repositories = repositories.ToList();
    }

    public async Task<CreatioProductInfo> ReadForSiteAsync(string sitePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sitePath) || !File.Exists(Path.Combine(sitePath, "ConnectionStrings.config")))
        {
            return CreatioProductInfo.Unknown;
        }

        var data = _connectionStrings.Read(sitePath);
        var repository = _repositories.FirstOrDefault(r => string.Equals(r.DbType, data.DbType, StringComparison.OrdinalIgnoreCase));
        if (repository is null)
        {
            return CreatioProductInfo.Unknown;
        }

        if (!data.RawEntries.TryGetValue("db", out var connectionString) || string.IsNullOrWhiteSpace(connectionString))
        {
            return CreatioProductInfo.Unknown;
        }

        return await repository.ReadAsync(connectionString, cancellationToken);
    }
}
