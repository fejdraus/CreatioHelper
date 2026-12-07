using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using CreatioHelper.Infrastructure.Services.Database;
using CreatioHelper.Shared.Interfaces;
using Moq;
using Xunit;

namespace CreatioHelper.Tests.Database;

public class ModuleCleanupDatabaseKindTests
{
    [Fact]
    public async Task AnOracleSiteIsRefusedWithWords()
    {
        var said = await RunAsync("Terrasoft.Oracle.OracleExecutor");

        Assert.Contains(said, line => line.Contains("runs on Oracle") && line.Contains("Nothing was changed"));
    }

    [Fact]
    public async Task ASiteThatDoesNotSayIsRefusedInsteadOfGuessed()
    {
        var said = await RunAsync(null);

        Assert.Contains(said, line => line.Contains("does not say which database") && line.Contains("will not guess"));
    }

    [Theory]
    [InlineData("Terrasoft.MSSql.MSSqlExecutor")]
    [InlineData("Terrasoft.PostgreSql.PostgreSqlExecutor")]
    public async Task ASupportedSiteIsNotRefused(string executor)
    {
        var said = await RunAsync(executor);

        Assert.DoesNotContain(said, line => line.Contains("Nothing was changed"));
    }

    [Fact]
    public async Task TheConnectionStringIsNoLongerUsedToGuessTheEngine()
    {
        var said = await RunAsync("Terrasoft.PostgreSql.PostgreSqlExecutor", "Host=no-such-host.invalid;Port=5432;Database=none;Username=none;Password=none;Options=SERVICE_NAME=orcl");

        Assert.DoesNotContain(said, line => line.Contains("runs on Oracle"));
    }

    private const string Unreachable = "Host=no-such-host.invalid;Port=5432;Database=none;Username=none;Password=none";

    private static async Task<List<string>> RunAsync(string? executorType, string connectionString = Unreachable)
    {
        string site = Path.Combine(Path.GetTempPath(), "ch_modulecleanup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(site);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(site, "ConnectionStrings.config"),
                "<?xml version=\"1.0\" encoding=\"utf-8\"?><connectionStrings><add name=\"db\" connectionString=\""
                + connectionString.Replace("\"", "&quot;") + "\" /></connectionStrings>");

            string root = "<?xml version=\"1.0\" encoding=\"utf-8\"?><configuration><terrasoft><db><general"
                + (executorType is null ? string.Empty : $" executorType=\"{executorType}\"")
                + " /></db></terrasoft></configuration>";
            await File.WriteAllTextAsync(Path.Combine(site, "Terrasoft.WebHost.dll.config"), root);

            var said = new List<string>();
            var output = new Mock<IOutputWriter>();
            output.Setup(w => w.WriteLine(It.IsAny<string>())).Callback<string>(said.Add);

            await new ModuleCleanupService(output.Object).CleanupAsync(site);
            return said;
        }
        finally
        {
            Directory.Delete(site, true);
        }
    }
}