using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using Npgsql;

namespace CreatioHelper.Infrastructure.Services.Database.Products;

public sealed class PostgreSqlCreatioProductRepository : ICreatioProductRepository
{
    private const string AllUsers = "A29A3BA5-4B0D-DE11-9A51-005056C00008";

    private const string VersionSql = @"
SELECT v.""TextValue""
FROM ""SysSettingsValue"" v
JOIN ""SysSettings"" s ON s.""Id"" = v.""SysSettingsId""
WHERE s.""Code"" = 'ConfigurationVersion' AND v.""SysAdminUnitId"" = @allUsers
LIMIT 1";

    private const string CultureSql = @"
SELECT c.""Name""
FROM ""SysSettingsValue"" v
JOIN ""SysSettings"" s ON s.""Id"" = v.""SysSettingsId""
JOIN ""SysCulture"" c ON c.""Id"" = v.""GuidValue""
WHERE s.""Code"" = 'PrimaryCulture' AND v.""SysAdminUnitId"" = @allUsers
LIMIT 1";

    private const string ProductSql = @"
SELECT CASE
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'MarketingSoftkey%')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'BankOnboardingSoftkey%')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'BankSalesSoftkey%')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'Lending%')
        THEN 'Bank Sales & Bank Customer Journey & Lending & Marketing'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'BankOnboardingSoftkey%')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'BankSalesSoftkey%')
        THEN 'Bank Sales & Bank Customer Journey'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'MarketingSoftkey%')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'SalesEnterprise')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'ServiceEnterpriseSoftkey')
        THEN 'Sales Enterprise & Marketing & Service Enterprise'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'MarketingSoftkey%')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'SalesEnterprise')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'CustomerCenterSoftkey')
        THEN 'Sales Enterprise & Marketing & Customer Center'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'MarketingSoftkey%')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'SalesCommerce')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'CustomerCenterSoftkey')
        THEN 'Sales Commerce & Marketing & Customer Center'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'MarketingSoftkey%')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'SalesTeam')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'CustomerCenterSoftkey')
        THEN 'Sales Team & Marketing & Customer Center'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'MarketingSoftkey%')
        AND EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'SalesTeam')
        THEN 'Sales Team & Marketing'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'SalesTeam') THEN 'Sales Team'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'SalesCommerce') THEN 'Sales Commerce'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'SalesEnterprise') THEN 'Sales Enterprise'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'MarketingSoftkey%') THEN 'Marketing'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'CustomerCenterSoftkey') THEN 'Customer Center'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" = 'ServiceEnterpriseSoftkey') THEN 'Service Enterprise'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'Studio%') THEN 'Studio'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'Lending%') THEN 'Lending'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'BankSalesSoftkey%') THEN 'Bank Sales'
    WHEN EXISTS(SELECT 1 FROM ""SysPackage"" WHERE ""Name"" LIKE 'BankOnboardingSoftkey%') THEN 'Bank Customer Journey'
    ELSE '?' END";

    public string DbType => "PostgreSQL";

    public async Task<CreatioProductInfo> ReadAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        var version = string.Empty;
        var culture = string.Empty;
        var product = string.Empty;

        if (await TableExistsAsync(connection, "SysSettingsValue", cancellationToken)
            && await TableExistsAsync(connection, "SysSettings", cancellationToken))
        {
            version = await ReadTextAsync(connection, VersionSql, cancellationToken);

            if (await TableExistsAsync(connection, "SysCulture", cancellationToken))
            {
                culture = await ReadTextAsync(connection, CultureSql, cancellationToken);
            }
        }

        if (await TableExistsAsync(connection, "SysPackage", cancellationToken))
        {
            product = await ReadTextAsync(connection, ProductSql, cancellationToken);
        }

        if (version.Length == 0 && culture.Length == 0 && product.Length == 0)
        {
            return CreatioProductInfo.Unknown;
        }

        return new CreatioProductInfo(product, version, culture);
    }

    public async Task<string?> ReadCustomerIdAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(@"
SELECT COALESCE(v.""TextValue"", '')
FROM ""SysSettingsValue"" v
JOIN ""SysSettings"" s ON s.""Id"" = v.""SysSettingsId""
WHERE s.""Code"" = 'CustomerId' AND v.""SysAdminUnitId"" = @allUsers
LIMIT 1", connection);
        command.Parameters.AddWithValue("@allUsers", Guid.Parse(AllUsers));
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task WriteCustomerIdAsync(string connectionString, string customerId, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(@"
UPDATE ""SysSettingsValue"" v SET ""TextValue"" = @customerId
FROM ""SysSettings"" s
WHERE s.""Id"" = v.""SysSettingsId"" AND s.""Code"" = 'CustomerId' AND v.""SysAdminUnitId"" = @allUsers", connection);
        command.Parameters.AddWithValue("@allUsers", Guid.Parse(AllUsers));
        command.Parameters.AddWithValue("@customerId", customerId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            throw new InvalidOperationException("The CustomerId system setting was not found.");
        }
    }

    private static async Task<bool> TableExistsAsync(NpgsqlConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass(@name) IS NOT NULL", connection);
        command.Parameters.AddWithValue("@name", "\"" + table + "\"");
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is bool exists && exists;
    }

    private static async Task<string> ReadTextAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        if (sql.Contains("@allUsers", StringComparison.Ordinal))
        {
            command.Parameters.AddWithValue("@allUsers", Guid.Parse(AllUsers));
        }

        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is string text ? text : string.Empty;
    }
}
