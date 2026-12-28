using CreatioHelper.Infrastructure.Services.Database.Products;
using Microsoft.Data.SqlClient;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CustomerIdSettingTests : IAsyncLifetime
{
    private const string AllUsers = "A29A3BA5-4B0D-DE11-9A51-005056C00008";
    private readonly MsSqlCreatioProductRepository _repository = new();
    private string _connectionString = "";
    private bool _ownsTables;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_ownsTables)
        {
            await SqlAsync("DROP TABLE SysSettingsValue; DROP TABLE SysSettings;");
        }
    }

    [SkippableFact]
    public async Task ReadsTheAllUsersValue()
    {
        await CreateSettingsAsync("CUST-42");

        Assert.Equal("CUST-42", await _repository.ReadCustomerIdAsync(_connectionString));
    }

    [SkippableFact]
    public async Task MissingSettingReadsAsNull()
    {
        await CreateSettingsAsync(null);

        Assert.Null(await _repository.ReadCustomerIdAsync(_connectionString));
    }

    [SkippableFact]
    public async Task WriteChangesOnlyTheAllUsersValue()
    {
        await CreateSettingsAsync("CUST-42");

        await _repository.WriteCustomerIdAsync(_connectionString, "CUST-77");

        Assert.Equal("CUST-77", await _repository.ReadCustomerIdAsync(_connectionString));
        Assert.Equal("OTHER", await ScalarAsync("SELECT TextValue FROM SysSettingsValue WHERE SysAdminUnitId <> '" + AllUsers + "'"));
    }

    private async Task CreateSettingsAsync(string? customerId)
    {
        string? value = Environment.GetEnvironmentVariable("CH_CLEANUP_TEST_CONNECTION");
        Skip.If(string.IsNullOrWhiteSpace(value), "CH_CLEANUP_TEST_CONNECTION is unset.");
        var builder = new SqlConnectionStringBuilder(value);
        string host = builder.DataSource.Split('\\', ',')[0];
        Assert.Contains(host, new[] { ".", "localhost", "127.0.0.1", "(local)" });
        Assert.DoesNotContain(builder.InitialCatalog.ToLowerInvariant(), new[] { "", "master", "model", "msdb", "tempdb" });
        _connectionString = value!;

        Assert.Null(await ScalarAsync("SELECT OBJECT_ID('SysSettings')"));
        _ownsTables = true;
        await SqlAsync("""
            CREATE TABLE SysSettings (Id uniqueidentifier NOT NULL PRIMARY KEY, Code nvarchar(50) NOT NULL);
            CREATE TABLE SysSettingsValue (Id uniqueidentifier NOT NULL PRIMARY KEY, SysSettingsId uniqueidentifier NOT NULL, SysAdminUnitId uniqueidentifier NOT NULL, TextValue nvarchar(500) NULL);
            DECLARE @other uniqueidentifier = NEWID(), @customer uniqueidentifier = NEWID();
            INSERT INTO SysSettings VALUES (@other, 'OtherSetting'), (@customer, 'CustomerId');
            INSERT INTO SysSettingsValue VALUES (NEWID(), @other, 'A29A3BA5-4B0D-DE11-9A51-005056C00008', 'NOT-THIS');
            INSERT INTO SysSettingsValue VALUES (NEWID(), @customer, NEWID(), 'OTHER');
            """);
        if (customerId is not null)
        {
            await SqlAsync($"INSERT INTO SysSettingsValue SELECT NEWID(), Id, '{AllUsers}', '{customerId}' FROM SysSettings WHERE Code = 'CustomerId';");
        }
    }

    private async Task SqlAsync(string sql)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }
}
