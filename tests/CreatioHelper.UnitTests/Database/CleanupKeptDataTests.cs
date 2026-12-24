using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;
using Xunit;

namespace CreatioHelper.Tests.Database;

[Collection("cleanup characterization")]
public sealed class CleanupKeptDataTests
{
    [SkippableTheory]
    [InlineData("Contact", CleanupAction.DeleteOrphans, "50")]
    [InlineData("Account", CleanupAction.ClearOrphanReference, "5>-,43>-,50")]
    public async Task OrphansOfUsersAreCollectedAndRolesAreLeftAlone(string root, CleanupAction action, string left)
    {
        await using var db = await MatrixDatabase.OpenAsync();
        var settings = new MatrixSettings { Name = "orphans of users", Roots = [root], CollectOrphans = true };
        if (action == CleanupAction.ClearOrphanReference)
        {
            settings.Filters["SysAdminUnit"] = new CleanupRowFilter(KeepNewest: 100);
        }

        settings.Finish();
        var rows = MatrixSchema.Rows(settings.Beside);
        await db.FillAsync(rows, "ALTER TABLE [SysAdminUnit] NOCHECK CONSTRAINT [FKSysAdminUnitContactId]; UPDATE [SysAdminUnit] SET [ContactId] = NEWID() WHERE [Number] IN (5, 43, 50);");
        var profile = settings.Profile(rows);
        var (introspection, plan) = await db.PlanAsync(profile);

        var result = await MatrixDatabase.Executor().ExecuteAsync(db.ConnectionString, introspection, plan, profile, false, false, false, CancellationToken.None);

        Assert.True(result.Status == "done", string.Join("; ", result.Steps.Where(step => step.Status == "failed").Select(step => $"{step.Table}: {step.Message}").Concat(result.Notes)));
        var steps = plan.Steps.Where(step => step.Table == "SysAdminUnit" && step.Column == "ContactId" && step.Action is CleanupAction.DeleteOrphans or CleanupAction.ClearOrphanReference);
        Assert.Equal([(action, "SysAdminUnitTypeValue", "4"), (action, "SysAdminUnitTypeValue", "5")], steps.Select(step => (step.Action, step.FilterColumn, step.FilterValue)).OrderBy(step => step.FilterValue));
        Assert.Equal(left, (await db.TextsAsync("SELECT ISNULL(STRING_AGG(CONCAT(Number, IIF(ContactId IS NULL, '>-', '')), ',') WITHIN GROUP (ORDER BY Number), '') FROM [SysAdminUnit] WHERE Number IN (5, 43, 50)")).Single());
    }

    [SkippableFact]
    public async Task ASystemSettingThatNamesAPortalUserKeepsTheUserAndItsContact()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "SysAdminUnit");
        var user = Guid.NewGuid();
        var contact = Guid.NewGuid();
        try
        {
            await db.SqlAsync($"""
                ALTER TABLE [SysAdminUnit] ADD Name nvarchar(250) NULL, ContactId uniqueidentifier NULL, AccountId uniqueidentifier NULL, SysAdminUnitTypeValue int NULL, SynchronizeWithLDAP bit NULL;
                CREATE TABLE [Contact] (Id uniqueidentifier NOT NULL PRIMARY KEY, Name nvarchar(250) NULL);
                CREATE TABLE [Account] (Id uniqueidentifier NOT NULL PRIMARY KEY, Name nvarchar(250) NULL, TypeId uniqueidentifier NULL);
                CREATE TABLE [AccountType] (Id uniqueidentifier NOT NULL PRIMARY KEY);
                CREATE TABLE [SysSettings] (Id uniqueidentifier NOT NULL PRIMARY KEY, Code nvarchar(250) NOT NULL);
                CREATE TABLE [SysSettingsValue] (Id uniqueidentifier NOT NULL PRIMARY KEY, SysSettingsId uniqueidentifier NOT NULL, SysAdminUnitId uniqueidentifier NULL, GuidValue uniqueidentifier NULL);
                """);
            await db.SqlAsync($"""
                DELETE FROM [SysAdminUnit];
                INSERT INTO [Contact] (Id, Name) VALUES ('{contact}', 'Portal contact');
                INSERT INTO [SysAdminUnit] (Id, Number, Name, ContactId, SysAdminUnitTypeValue) VALUES ('{user}', 1, 'Portal user', '{contact}', 5);
                INSERT INTO [SysSettings] (Id, Code) VALUES ('{Guid.NewGuid()}', 'PortalDefaultUser');
                INSERT INTO [SysSettingsValue] (Id, SysSettingsId, GuidValue) SELECT NEWID(), Id, '{user}' FROM [SysSettings];
                """);

            var resolved = await new MsSqlCleanupKeepResolver().ResolveAsync(db.ConnectionString, await db.IntrospectionAsync(), [], db.Token);

            Assert.Contains(resolved, entry => entry.Table == "SysAdminUnit" && entry.Id == user && entry.Reason == "named by system setting PortalDefaultUser");
            Assert.Contains(resolved, entry => entry.Table == "Contact" && entry.Id == contact);
        }
        finally
        {
            await db.SqlAsync("DROP TABLE IF EXISTS [Contact], [Account], [AccountType], [SysSettings], [SysSettingsValue];");
        }
    }

    [SkippableFact]
    public async Task ServiceUsersAndTheirContactsAreKeptAsMandatory()
    {
        await using var db = await CleanupIntegrationDatabase.CreateAsync(parentName: "SysAdminUnit");
        var user = Guid.NewGuid();
        var contact = Guid.NewGuid();
        try
        {
            await db.SqlAsync("""
                ALTER TABLE [SysAdminUnit] ADD Name nvarchar(250) NULL, ContactId uniqueidentifier NULL, AccountId uniqueidentifier NULL, SysAdminUnitTypeValue int NULL, SynchronizeWithLDAP bit NULL;
                CREATE TABLE [Contact] (Id uniqueidentifier NOT NULL PRIMARY KEY, Name nvarchar(250) NULL);
                CREATE TABLE [Account] (Id uniqueidentifier NOT NULL PRIMARY KEY, Name nvarchar(250) NULL, TypeId uniqueidentifier NULL);
                CREATE TABLE [AccountType] (Id uniqueidentifier NOT NULL PRIMARY KEY);
                CREATE TABLE [SysSettings] (Id uniqueidentifier NOT NULL PRIMARY KEY, Code nvarchar(250) NOT NULL);
                CREATE TABLE [SysSettingsValue] (Id uniqueidentifier NOT NULL PRIMARY KEY, SysSettingsId uniqueidentifier NOT NULL, SysAdminUnitId uniqueidentifier NULL, GuidValue uniqueidentifier NULL);
                """);
            await db.SqlAsync($"""
                DELETE FROM [SysAdminUnit];
                INSERT INTO [Contact] (Id, Name) VALUES ('{contact}', 'Service contact');
                INSERT INTO [SysAdminUnit] (Id, Number, Name, ContactId, SysAdminUnitTypeValue) VALUES ('{user}', 1, 'Integration', '{contact}', 7);
                INSERT INTO [SysSettings] (Id, Code) VALUES ('{Guid.NewGuid()}', 'IntegrationContact');
                INSERT INTO [SysSettingsValue] (Id, SysSettingsId, GuidValue) SELECT NEWID(), Id, '{contact}' FROM [SysSettings];
                """);

            var resolved = await new MsSqlCleanupKeepResolver().ResolveAsync(db.ConnectionString, await db.IntrospectionAsync(), [], db.Token);

            Assert.Contains(resolved, entry => entry.Table == "SysAdminUnit" && entry.Id == user && entry.Mandatory && entry.Reason == "service user the platform runs its services as");
            var kept = Assert.Single(resolved, entry => entry.Table == "Contact" && entry.Id == contact);
            Assert.Equal((true, "named by system setting IntegrationContact; contact of a service user the platform runs its services as"), (kept.Mandatory, kept.Reason));
            Assert.True(CleanupKeepSurvival.Survives(kept, false));
        }
        finally
        {
            await db.SqlAsync("DROP TABLE IF EXISTS [Contact], [Account], [AccountType], [SysSettings], [SysSettingsValue];");
        }
    }

    [SkippableFact]
    public async Task PortalUsersGoWithTheirContactsAndAKeptServiceUserStaysWithItsContact()
    {
        await using var db = await MatrixDatabase.OpenAsync();
        var settings = new MatrixSettings { Name = "portal and service users", Roots = ["Contact"] };
        settings.Finish();
        var rows = MatrixSchema.Rows(settings.Beside);
        var contactOf = rows["Contact"].ToDictionary(row => row.Id!.Value, row => row.Number);
        int TypeOf(MatrixRow row) => (int)row.Extra["SysAdminUnitTypeValue"]!;
        int? ContactNumber(MatrixRow row) => row.Links["ContactId"] is Guid id && contactOf.TryGetValue(id, out int number) && number != 1 ? number : null;
        var service = rows["SysAdminUnit"].First(row => TypeOf(row) == 7 && ContactNumber(row) is not null);
        int serviceContact = ContactNumber(service)!.Value;
        settings.Kept.Add(new MatrixPick("SysAdminUnit", service.Number, true));
        settings.Kept.Add(new MatrixPick("Contact", serviceContact, true));
        var portal = rows["SysAdminUnit"].Where(row => TypeOf(row) == 5 && ContactNumber(row) is { } number && number != serviceContact).ToList();
        Assert.NotEmpty(portal);
        await db.FillAsync(rows);
        var profile = settings.Profile(rows);
        var (introspection, plan) = await db.PlanAsync(profile);

        var result = await MatrixDatabase.Executor().ExecuteAsync(db.ConnectionString, introspection, plan, profile, false, false, false, CancellationToken.None);

        Assert.True(result.Status == "done", string.Join("; ", result.Steps.Where(step => step.Status == "failed").Select(step => $"{step.Table}: {step.Message}").Concat(result.Notes)));
        var after = await db.ReadAsync();
        Assert.DoesNotContain(portal, row => after["SysAdminUnit"].ContainsKey(row.Number));
        Assert.DoesNotContain(portal, row => after["Contact"].ContainsKey(ContactNumber(row)!.Value));
        Assert.Equal(service.Links["ContactId"], after["SysAdminUnit"][service.Number].Links["ContactId"]);
        Assert.Contains(serviceContact, after["Contact"].Keys);
    }

    [SkippableTheory]
    [InlineData("a table marked to keep")]
    [InlineData("a record kept by hand")]
    [InlineData("rows held by a condition")]
    [InlineData("data of a kept record")]
    public async Task TheRecordAMarkedRowNamesStaysWhenATriggerForbidsToChangeTheLink(string marked)
    {
        await using var db = await MatrixDatabase.OpenAsync();
        var settings = new MatrixSettings { Name = marked };
        switch (marked)
        {
            case "a table marked to keep":
                settings.Actions["Activity"] = CleanupOverrideAction.Keep;
                break;
            case "a record kept by hand":
                settings.Kept.Add(new MatrixPick("Activity", 11, true));
                settings.Targets["Activity"] = 11;
                break;
            case "rows held by a condition":
                settings.Filters["Activity"] = new CleanupRowFilter(KeepNewest: 40);
                break;
            default:
                settings.Kept.Add(new MatrixPick("Account", 3, true));
                break;
        }

        settings.Finish();
        var rows = MatrixSchema.Rows(settings.Beside);
        var withoutTheTrigger = MatrixExpectation.Of(settings, rows).Rows;
        var held = withoutTheTrigger["Activity"].Where(row => !row.Goes && (row.Held || marked == "a table marked to keep")).ToList();
        var contacts = held.Select(row => row.Source.Links["ContactId"]).OfType<Guid>().ToHashSet();
        var named = withoutTheTrigger["Contact"].Where(row => row.Goes && contacts.Contains(row.Source.Id!.Value)).ToList();
        Assert.NotEmpty(named);
        await db.FillAsync(rows, "CREATE TRIGGER [TRActivityGuard] ON [Activity] AFTER UPDATE AS IF UPDATE([ContactId]) BEGIN RAISERROR('the contact must not change', 16, 1); ROLLBACK TRANSACTION; END");
        var profile = settings.Profile(rows);
        var (introspection, plan) = await db.PlanAsync(profile);

        var dry = await MatrixDatabase.Executor().ExecuteAsync(db.ConnectionString, introspection, plan, profile, true, false, false, CancellationToken.None);
        var result = await MatrixDatabase.Executor().ExecuteAsync(db.ConnectionString, introspection, plan, profile, false, false, false, CancellationToken.None);

        Assert.True(result.Status == "done", $"{result.Status}: {string.Join("; ", result.Steps.Where(step => step.Status == "failed").Select(step => step.Message))}");
        Assert.Empty(result.Invariants.Where(invariant => !invariant.Passed).Select(invariant => invariant.Observed));
        Assert.Contains(plan.Warnings, warning => warning.Contains("Activity.ContactId", StringComparison.Ordinal) && warning.Contains("TRActivityGuard does not let", StringComparison.Ordinal));
        Assert.Contains(dry.Notes, note => note.Contains("record(s) of Contact stay because", StringComparison.Ordinal) && note.Contains("TRActivityGuard", StringComparison.Ordinal));
        var after = await db.ReadAsync();
        Assert.All(held, row => Assert.Equal(row.Source.Links["ContactId"], after["Activity"][row.Source.Number].Links["ContactId"]));
        Assert.Equal(withoutTheTrigger["Activity"].Where(row => !row.Goes).Select(row => row.Source.Number).Order(), after["Activity"].Keys.Order());
        Assert.Equal(withoutTheTrigger["Contact"].Where(row => !row.Goes).Concat(named).Select(row => row.Source.Number).Order(), after["Contact"].Keys.Order());
    }

    [SkippableTheory]
    [InlineData("data of a kept record in a table without identifiers", 3)]
    [InlineData("data of a kept record in a table without identifiers", 15)]
    [InlineData("rows with an empty identifier under a condition", 15)]
    [InlineData("data of a kept record whose table is outside the plan", 3)]
    [InlineData("data of a kept record whose table is outside the plan", 15)]
    [InlineData("kept tables with nowhere to move mandatory links, one under another", 3)]
    [InlineData("date and a mandatory link", 3)]
    public async Task APreparationStoppedBetweenTablesRemembersWhatIsKept(string set, int tablesDecided)
    {
        var settings = CleanupMatrixSettings.Sets.Single(settings => settings.Name == set);
        var rows = MatrixSchema.Rows(settings.Beside);
        var expected = MatrixExpectation.Of(settings, rows);
        var profile = settings.Profile(rows);
        await using var db = await MatrixDatabase.OpenAsync();
        await db.FillAsync(rows);
        var (introspection, plan) = await db.PlanAsync(profile);
        var breaking = MatrixDatabase.Executor(journal: CleanupBreakingCall<ICleanupJournalRepository>.Over(new MsSqlCleanupJournalRepository(), nameof(ICleanupJournalRepository.MarkTableStayAsync), tablesDecided + 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => breaking.ExecuteAsync(db.ConnectionString, introspection, plan, profile, false, false, false, CancellationToken.None));

        var result = await MatrixDatabase.Executor().ExecuteAsync(db.ConnectionString, introspection, plan, profile, false, false, true, CancellationToken.None);

        Assert.Equal("done", result.Status);
        Assert.Contains(result.Notes, note => note.StartsWith("the preparation carries on", StringComparison.Ordinal));
        var after = await db.ReadAsync();
        Assert.All(expected.Rows, pair => Assert.Equal(
            (pair.Key, string.Join(",", pair.Value.Where(row => !row.Goes).Select(row => row.Source.Number).Order())),
            (pair.Key, string.Join(",", after[pair.Key].Keys.Order()))));
    }
}
