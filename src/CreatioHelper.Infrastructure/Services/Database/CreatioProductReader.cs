using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;

namespace CreatioHelper.Infrastructure.Services.Database;

public sealed class CreatioProductReader : ICreatioProductReader
{
    private const string SqlServerDbType = "MS SQL Server";

    private readonly IConnectionStringsEditor _connectionStrings;
    private readonly ICleanupSessionFactory _sessions;
    private readonly ICleanupSchemaRepository _schema;

    public CreatioProductReader(
        IConnectionStringsEditor connectionStrings,
        ICleanupSessionFactory sessions,
        ICleanupSchemaRepository schema)
    {
        _connectionStrings = connectionStrings;
        _sessions = sessions;
        _schema = schema;
    }

    public async Task<CreatioProductInfo> ReadForSiteAsync(string sitePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sitePath) || !File.Exists(Path.Combine(sitePath, "ConnectionStrings.config")))
        {
            return CreatioProductInfo.Unknown;
        }

        var data = _connectionStrings.Read(sitePath);
        if (data.DbType != SqlServerDbType)
        {
            return CreatioProductInfo.Unknown;
        }

        if (!data.RawEntries.TryGetValue("db", out var connectionString) || string.IsNullOrWhiteSpace(connectionString))
        {
            return CreatioProductInfo.Unknown;
        }

        await using var session = await _sessions.OpenAsync(connectionString, cancellationToken);
        return await _schema.ReadProductAsync(session, cancellationToken);
    }
}
