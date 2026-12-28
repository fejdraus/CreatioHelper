using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Products;

public sealed class MsSqlCreatioProductRepository : ICreatioProductRepository
{
    public string DbType => "MS SQL Server";
    private const string ProductSql = @"
DECLARE @allUsers uniqueidentifier = 'A29A3BA5-4B0D-DE11-9A51-005056C00008';
DECLARE @version nvarchar(250) = NULL, @culture nvarchar(250) = NULL, @product nvarchar(250) = NULL;
IF OBJECT_ID('SysSettingsValue') IS NOT NULL AND OBJECT_ID('SysSettings') IS NOT NULL
BEGIN
    SELECT @version = v.TextValue
    FROM SysSettingsValue v
    JOIN SysSettings s ON s.Id = v.SysSettingsId
    WHERE s.Code = 'ConfigurationVersion' AND v.SysAdminUnitId = @allUsers;

    IF OBJECT_ID('SysCulture') IS NOT NULL
    BEGIN
        SELECT @culture = c.Name
        FROM SysSettingsValue v
        JOIN SysSettings s ON s.Id = v.SysSettingsId
        JOIN SysCulture c ON c.Id = v.GuidValue
        WHERE s.Code = 'PrimaryCulture' AND v.SysAdminUnitId = @allUsers;
    END
END
IF OBJECT_ID('SysPackage') IS NOT NULL
BEGIN
    SELECT @product = CASE
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankOnboardingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankSalesSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'Lending%')
            THEN 'Bank Sales & Bank Customer Journey & Lending & Marketing'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankOnboardingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankSalesSoftkey%')
            THEN 'Bank Sales & Bank Customer Journey'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesEnterprise')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'ServiceEnterpriseSoftkey')
            THEN 'Sales Enterprise & Marketing & Service Enterprise'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesEnterprise')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'CustomerCenterSoftkey')
            THEN 'Sales Enterprise & Marketing & Customer Center'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesCommerce')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'CustomerCenterSoftkey')
            THEN 'Sales Commerce & Marketing & Customer Center'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesTeam')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'CustomerCenterSoftkey')
            THEN 'Sales Team & Marketing & Customer Center'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesTeam')
            THEN 'Sales Team & Marketing'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesTeam') THEN 'Sales Team'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesCommerce') THEN 'Sales Commerce'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesEnterprise') THEN 'Sales Enterprise'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%') THEN 'Marketing'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'CustomerCenterSoftkey') THEN 'Customer Center'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'ServiceEnterpriseSoftkey') THEN 'Service Enterprise'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'Studio%') THEN 'Studio'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'Lending%') THEN 'Lending'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankSalesSoftkey%') THEN 'Bank Sales'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankOnboardingSoftkey%') THEN 'Bank Customer Journey'
        ELSE '?' END;
END
SELECT @product, @version, @culture;";
    public async Task<CreatioProductInfo> ReadAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(MsSqlConnectionStrings.Normalize(connectionString));
        await connection.OpenAsync(cancellationToken);

        await using var command = new SqlCommand(ProductSql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return CreatioProductInfo.Unknown;
        }

        return new CreatioProductInfo(
            reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
            reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
            reader.IsDBNull(2) ? string.Empty : reader.GetString(2));
    }

    public async Task<string?> ReadCustomerIdAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(MsSqlConnectionStrings.Normalize(connectionString));
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(@"
SELECT TOP (1) ISNULL(v.TextValue, N'')
FROM SysSettingsValue v
JOIN SysSettings s ON s.Id = v.SysSettingsId
WHERE s.Code = 'CustomerId' AND v.SysAdminUnitId = 'A29A3BA5-4B0D-DE11-9A51-005056C00008'", connection);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task WriteCustomerIdAsync(string connectionString, string customerId, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(MsSqlConnectionStrings.Normalize(connectionString));
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(@"
UPDATE v SET TextValue = @customerId
FROM SysSettingsValue v
JOIN SysSettings s ON s.Id = v.SysSettingsId
WHERE s.Code = 'CustomerId' AND v.SysAdminUnitId = 'A29A3BA5-4B0D-DE11-9A51-005056C00008'", connection);
        command.Parameters.AddWithValue("@customerId", customerId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            throw new InvalidOperationException("The CustomerId system setting was not found.");
        }
    }
}