using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using Moq;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupTriggerRulesTests
{
    [Fact]
    public void KeepsIndependentRights()
    {
        const string parent = "IQGrantedRight";
        const string target = "SysAdminUnitGrantedRight";
        var (schema, profile, plan) = LinkedPlan(parent, target, null,
            $"CREATE TRIGGER ts_deletegrantedRight ON [{parent}] AFTER DELETE AS DELETE FROM [{target}] FROM [{target}] INNER JOIN DELETED ON DELETED.Id = [{target}].Id");

        Assert.DoesNotContain(plan.Steps, step => step.Table == target && step.Column == "Id"
            && step.ParentTable == parent && step.Action == CleanupAction.DeleteOrphans);
        Assert.False(Assert.Single(plan.TriggerDecisions).MayBeDisabled);
        Assert.Empty(Context(schema, profile, plan).DeleteTriggersOf(parent));
    }

    [Theory]
    [InlineData("Account")]
    [InlineData("Contact")]
    [InlineData("Product")]
    [InlineData("TsiAtc")]
    public void CollectsStandardImages(string parent)
    {
        var (schema, profile, plan) = LinkedPlan(parent, "SysImage", "PhotoId",
            $"CREATE TRIGGER TR_Image ON [dbo].[{parent}] FOR DELETE AS BEGIN SET NOCOUNT ON; DELETE FROM [dbo].[SysImage] FROM [dbo].[SysImage] INNER JOIN [DELETED] ON [DELETED].[PhotoId] = [dbo].[SysImage].[Id]; END");

        Assert.Contains(plan.Steps, step => step.Table == "SysImage" && step.Column == "PhotoId"
            && step.ParentTable == parent && step.Action == CleanupAction.ReverseGarbageCollect && step.Trigger == "TR_Image");
        Assert.True(Assert.Single(plan.TriggerDecisions).MayBeDisabled);
        Assert.Equal(["TR_Image"], Context(schema, profile, plan).DeleteTriggersOf(parent));
    }

    [SkippableTheory]
    [InlineData("AFTER", "SELECT 1", true)]
    [InlineData("INSTEAD OF", "SELECT 1", false)]
    [InlineData("AFTER", "RAISERROR('guard', 16, 1)", false)]
    [InlineData("AFTER", "THROW 51000, 'guard', 1", false)]
    public async Task PreservesUpdateGuards(string timing, string body, bool suspended)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SqlAsync($"CREATE TRIGGER [{db.Trigger}] ON [{db.Parent}] {timing} UPDATE AS {body}");
        await using (var transaction = await db.Session.BeginTransactionAsync(db.Token))
        {
            var held = await db.Schema.SuspendUpdateTriggersAsync(db.Session, transaction, db.Parent, db.Token);
            Assert.Equal(suspended, held.Contains(db.Trigger));
            await transaction.CommitAsync(db.Token);
        }
        Assert.Equal(suspended ? 1 : 0, await db.NumberAsync($"SELECT is_disabled FROM sys.triggers WHERE name='{db.Trigger}'"));
        await db.Schema.ResumeTriggersAsync(db.Session, null, db.Parent, [db.Trigger], db.Token);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HoldsCoveredDeleteTrigger(bool interrupt)
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync();
        await db.SeedChildrenAsync(7);
        await db.SqlAsync($"CREATE TRIGGER [{db.Trigger}] ON [{db.Parent}] AFTER DELETE AS DELETE FROM c FROM deleted d INNER JOIN [{db.Child}] c ON c.ParentId=d.Id");
        var plan = await db.PlanAsync(
            db.Step(1, db.Child, CleanupAction.DeleteLinkedRows) with { Column = "ParentId", ParentTable = db.Parent },
            db.Step(2, db.Parent));
        plan = plan with { TriggerDecisions = [new(db.Trigger, db.Parent, true, false, true, "covered", db.Child)] };
        string kept = ((Guid)(await db.ScalarAsync($"SELECT Id FROM [{db.Parent}] WHERE Number=1"))!).ToString();
        var profile = db.Profile(new Dictionary<string, IReadOnlyList<string>> { [db.Parent] = [kept] });
        if (interrupt)
        {
            var data = CleanupWatchedCalls<ICleanupDataRepository>.Over(new CleanupSyntheticDataRepository(), (call, args) =>
            {
                if (call == nameof(ICleanupDataRepository.CopyStayingRowsAsync) && args.OfType<CleanupTableStay>().Any(stay => stay.Table == db.Parent))
                {
                    throw new InvalidOperationException("stopped with a trigger held");
                }
            });
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.ExecuteAsync(plan, profile, executor: db.Executor(data: data)));
            Assert.Equal(1, await db.NumberAsync($"SELECT is_disabled FROM sys.triggers WHERE name='{db.Trigger}'"));
        }
        var result = await db.ExecuteAsync(plan, profile);
        Assert.True(result.Status == "done", string.Join("; ", result.Notes.Concat(result.Steps.Select(step => step.Message))));
        Assert.Equal("Carry", result.Steps.Single(step => step.Table == db.Parent).Strategy);
        Assert.Equal(0, await db.NumberAsync($"SELECT is_disabled FROM sys.triggers WHERE name='{db.Trigger}'"));
        Assert.Equal(1, await db.NumberAsync($"SELECT COUNT(*) FROM _ch_cleanup_schema_change WHERE ObjectName='{db.Parent}.{db.Trigger}' AND ChangeKind='trigger-held' AND RevertedOn IS NOT NULL"));
    }

    [Theory]
    [InlineData("DELETE FROM Codes WHERE OrderProductId IN (SELECT Id FROM deleted)")]
    [InlineData("/* DELETE FROM wrong; INSERT */ DELETE FROM Codes WHERE OrderProductId IN (SELECT Id FROM deleted); -- UPDATE ignored")]
    [InlineData("DELETE FROM [Codes] WHERE [OrderProductId] IN (SELECT [Id] FROM [deleted])")]
    [InlineData("DELETE FROM c FROM deleted d INNER JOIN [dbo].[Codes] c ON c.OrderProductId = d.Id")]
    [InlineData("DELETE c FROM dbo.Codes AS c JOIN deleted AS d ON d.Id = c.OrderProductId")]
    [InlineData("CREATE TRIGGER TR_Codes ON OrderProduct AFTER DELETE AS BEGIN SET NOCOUNT ON; DELETE FROM c FROM Deleted d JOIN [Codes] c ON c.OrderProductId=d.Id; END")]
    public void ResolvesDeleteTarget(string sql)
    {
        var (schema, profile, plan) = Plan(sql);
        Assert.True(Assert.Single(plan.TriggerDecisions).MayBeDisabled);
        Assert.Contains(plan.Steps, step => step.Table == "Codes" && step.Column == "OrderProductId" && step.ParentTable == "OrderProduct");
        Assert.Equal(["TR_Codes"], Context(schema, profile, plan).DeleteTriggersOf("OrderProduct"));
    }

    [Theory]
    [InlineData("DELETE FROM missing FROM deleted d JOIN Codes c ON c.OrderProductId=d.Id")]
    [InlineData("DELETE FROM c FROM deleted d JOIN Codes c ON c.OrderProductId=d.Id WHERE c.Id IS NOT NULL")]
    [InlineData("DELETE FROM Codes WHERE OrderProductId IN (SELECT Id FROM deleted); INSERT INTO Audit SELECT Id FROM deleted")]
    [InlineData("DELETE FROM Codes WHERE OrderProductId IN (SELECT Id FROM deleted); THROW 51000, 'guard', 1")]
    [InlineData("DELETE FROM dbo.c FROM deleted d JOIN Codes c ON c.OrderProductId=d.Id")]
    [InlineData("DELETE FROM Codes WHERE OrderProductId IN (SELECT Id FROM dbo.deleted)")]
    [InlineData("DELETE c FROM Codes c JOIN dbo.deleted d ON c.OrderProductId=d.Id")]
    [InlineData("DELETE c FROM Codes c JOIN deleted d ON dbo.c.OrderProductId=d.Id")]
    [InlineData("DELETE c FROM Codes c JOIN deleted d ON c.OrderProductId=dbo.d.Id")]
    [InlineData("DELETE FROM Codes WHERE OrderProductId IN (SELECT dbo.deleted.Id FROM deleted)")]
    [InlineData("DELETE c FROM dbo.Codes c JOIN deleted d ON c.OrderProductId=dbo.deleted.Id")]
    [InlineData("DELETE c FROM dbo.Codes c JOIN deleted d ON other.Codes.OrderProductId=d.Id")]
    [InlineData("IF EXISTS(SELECT Id FROM deleted) DELETE FROM Codes WHERE OrderProductId IN (SELECT Id FROM deleted)")]
    public void KeepsUnresolvedTrigger(string sql)
    {
        var (schema, profile, plan) = Plan(sql);
        Assert.False(Assert.Single(plan.TriggerDecisions).MayBeDisabled);
        Assert.Empty(Context(schema, profile, plan).DeleteTriggersOf("OrderProduct"));
        var claimed = plan with { TriggerDecisions = [new("TR_Codes", "OrderProduct", true, false, true, "old decision", "Codes")] };
        Assert.Empty(Context(schema, profile, claimed).DeleteTriggersOf("OrderProduct"));
    }

    [Theory]
    [InlineData("column")]
    [InlineData("parent")]
    [InlineData("filter")]
    [InlineData("condition")]
    public void RequiresMatchingRows(string changed)
    {
        var (schema, profile, plan) = Plan("DELETE FROM Codes WHERE OrderProductId IN (SELECT Id FROM deleted)");
        var steps = plan.Steps.Select(step => step.Table != "Codes" ? step : changed switch
        {
            "column" => step with { Column = "OtherId" },
            "parent" => step with { ParentTable = "Other" },
            "filter" => step with { FilterColumn = "Kind", FilterValue = "1" },
            _ => step with { RowFilter = new CleanupRowFilter(KeepNewest: 1) }
        }).ToList();
        var claimed = plan with { Steps = steps, TriggerDecisions = [new("TR_Codes", "OrderProduct", true, false, true, "old decision", "Codes")] };
        Assert.Empty(Context(schema, profile, claimed).DeleteTriggersOf("OrderProduct"));
    }

    private static (SchemaIntrospectionResult, CleanupProfile, CleanupPlan) Plan(string sql)
    {
        var schema = new SchemaIntrospectionResult("TestDb", "13.0", DateTimeOffset.UnixEpoch, "fingerprint", CreatioProductInfo.Unknown, null,
            [new("OrderProduct", 100, 1, true, false, true, true, true, true, DateTime.UnixEpoch, true),
             new("Codes", 100, 1, true, false, false, true, true, true, DateTime.UnixEpoch, true)], [],
            [new("FK_Codes", "Codes", "OrderProductId", "OrderProduct", "Id", "NO_ACTION", false, false, true, false)],
            [new("TR_Codes", "OrderProduct", false, false, false, true, false, sql)],
            [new("Codes", "OrderProductId", true, "OrderProduct", GuidColumnResolution.ForeignKey)], [], [], new(0, 0, 0, 0), new(0, 0, 0, 0), [],
            CleanupEngineCapabilities.ForMsSql("13.0", "Enterprise"));
        var profile = new CleanupProfile("test", ["OrderProduct"], new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, CleanupTableOverride>(), false, false, false, 0);
        var plan = new CleanupPlanner().BuildPlan(schema,
            [new("OrderProduct", CleanupTableClass.Business, "test", "root"), new("Codes", CleanupTableClass.Business, "test", "child")], profile, null);
        return (schema, profile, plan);
    }

    private static (SchemaIntrospectionResult, CleanupProfile, CleanupPlan) LinkedPlan(string parent, string target, string? column, string sql)
    {
        var schema = new SchemaIntrospectionResult("TestDb", "13.0", DateTimeOffset.UnixEpoch, "fingerprint", CreatioProductInfo.Unknown, null,
            [new(parent, 1045, 1, true, false, true, true, true, true, DateTime.UnixEpoch, true),
             new(target, 1500, 1, true, false, false, true, true, true, DateTime.UnixEpoch, true)], [], [],
            [new(column is null ? "ts_deletegrantedRight" : "TR_Image", parent, false, false, false, true, false, sql)],
            column is null ? [] : [new(parent, column, true, target, GuidColumnResolution.SchemaReference)], [], [], new(0, 0, 0, 0), new(0, 0, 0, 0), [],
            CleanupEngineCapabilities.ForMsSql("13.0", "Enterprise"));
        var profile = new CleanupProfile("test", [parent], new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, CleanupTableOverride>(), false, false, true, 0);
        var plan = new CleanupPlanner().BuildPlan(schema,
            [new(parent, CleanupTableClass.Business, "test", "root"), new(target, CleanupTableClass.Platform, target == "SysImage" ? "images" : "rights", "test")], profile, null);
        return (schema, profile, plan);
    }

    private static CleanupRunContext Context(SchemaIntrospectionResult schema, CleanupProfile profile, CleanupPlan plan)
        => new(Mock.Of<ICleanupDbSession>(), Guid.NewGuid(), plan, profile, schema, new Dictionary<string, CleanupTableStay>(),
            null, null, null, 100, new Dictionary<string, long>(), []);
}
