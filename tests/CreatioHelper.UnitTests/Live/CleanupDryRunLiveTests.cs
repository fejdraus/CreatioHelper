using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;

namespace CreatioHelper.Tests.Live;

[Collection("live mssql")]
public class CleanupDryRunLiveTests : IAsyncLifetime
{
    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (!PointsAtAThrowaway)
        {
            return;
        }

        await RunSqlAsync(@"
DECLARE @sql nvarchar(max) = N'';
SELECT @sql = @sql + N'ALTER TABLE ' + QUOTENAME(OBJECT_NAME(parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(name) + N';'
FROM sys.foreign_keys
WHERE OBJECT_NAME(parent_object_id) IN ('Activity', 'TaskItem', 'Lead');
SELECT @sql = @sql + N'DROP TABLE ' + QUOTENAME(name) + N';'
FROM sys.tables
WHERE name IN ('Activity', 'TaskItem', 'Lead') OR name LIKE '[_]ch[_]%';
EXEC sp_executesql @sql;");
    }

    private const string Variable = "CREATIOHELPER_LIVE_MSSQL";

    private const string ThrowawayPrefix = "ch_probe_";

    private static readonly Guid OldLead = new("11111111-1111-1111-1111-111111111111");

    private static readonly Guid RecentActivity = new("22222222-2222-2222-2222-222222222222");

    private static readonly Guid RecentTask = new("33333333-3333-3333-3333-333333333333");

    private static readonly DateTime TheDate = new(2024, 1, 1);

    private static string Probe => Environment.GetEnvironmentVariable(Variable) ?? string.Empty;

    internal static bool IsAThrowaway(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }

        try
        {
            return new SqlConnectionStringBuilder(MsSqlConnectionStrings.Normalize(connectionString))
                .InitialCatalog
                .StartsWith(ThrowawayPrefix, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool PointsAtAThrowaway => IsAThrowaway(Probe);

    private static async Task PrepareAThrowawayAsync()
    {
        Skip.If(string.IsNullOrWhiteSpace(Probe), $"Set {Variable} to a throwaway MS SQL database to run the live dry run checks.");

        if (!PointsAtAThrowaway)
        {
            Assert.Fail($"{Variable} points at a database whose name does not begin with {ThrowawayPrefix}. This check creates and drops tables of its own, so it refuses any other name.");
        }

        await RunSqlAsync(@"
DECLARE @sql nvarchar(max) = N'';
SELECT @sql = @sql + N'ALTER TABLE ' + QUOTENAME(OBJECT_NAME(parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(name) + N';'
FROM sys.foreign_keys;
SELECT @sql = @sql + N'DROP TABLE ' + QUOTENAME(name) + N';' FROM sys.tables;
EXEC sp_executesql @sql;");

        await RunSqlAsync(@"
CREATE TABLE Lead (Id uniqueidentifier NOT NULL PRIMARY KEY, CreatedOn datetime2 NULL);
CREATE TABLE Activity (
    Id uniqueidentifier NOT NULL PRIMARY KEY,
    CreatedOn datetime2 NULL,
    LeadId uniqueidentifier NULL CONSTRAINT FK_Activity_Lead REFERENCES Lead (Id));");

        await RunSqlAsync(@"
INSERT INTO Lead (Id, CreatedOn) VALUES ('" + OldLead + @"', '20200101');
INSERT INTO Activity (Id, CreatedOn, LeadId) VALUES ('" + RecentActivity + @"', '20250601', '" + OldLead + @"');");
    }

    private static async Task AddAMandatoryHolderAsync()
    {
        await RunSqlAsync(@"
CREATE TABLE TaskItem (
    Id uniqueidentifier NOT NULL PRIMARY KEY,
    CreatedOn datetime2 NULL,
    LeadId uniqueidentifier NOT NULL CONSTRAINT FK_TaskItem_Lead REFERENCES Lead (Id));");

        await RunSqlAsync(@"
INSERT INTO TaskItem (Id, CreatedOn, LeadId) VALUES ('" + RecentTask + @"', '20250601', '" + OldLead + @"');");
    }

    [SkippableFact]
    public async Task ARefusalByTheDateConditionLeavesEveryLinkAsItWas()
    {
        await PrepareAThrowawayAsync();
        await AddAMandatoryHolderAsync();

        string fingerprint;
        var schema = new MsSqlCleanupSchemaRepository();
        var factory = new MsSqlCleanupSessionFactory();
        await using (var session = await factory.OpenAsync(Probe, CancellationToken.None))
        {
            fingerprint = await schema.ReadFingerprintAsync(session, CancellationToken.None);
        }

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MsSqlCleanupExecutor().ExecuteAsync(
                Probe,
                IntrospectionWithAMandatoryHolder(),
                PlanWithAMandatoryHolder(fingerprint),
                Profile(),
                false,
                false,
                false,
                CancellationToken.None));

        var parent = await ScalarAsync($"SELECT LeadId FROM Activity WHERE Id = '{RecentActivity}'");

        Assert.Contains("the date condition of the run keeps", refusal.Message);
        Assert.Equal(OldLead, parent is Guid id ? id : Guid.Empty);
    }

    [SkippableFact]
    public async Task ADryRunLeavesTheLinksOfHeldRowsAsTheyAre()
    {
        await PrepareAThrowawayAsync();

        string fingerprint;
        var schema = new MsSqlCleanupSchemaRepository();
        var factory = new MsSqlCleanupSessionFactory();
        await using (var session = await factory.OpenAsync(Probe, CancellationToken.None))
        {
            fingerprint = await schema.ReadFingerprintAsync(session, CancellationToken.None);
        }

        var result = await new MsSqlCleanupExecutor().ExecuteAsync(
            Probe,
            Introspection(),
            Plan(fingerprint),
            Profile(),
            true,
            false,
            false,
            CancellationToken.None);

        var parent = await ScalarAsync($"SELECT LeadId FROM Activity WHERE Id = '{RecentActivity}'");

        Assert.Equal("dry-run", result.Status);
        Assert.Equal(
            OldLead,
            parent is Guid id ? id : Guid.Empty);
    }

    private static SchemaIntrospectionResult Introspection()
    {
        var lead = new CleanupTableInfo("Lead", 1, 1, true, false, true, true, false, true, new DateTime(2020, 1, 1), true);
        var activity = new CleanupTableInfo("Activity", 1, 1, true, false, true, true, false, true, new DateTime(2025, 6, 1), true);
        var link = new CleanupForeignKeyInfo("FK_Activity_Lead", "Activity", "LeadId", "Lead", "Id", "NO_ACTION", false, false, true, false);
        return new SchemaIntrospectionResult(
            "probe", "16.0", DateTimeOffset.UnixEpoch, "fingerprint", CreatioProductInfo.Unknown, null,
            new List<CleanupTableInfo> { lead, activity },
            new List<CleanupSectionInfo>(),
            new List<CleanupForeignKeyInfo> { link },
            new List<CleanupTriggerInfo>(),
            new List<CleanupGuidColumnInfo>(),
            new List<CleanupPolymorphicPair>(),
            new List<PersonalDataCarrierInfo>(),
            new OrphanSweepEstimate(0, 0, 0, 0),
            new SysImageBreakdown(0, 0, 0, 0),
            new List<string>());
    }

    [SkippableFact]
    public async Task APlanOfAnotherDatabaseIsRefused()
    {
        await PrepareAThrowawayAsync();

        string fingerprint;
        var schema = new MsSqlCleanupSchemaRepository();
        var factory = new MsSqlCleanupSessionFactory();
        await using (var session = await factory.OpenAsync(Probe, CancellationToken.None))
        {
            fingerprint = await schema.ReadFingerprintAsync(session, CancellationToken.None);
        }

        var result = await new MsSqlCleanupExecutor().ExecuteAsync(
            Probe,
            Introspection(),
            Plan(fingerprint, "a_database_of_its_own"),
            Profile(),
            true,
            false,
            false,
            CancellationToken.None);

        long rows = Convert.ToInt64(await ScalarAsync("SELECT COUNT_BIG(*) FROM Lead"));

        Assert.Equal("other-database", result.Status);
        Assert.Equal(1, rows);
    }

    private static SchemaIntrospectionResult IntrospectionWithAMandatoryHolder()
    {
        var plain = Introspection();
        var task = new CleanupTableInfo("TaskItem", 1, 1, true, false, true, true, false, true, new DateTime(2025, 6, 1), true);
        var mandatory = new CleanupForeignKeyInfo("FK_TaskItem_Lead", "TaskItem", "LeadId", "Lead", "Id", "NO_ACTION", false, false, false, false);
        var tables = new List<CleanupTableInfo>(plain.Tables) { task };
        var keys = new List<CleanupForeignKeyInfo>(plain.ForeignKeys) { mandatory };
        return plain with { Tables = tables, ForeignKeys = keys };
    }

    private static CleanupPlan PlanWithAMandatoryHolder(string fingerprint)
    {
        var filter = new CleanupRowFilter(CleanupDateOperator.Before, TheDate);
        return Plan(fingerprint, Catalog) with
        {
            Steps = new List<CleanupPlanStep>
            {
                new(3, "Activity", CleanupTableClass.Business, CleanupAction.DeleteLinkedRows, CleanupStrategy.BatchedDelete,
                    "LeadId", "Lead", 1, 1, 1, true, null, null, null, "children of the deleted leads", null, filter, true),
                new(2, "TaskItem", CleanupTableClass.Business, CleanupAction.DeleteLinkedRows, CleanupStrategy.BatchedDelete,
                    "LeadId", "Lead", 1, 1, 1, true, null, null, null, "children of the deleted leads", null, filter, true),
                new(1, "Lead", CleanupTableClass.Business, CleanupAction.DeleteAllRows, CleanupStrategy.BatchedDelete,
                    null, null, 1, 1, 0, true, null, null, null, "chosen root", null, filter, true)
            }
        };
    }

    private static string Catalog => new SqlConnectionStringBuilder(MsSqlConnectionStrings.Normalize(Probe)).InitialCatalog;

    private static CleanupPlan Plan(string fingerprint)
    {
        return Plan(fingerprint, Catalog);
    }

    private static CleanupPlan Plan(string fingerprint, string database)
    {
        var filter = new CleanupRowFilter(CleanupDateOperator.Before, TheDate);
        return new CleanupPlan(
            database,
            "live dry run",
            DateTimeOffset.Now,
            fingerprint,
            new List<string> { "Lead" },
            new List<string>(),
            new List<CleanupPlanStep>
            {
                new(1, "Activity", CleanupTableClass.Business, CleanupAction.DeleteLinkedRows, CleanupStrategy.BatchedDelete,
                    "LeadId", "Lead", 1, 1, 1, true, null, null, null, "children of the deleted leads", null, filter, true),
                new(2, "Lead", CleanupTableClass.Business, CleanupAction.DeleteAllRows, CleanupStrategy.BatchedDelete,
                    null, null, 1, 1, 0, true, null, null, null, "chosen root", null, filter, true)
            },
            new List<CleanupTriggerDecision>(),
            new List<string>(),
            new List<string>());
    }

    private static CleanupProfile Profile()
    {
        return new CleanupProfile(
            "live dry run",
            new List<string> { "Lead" },
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, IReadOnlyList<string>>(),
            new Dictionary<string, CleanupTableOverride>(),
            false,
            false,
            false,
            0,
            0,
            0);
    }

    private static async Task RunSqlAsync(string sql)
    {
        await using var connection = new SqlConnection(MsSqlConnectionStrings.Normalize(Probe));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(MsSqlConnectionStrings.Normalize(Probe));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
