using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using Xunit;

namespace CreatioHelper.Tests.Database;

public class CleanupOverrideFileUnknownValueTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ch_unknown_" + Guid.NewGuid().ToString("N"));

    public CleanupOverrideFileUnknownValueTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("999")]
    [InlineData("2")]
    public async Task ADateConditionWrittenAsANumberIsRefused(string condition)
    {
        var problem = await Assert.ThrowsAsync<InvalidOperationException>(
            () => LoadAsync($@"[{{""Table"":""Account"",""Action"":""empty"",""DateCondition"":""{condition}"",""Date"":""2026-01-01""}}]"));

        Assert.Contains("Account", problem.Message);
        Assert.Contains(condition, problem.Message);
    }

    [Fact]
    public async Task AnActionTheBuildDoesNotKnowIsRefused()
    {
        var problem = await Assert.ThrowsAsync<InvalidOperationException>(
            () => LoadAsync(@"[{""Table"":""Account"",""Action"":""999""}]"));

        Assert.Contains("Account", problem.Message);
        Assert.Contains("999", problem.Message);
    }

    [Fact]
    public async Task AClassTheBuildDoesNotKnowIsRefused()
    {
        var problem = await Assert.ThrowsAsync<InvalidOperationException>(
            () => LoadAsync(@"[{""Table"":""Account"",""Action"":""auto"",""ClassOverride"":""999""}]"));

        Assert.Contains("Account", problem.Message);
        Assert.Contains("999", problem.Message);
    }

    [Fact]
    public async Task TheWordsTheFileItselfUsesAreStillAccepted()
    {
        var read = await LoadAsync(
            @"[{""Table"":""Account"",""Class"":""Business"",""ClassOverride"":""Config"",""Action"":""empty"",""DateCondition"":""Before"",""Date"":""2026-01-01"",""MaxRows"":5}]");

        var only = Assert.Single(read);
        Assert.Equal("Account", only.Table);
        Assert.NotNull(only.RowFilter);
        Assert.True(only.RowFilter!.HasDate);
        Assert.True(only.RowFilter!.HasLimit);
    }

    private async Task<System.Collections.Generic.IReadOnlyList<CreatioHelper.Domain.Entities.Cleanup.CleanupTableOverride>> LoadAsync(string body)
    {
        string path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(path, body);
        return await new CleanupOverrideStore().LoadAsync(path, CancellationToken.None);
    }
}
