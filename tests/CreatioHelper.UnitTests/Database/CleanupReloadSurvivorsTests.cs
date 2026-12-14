using System.Collections.Generic;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Xunit;

namespace CreatioHelper.Tests.Database;

public class CleanupReloadSurvivorsTests
{
    [SkippableFact]
    public async Task TheSurvivingRowsAreCarriedOutAndBackAndEveryForeignKeyIsPutBackAsItWas()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedParentsAsync(5000);
        await db.SeedChildrenAsync(500);
        string keyName = await db.ForeignKeyNameAsync();
        await db.SqlAsync($"ALTER TABLE [{db.Child}] NOCHECK CONSTRAINT [{keyName}]");

        var kept = (string?)await db.ScalarAsync($"SELECT TOP 1 CAST(Id AS nvarchar(36)) FROM [{db.Parent}] ORDER BY Number");
        var profile = db.Profile(new Dictionary<string, IReadOnlyList<string>> { [db.Parent] = new[] { kept! } });

        var result = await db.ExecuteAsync(await db.PlanAsync(
            db.Step(1, db.Child, CleanupAction.DeleteLinkedRows),
            db.Step(2, db.Parent) with { Strategy = CleanupStrategy.ReloadSurvivors }), profile);

        Assert.Equal("done", result.Status);
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_step WHERE StepNumber = 2 AND Message LIKE '%carrying the surviving rows out and back%'"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}]"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM [{db.Parent}] WHERE CAST(Id AS nvarchar(36)) = '{kept}'"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM sys.foreign_keys WHERE name = '{keyName}'"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM sys.foreign_keys WHERE name = '{keyName}' AND is_not_trusted = 1"));
        Assert.Equal(0, await db.NumberAsync("SELECT COUNT(*) FROM _ch_cleanup_dropped_key"));
    }

    [SkippableFact]
    public async Task AKeyThatWasTrustedComesBackTrusted()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedParentsAsync(5000);
        await db.SeedChildrenAsync(200);
        string keyName = await db.ForeignKeyNameAsync();

        var kept = (string?)await db.ScalarAsync($"SELECT TOP 1 CAST(Id AS nvarchar(36)) FROM [{db.Parent}] ORDER BY Number");
        var profile = db.Profile(new Dictionary<string, IReadOnlyList<string>> { [db.Parent] = new[] { kept! } });

        var result = await db.ExecuteAsync(await db.PlanAsync(
            db.Step(1, db.Child, CleanupAction.DeleteLinkedRows),
            db.Step(2, db.Parent) with { Strategy = CleanupStrategy.ReloadSurvivors }), profile);

        Assert.Equal("done", result.Status);
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_step WHERE StepNumber = 2 AND Message LIKE '%carrying the surviving rows out and back%'"));
        Assert.Equal(0, await db.NumberAsync($"SELECT COUNT(*) FROM sys.foreign_keys WHERE name = '{keyName}' AND is_not_trusted = 1"));
    }
}
