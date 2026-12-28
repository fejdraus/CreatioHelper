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
        var (repository, connectionString) = Resolve(sitePath);
        if (repository is null)
        {
            return CreatioProductInfo.Unknown;
        }

        return await repository.ReadAsync(connectionString, cancellationToken);
    }

    public async Task<string?> ReadCustomerIdForSiteAsync(string sitePath, CancellationToken cancellationToken = default)
    {
        var (repository, connectionString) = Resolve(sitePath);
        if (repository is null)
        {
            return null;
        }

        return await repository.ReadCustomerIdAsync(connectionString, cancellationToken);
    }

    public async Task WriteCustomerIdForSiteAsync(string sitePath, string customerId, CancellationToken cancellationToken = default)
    {
        var (repository, connectionString) = Resolve(sitePath);
        if (repository is null)
        {
            throw new InvalidOperationException("The site database could not be resolved.");
        }

        await repository.WriteCustomerIdAsync(connectionString, customerId, cancellationToken);
    }

    private (ICreatioProductRepository? Repository, string ConnectionString) Resolve(string sitePath)
    {
        if (string.IsNullOrWhiteSpace(sitePath) || !File.Exists(Path.Combine(sitePath, "ConnectionStrings.config")))
        {
            return (null, "");
        }

        var data = _connectionStrings.Read(sitePath);
        var repository = _repositories.FirstOrDefault(r => string.Equals(r.DbType, data.DbType, StringComparison.OrdinalIgnoreCase));
        if (repository is null)
        {
            return (null, "");
        }

        if (!data.RawEntries.TryGetValue("db", out var connectionString) || string.IsNullOrWhiteSpace(connectionString))
        {
            return (null, "");
        }

        return (repository, connectionString);
    }
}
