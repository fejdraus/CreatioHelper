using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Infrastructure.Services.Database;
using CreatioHelper.Infrastructure.Services.Database.Products;

using Xunit;

namespace CreatioHelper.Tests.Database;

public class CreatioProductReaderTests : IDisposable
{
    private readonly string _site = Path.Combine(Path.GetTempPath(), "ch-site-" + Guid.NewGuid().ToString("N"));

    public CreatioProductReaderTests() => Directory.CreateDirectory(_site);

    public void Dispose()
    {
        if (Directory.Exists(_site))
        {
            Directory.Delete(_site, true);
        }
    }

    [Theory]
    [InlineData("MS SQL Server", "mssql")]
    [InlineData("PostgreSQL", "postgres")]
    [InlineData("postgresql", "postgres")]
    public async Task ReaderPicksTheRepositoryOfTheSiteDatabase(string dbType, string expected)
    {
        File.WriteAllText(Path.Combine(_site, "ConnectionStrings.config"), "<connectionStrings />");

        var mssql = new FakeRepository("MS SQL Server", "mssql");
        var postgres = new FakeRepository("PostgreSQL", "postgres");
        var reader = new CreatioProductReader(new FakeConnectionStrings(dbType), new ICreatioProductRepository[] { mssql, postgres });

        var product = await reader.ReadForSiteAsync(_site);

        Assert.Equal(expected, product.Product);
    }

    [Fact]
    public async Task UnknownDatabaseYieldsUnknownProduct()
    {
        File.WriteAllText(Path.Combine(_site, "ConnectionStrings.config"), "<connectionStrings />");

        var reader = new CreatioProductReader(
            new FakeConnectionStrings("Oracle"),
            new ICreatioProductRepository[] { new FakeRepository("MS SQL Server", "mssql") });

        var product = await reader.ReadForSiteAsync(_site);

        Assert.Equal(CreatioProductInfo.Unknown.Product, product.Product);
    }

    [Fact]
    public void ShippedRepositoriesCoverBothDatabases()
    {
        var shipped = new ICreatioProductRepository[]
        {
            new MsSqlCreatioProductRepository(),
            new PostgreSqlCreatioProductRepository()
        };

        Assert.Contains(shipped, r => r.DbType == "MS SQL Server");
        Assert.Contains(shipped, r => r.DbType == "PostgreSQL");
    }

    private sealed class FakeRepository : ICreatioProductRepository
    {
        private readonly string _product;

        public FakeRepository(string dbType, string product)
        {
            DbType = dbType;
            _product = product;
        }

        public string DbType { get; }

        public Task<CreatioProductInfo> ReadAsync(string connectionString, CancellationToken cancellationToken = default)
            => Task.FromResult(new CreatioProductInfo(_product, "8.1", "en-US"));

        public Task<string?> ReadCustomerIdAsync(string connectionString, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(_product);

        public Task WriteCustomerIdAsync(string connectionString, string customerId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class FakeConnectionStrings : IConnectionStringsEditor
    {
        private readonly string _dbType;

        public FakeConnectionStrings(string dbType) => _dbType = dbType;

        public ConnectionStringsData Read(string sitePath)
        {
            var data = new ConnectionStringsData { DbType = _dbType };
            data.RawEntries["db"] = "Server=.;Database=x";
            return data;
        }

        public void Write(string sitePath, ConnectionStringsData data) => throw new NotSupportedException();
    }
}
