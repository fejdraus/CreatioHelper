using CreatioHelper.Infrastructure.Services.Database;
using Microsoft.Data.SqlClient;
using Xunit;

namespace CreatioHelper.Tests.Database;

public class MsSqlConnectionStringsTests
{
    private const string Plain = "Data Source=.;Initial Catalog=Creatio;Integrated Security=SSPI";

    [Fact]
    public void CertificateIsTrustedWhenTheSiteDoesNotSayOtherwise()
    {
        Assert.True(new SqlConnectionStringBuilder(MsSqlConnectionStrings.Normalize(Plain)).TrustServerCertificate);
    }

    [Fact]
    public void TheChoiceOfTheSiteIsKept()
    {
        var normalized = MsSqlConnectionStrings.Normalize(Plain + ";TrustServerCertificate=False");

        Assert.False(new SqlConnectionStringBuilder(normalized).TrustServerCertificate);
    }

    [Theory]
    [InlineData("Trust Server Certificate=False")]
    [InlineData("trust server certificate=false")]
    [InlineData("TRUSTSERVERCERTIFICATE=False")]
    public void TheChoiceOfTheSiteIsKeptWhateverTheSpelling(string refusal)
    {
        var normalized = MsSqlConnectionStrings.Normalize(Plain + ";" + refusal);

        Assert.False(new SqlConnectionStringBuilder(normalized).TrustServerCertificate);
    }

    [Fact]
    public void TheDatabaseAndServerSurvive()
    {
        var builder = new SqlConnectionStringBuilder(MsSqlConnectionStrings.Normalize("Data Source=server1;Initial Catalog=AstanaMotorsCRM;Integrated Security=SSPI"));

        Assert.Equal("server1", builder.DataSource);
        Assert.Equal("AstanaMotorsCRM", builder.InitialCatalog);
    }

    [Fact]
    public void LegacyKeywordsDoNotStopUs()
    {
        var normalized = MsSqlConnectionStrings.Normalize(Plain + ";Async=true", out var dropped);

        var builder = new SqlConnectionStringBuilder(normalized);
        Assert.Equal("Creatio", builder.InitialCatalog);
        Assert.True(builder.TrustServerCertificate);
        Assert.Contains("Async", dropped, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValuesWithSemicolonsSurvive()
    {
        var normalized = MsSqlConnectionStrings.Normalize("Data Source=.;Initial Catalog=Creatio;User ID=sa;Password=\"a;b\"");

        Assert.Equal("a;b", new SqlConnectionStringBuilder(normalized).Password);
    }
}