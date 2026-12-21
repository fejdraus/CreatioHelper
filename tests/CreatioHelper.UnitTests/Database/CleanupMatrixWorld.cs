using System.Data;
using System.Security.Cryptography;
using System.Text;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Interfaces.Cleanup;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup.Repositories;
using CreatioHelper.Infrastructure.Services.Database.Products;
using Microsoft.Data.SqlClient;
using Moq;
using Xunit;

namespace CreatioHelper.Tests.Database;

internal enum MatrixKind
{
    Business,
    Lookup,
    Rights,
    Log,
    State,
    System,
    SystemCleanedByTheProduct,
    Localization,
    Collected
}

[Flags]
internal enum MatrixRowsBeside
{
    None = 0,
    Contracts = 1,
    RemindersOfOrders = 2,
    EmptyIdentifiers = 4,
    SecondLinksOfATableWithoutId = 8
}

internal enum MatrixKey
{
    Enabled,
    Cascade,
    Disabled,
    Untrusted,
    Metadata,
    NameOnly
}

internal sealed record MatrixLink(string Column, string Parent, bool Nullable = true, MatrixKey Key = MatrixKey.Enabled, bool Indexed = false, string? KindColumn = null)
{
    public bool IsAuthor => Column == "CreatedById";
}

internal sealed record MatrixTable(string Name, MatrixKind Kind, int Rows, string Shape, bool HasCreatedOn, MatrixLink[] Links, bool HasContent = true, string Extra = "")
{
    public bool HasId => Shape != "no id";

    public bool HasUniqueId => Shape is not ("no id" or "twins");

    public bool IsSystemName => Name.StartsWith("Sys", StringComparison.Ordinal);
}

internal sealed class MatrixRow
{
    public required int Number { get; init; }

    public Guid? Id { get; set; }

    public DateTime? CreatedOn { get; set; }

    public string? Name { get; set; }

    public Dictionary<string, Guid?> Links { get; init; } = [];

    public Dictionary<string, object?> Extra { get; init; } = [];
}

internal static class MatrixSchema
{
    public static readonly Guid SupervisorUser = Guid.Parse("7F3B869F-34F3-4F20-AB4D-7480A5FDF647");
    public static readonly Guid SupervisorContact = Guid.Parse("410006E1-CA4E-4502-A9EC-E54D922D2C00");
    public static readonly Guid AllEmployees = Guid.Parse("A29A3BA5-4B0D-DE11-9A51-005056C00008");
    public static readonly Guid OwnCompanyType = Guid.Parse("57412FAD-53E6-DF11-971B-001D60E938C6");

    public static readonly DateTime Border = new(2023, 1, 1);

    private static MatrixLink Author(MatrixKey key) => new("CreatedById", "Contact", true, key);

    public static readonly IReadOnlyList<MatrixTable> Tables =
    [
        new("AccountType", MatrixKind.Lookup, 3, "clustered", false, []),
        new("Product", MatrixKind.Business, 12, "clustered", true, [Author(MatrixKey.Enabled)]),
        new("SysImage", MatrixKind.Collected, 60, "clustered", true, [], Extra: "Data varbinary(max) NULL, HasRef bit NOT NULL DEFAULT 0"),
        new("LDAPElement", MatrixKind.Collected, 30, "clustered", true, []),
        new("LDAPUserInGroup", MatrixKind.Collected, 50, "clustered", false, [new("LdapUserId", "LDAPElement", false, MatrixKey.Enabled, true)], false),
        new("Account", MatrixKind.Business, 16, "clustered", true,
            [new("ParentId", "Account"), new("TypeId", "AccountType"), new("LogoId", "SysImage"), Author(MatrixKey.Enabled)]),
        new("Contact", MatrixKind.Business, 70, "clustered", true,
            [new("AccountId", "Account", true, MatrixKey.Enabled, true), new("PhotoId", "SysImage"), Author(MatrixKey.NameOnly)]),
        new("SysAdminUnit", MatrixKind.SystemCleanedByTheProduct, 60, "clustered", true,
            [new("ContactId", "Contact"), new("LDAPElementId", "LDAPElement")], Extra: "SysAdminUnitTypeValue int NOT NULL"),
        new("SysUserInRole", MatrixKind.SystemCleanedByTheProduct, 90, "clustered", false,
            [new("SysUserId", "SysAdminUnit", false, MatrixKey.Cascade, true), new("SysRoleId", "SysAdminUnit", false)], false),
        new("SysSettingsValue", MatrixKind.SystemCleanedByTheProduct, 20, "clustered", false,
            [new("SysAdminUnitId", "SysAdminUnit", false)], Extra: "SysSettingsId uniqueidentifier NOT NULL, TextValue nvarchar(250) NULL, GuidValue uniqueidentifier NULL"),
        new("SysCalendar", MatrixKind.System, 60, "clustered", true,
            [new("OwnerId", "Contact"), new("OrderId", "Order"), Author(MatrixKey.Enabled)]),
        new("AccountCategoryRule", MatrixKind.Lookup, 30, "clustered", false, [new("AccountId", "Account"), new("OrderId", "Order")]),
        new("Order", MatrixKind.Business, 160, "by date", true,
            [new("AccountId", "Account", false, MatrixKey.Enabled, true), new("ContactId", "Contact"), Author(MatrixKey.NameOnly)]),
        new("SysOrderLcz", MatrixKind.Localization, 80, "clustered", false, [new("RecordId", "Order", false, MatrixKey.Enabled, true)]),
        new("OrderProduct", MatrixKind.Business, 420, "identity", false,
            [new("OrderId", "Order", false, MatrixKey.Enabled, true), new("ProductId", "Product")]),
        new("Invoice", MatrixKind.Business, 140, "heap", false,
            [new("OrderId", "Order", false, MatrixKey.Enabled, true), new("AccountId", "Account", true, MatrixKey.Untrusted)]),
        new("InvoiceProduct", MatrixKind.Business, 220, "clustered", false, [new("InvoiceId", "Invoice", false, MatrixKey.Cascade, true)]),
        new("InvoiceProductTax", MatrixKind.Business, 240, "clustered", false, [new("InvoiceProductId", "InvoiceProduct", false)]),
        new("Contract", MatrixKind.Business, 0, "clustered", true, [new("OrderId", "Order", false), new("AccountId", "Account")]),
        new("Activity", MatrixKind.Business, 460, "heap", true,
            [new("AccountId", "Account", true, MatrixKey.Enabled, true), new("ContactId", "Contact", true, MatrixKey.Enabled, true), Author(MatrixKey.Enabled)]),
        new("ActivityFile", MatrixKind.Business, 300, "clustered", true, [new("ActivityId", "Activity", false, MatrixKey.Cascade, true)]),
        new("ActivityParticipant", MatrixKind.Business, 320, "clustered", false,
            [new("ActivityId", "Activity", false, MatrixKey.Enabled, true), new("ParticipantId", "Contact")], false),
        new("Lead", MatrixKind.Business, 150, "clustered", true,
            [new("AccountId", "Account", true, MatrixKey.Disabled), new("QualifiedContactId", "Contact", true, MatrixKey.Metadata), Author(MatrixKey.NameOnly)]),
        new("Opportunity", MatrixKind.Business, 170, "heap", true, [new("AccountId", "Account", true, MatrixKey.Enabled, true)]),
        new("SysOpportunityLog", MatrixKind.Log, 40, "clustered", true, [], Extra: "RecordId uniqueidentifier NULL"),
        new("IntegrationLog", MatrixKind.Log, 150, "by number", true, [new("AccountId", "Account")]),
        new("AccountCommunication", MatrixKind.Business, 260, "by number", true, [new("AccountId", "Account", false, MatrixKey.Enabled, true)]),
        new("AccountAddress", MatrixKind.Business, 140, "temporal", true, [new("AccountId", "Account")]),
        new("AccountOrganizationChart", MatrixKind.Business, 130, "clustered", true,
            [new("AccountId", "Account"), new("ParentId", "AccountOrganizationChart", false)]),
        new("Case", MatrixKind.Business, 80, "clustered", true, [new("AccountId", "Account"), new("ProblemId", "Problem")]),
        new("Problem", MatrixKind.Business, 80, "clustered", true, [new("CaseId", "Case"), new("ContactId", "Contact")]),
        new("Reminding", MatrixKind.Business, 200, "clustered", true,
            [new("EntityId", "Account", true, MatrixKey.NameOnly, false, "EntitySchemaName"), new("EntityId", "Order", true, MatrixKey.NameOnly, false, "EntitySchemaName"), new("EntityId", "Contact", true, MatrixKey.NameOnly, false, "EntitySchemaName"), new("ContactId", "Contact")],
            Extra: "EntitySchemaName nvarchar(50) NULL"),
        new("ContactCareer", MatrixKind.Business, 110, "twins", true, [new("ContactId", "Contact"), new("AccountId", "Account")]),
        new("ContactInFolder", MatrixKind.Business, 110, "no id", false, [new("ContactId", "Contact", true, MatrixKey.Enabled, true), new("AccountId", "Account")]),
        new("SysAccountRight", MatrixKind.Rights, 220, "clustered", true,
            [new("RecordId", "Account", true, MatrixKey.Enabled, true), new("SysAdminUnitId", "SysAdminUnit")], false),
        new("SysContactRight", MatrixKind.Rights, 300, "clustered", true,
            [new("RecordId", "Contact", false, MatrixKey.Enabled, true), new("SysAdminUnitId", "SysAdminUnit", false)], false),
        new("SysProcessData", MatrixKind.State, 120, "clustered", false, []),
        new("ImportTrace", MatrixKind.Business, 40, "clustered", true, [])
    ];

    public static readonly IReadOnlyDictionary<string, MatrixTable> ByName = Tables.ToDictionary(table => table.Name);

    public static Guid IdOf(string table, int number)
    {
        return new Guid(MD5.HashData(Encoding.UTF8.GetBytes(table + "#" + number)));
    }

    public static Dictionary<string, List<MatrixRow>> Rows(MatrixRowsBeside beside)
    {
        var random = new Random(20261217);
        var rows = new Dictionary<string, List<MatrixRow>>();
        foreach (var table in Tables)
        {
            rows[table.Name] = Enumerable.Range(1, table.Rows).Select(number => Row(table, number, random)).ToList();
        }

        Arrange(rows);
        ArrangeRareRows(rows, beside);
        foreach (var table in Tables.Where(table => table.HasCreatedOn))
        {
            PartEqualDatesWhereTheNewestRowsEnd(rows[table.Name]);
        }

        if (beside.HasFlag(MatrixRowsBeside.Contracts))
        {
            rows["Contract"].AddRange(Enumerable.Range(1, 6).Select(number => new MatrixRow
            {
                Number = number,
                Id = IdOf("Contract", number),
                Name = "row " + number,
                CreatedOn = Border.AddDays(100 + number),
                Links = { ["OrderId"] = IdOf("Order", number * 2), ["AccountId"] = IdOf("Account", 3) }
            }));
        }

        return rows;
    }

    private static MatrixRow Row(MatrixTable table, int number, Random random)
    {
        var row = new MatrixRow
        {
            Number = number,
            Id = table.HasId ? IdOf(table.Name, number) : null,
            Name = table.HasContent ? "row " + number : null,
            CreatedOn = !table.HasCreatedOn || random.Next(12) == 0 ? null : Border.AddDays(random.Next(-120, 121) * 3)
        };
        foreach (var link in table.Links)
        {
            if (link.KindColumn is not null)
            {
                continue;
            }

            int roll = random.Next(100);
            bool mayDangle = link.Key is MatrixKey.Disabled or MatrixKey.Metadata or MatrixKey.NameOnly or MatrixKey.Untrusted;
            row.Links[link.Column] = roll < 20 && link.Nullable
                ? null
                : roll < 26 && mayDangle
                    ? IdOf("gone", random.Next(1000))
                    : IdOf(link.Parent, 1 + random.Next(ByName[link.Parent].Rows));
        }

        switch (table.Name)
        {
            case "Reminding":
                string[] kinds = ["Account", "Order", "Contact"];
                string kind = kinds[random.Next(3)];
                row.Extra["EntitySchemaName"] = kind;
                string target = random.Next(8) == 0 ? "Account" : kind;
                row.Links["EntityId"] = random.Next(20) == 0 ? IdOf("gone", number) : IdOf(target, 1 + random.Next(ByName[target].Rows));
                break;
            case "SysAdminUnit":
                row.Extra["SysAdminUnitTypeValue"] = number switch { <= 42 => 4, <= 46 => 5, <= 48 => 7, _ => number % 4 };
                break;
            case "SysUserInRole":
                row.Links["SysUserId"] = IdOf("SysAdminUnit", 1 + random.Next(42));
                row.Links["SysRoleId"] = IdOf("SysAdminUnit", 49 + random.Next(12));
                break;
            case "SysSettingsValue":
                row.Extra["SysSettingsId"] = IdOf("SysSettings", 2);
                row.Extra["TextValue"] = "value " + number;
                break;
            case "SysImage":
                row.Extra["HasRef"] = true;
                row.Extra["Data"] = new byte[] { 1, 2, 3 };
                break;
        }

        return row;
    }

    private static void PartEqualDatesWhereTheNewestRowsEnd(List<MatrixRow> rows)
    {
        foreach (int count in new[] { 2, 3, 4, 5, 6, 8, 10, 12, 13, 20, 25, 30, 40, 50, 60, 90, 100, 110, 140, 250 })
        {
            var dated = rows.Where(row => row.CreatedOn is not null).OrderByDescending(row => row.CreatedOn).ThenBy(row => row.Number).ToList();
            if (dated.Count <= count || dated[count - 1].CreatedOn != dated[count].CreatedOn)
            {
                continue;
            }

            var date = dated[count].CreatedOn;
            foreach (var row in dated.Take(count).Where(row => row.CreatedOn == date))
            {
                row.CreatedOn = date!.Value.AddMinutes(1);
            }
        }
    }

    private static void ArrangeRareRows(Dictionary<string, List<MatrixRow>> rows, MatrixRowsBeside beside)
    {
        foreach (var row in rows["Reminding"].Where(row => !beside.HasFlag(MatrixRowsBeside.RemindersOfOrders) && (string?)row.Extra["EntitySchemaName"] == "Order"))
        {
            row.Extra["EntitySchemaName"] = "Account";
        }

        foreach (var row in rows["ContactInFolder"].Where(_ => !beside.HasFlag(MatrixRowsBeside.SecondLinksOfATableWithoutId)))
        {
            row.Links["AccountId"] = null;
        }

        foreach (var row in rows["ContactCareer"].Where(row => row.Id is null && !beside.HasFlag(MatrixRowsBeside.EmptyIdentifiers)))
        {
            row.Id = IdOf("ContactCareer", row.Number);
        }
    }

    private static void Arrange(Dictionary<string, List<MatrixRow>> rows)
    {
        var account = rows["Account"];
        foreach (var row in account)
        {
            row.CreatedOn = Border.AddDays((row.Number - 8) * 20);
            row.Links["TypeId"] = IdOf("AccountType", 1 + row.Number % 2);
        }

        account[0].Links["TypeId"] = OwnCompanyType;
        rows["AccountType"][2].Id = OwnCompanyType;
        account[0].Links["ParentId"] = null;
        account[1].Links["ParentId"] = null;
        account[0].CreatedOn = Border.AddDays(-400);
        account[4].CreatedOn = null;
        account[9].CreatedOn = account[8].CreatedOn;
        account[2].Links["ParentId"] = account[10].Id;

        var contact = rows["Contact"];
        contact[0].Id = SupervisorContact;
        contact[0].Links["AccountId"] = account[0].Id;
        contact[0].Links["CreatedById"] = SupervisorContact;

        var unit = rows["SysAdminUnit"];
        unit[0].Id = SupervisorUser;
        unit[0].Name = "Supervisor";
        unit[0].Links["ContactId"] = SupervisorContact;
        unit[59].Id = AllEmployees;
        foreach (var row in unit.Where(row => (int)row.Extra["SysAdminUnitTypeValue"]! < 4))
        {
            row.Links["LDAPElementId"] = null;
        }

        foreach (var table in Tables)
        {
            foreach (var row in rows[table.Name])
            {
                foreach (var link in table.Links)
                {
                    var value = row.Links[link.Column];
                    if (value == IdOf("Contact", 1))
                    {
                        row.Links[link.Column] = SupervisorContact;
                    }
                    else if (value == IdOf("SysAdminUnit", 1))
                    {
                        row.Links[link.Column] = SupervisorUser;
                    }
                    else if (value == IdOf("SysAdminUnit", 60))
                    {
                        row.Links[link.Column] = AllEmployees;
                    }
                    else if (value == IdOf("AccountType", 3))
                    {
                        row.Links[link.Column] = OwnCompanyType;
                    }
                }
            }
        }

        var settings = rows["SysSettingsValue"][0];
        settings.Links["SysAdminUnitId"] = AllEmployees;
        settings.Extra["SysSettingsId"] = IdOf("SysSettings", 1);
        settings.Extra["TextValue"] = "8.1.5";

        var photoOwners = contact.Where(row => row.Links["PhotoId"] is not null).Select(row => row.Links["PhotoId"]).ToHashSet();
        foreach (var row in account.Where(row => !photoOwners.Contains(row.Links["LogoId"])))
        {
            row.Links["LogoId"] = contact[row.Number].Links["PhotoId"];
        }

        var chart = rows["AccountOrganizationChart"];
        foreach (var row in chart)
        {
            row.Links["ParentId"] = row.Number switch
            {
                <= 6 => row.Id,
                7 => chart[7].Id,
                8 => chart[6].Id,
                _ => chart[(row.Number - 1) / 3].Id
            };
        }

        foreach (var row in chart.Where(row => row.Number is > 8 and < 30))
        {
            row.Links["AccountId"] ??= account[5].Id;
        }

        var cases = rows["Case"];
        var problems = rows["Problem"];
        for (int index = 0; index < 8; index++)
        {
            cases[index].Links["ProblemId"] = problems[index].Id;
            problems[index].Links["CaseId"] = cases[index].Id;
            problems[index].Links["ContactId"] = null;
            cases[index].Links["AccountId"] = index % 2 == 0 ? null : account[index].Id;
        }

        var career = rows["ContactCareer"];
        for (int index = 0; index < 20; index += 2)
        {
            career[index + 1].Id = career[index].Id;
        }

        for (int index = 20; index < 26; index++)
        {
            career[index].Id = null;
            career[index].Links["AccountId"] = null;
        }

        foreach (var row in rows["SysAccountRight"].Where(row => row.Links["RecordId"] is null))
        {
            row.Links["SysAdminUnitId"] = row.Number % 2 == 0 ? SupervisorUser : AllEmployees;
        }
    }
}

internal sealed class MatrixDatabase : IAsyncDisposable
{
    private static readonly string[] Helpers = ["SysSchema", "SysEntitySchemaReference", "SysPackage", "SysPackageSchemaData", "SysSettings"];

    private readonly SqlConnection _connection;

    private MatrixDatabase(string connectionString)
    {
        ConnectionString = connectionString;
        _connection = new SqlConnection(connectionString);
    }

    public string ConnectionString { get; }

    public static async Task<MatrixDatabase> OpenAsync()
    {
        await using (var guarded = await CleanupIntegrationDatabase.CreateAsync())
        {
            Assert.Contains("cleanuptests", new SqlConnectionStringBuilder(guarded.ConnectionString).InitialCatalog, StringComparison.OrdinalIgnoreCase);
        }

        var db = new MatrixDatabase(Environment.GetEnvironmentVariable("CH_CLEANUP_TEST_CONNECTION")!);
        await db._connection.OpenAsync();
        return db;
    }

    public async Task FillAsync(Dictionary<string, List<MatrixRow>> rows, string? extraSql = null)
    {
        await DropAsync();
        await SqlAsync("IF SCHEMA_ID('history') IS NULL EXEC('CREATE SCHEMA history')");
        await SqlAsync(HelperTables());
        foreach (var table in MatrixSchema.Tables)
        {
            await SqlAsync(CreateTable(table));
            await CopyAsync(table, rows[table.Name]);
        }

        var keys = new StringBuilder();
        foreach (var table in MatrixSchema.Tables)
        {
            foreach (var link in table.Links.Where(link => link.Key is not (MatrixKey.Metadata or MatrixKey.NameOnly)))
            {
                string name = $"FK{table.Name}{link.Column}";
                string check = link.Key is MatrixKey.Untrusted or MatrixKey.Disabled ? "WITH NOCHECK " : "WITH CHECK ";
                keys.AppendLine($"ALTER TABLE [{table.Name}] {check}ADD CONSTRAINT [{name}] FOREIGN KEY ([{link.Column}]) REFERENCES [{link.Parent}] ([Id]){(link.Key == MatrixKey.Cascade ? " ON DELETE CASCADE" : string.Empty)};");
                if (link.Key == MatrixKey.Disabled)
                {
                    keys.AppendLine($"ALTER TABLE [{table.Name}] NOCHECK CONSTRAINT [{name}];");
                }
            }

            foreach (var link in table.Links.Where(link => link.Indexed))
            {
                keys.AppendLine($"CREATE INDEX [IX{table.Name}{link.Column}] ON [{table.Name}] ([{link.Column}]);");
            }
        }

        await SqlAsync(keys.ToString());
        await SqlAsync("""
            CREATE TRIGGER [TRContactAD] ON [Contact] AFTER DELETE AS
            BEGIN
                SET NOCOUNT ON;
                DELETE FROM [SysImage] WHERE [Id] IN (SELECT [DELETED].[PhotoId] FROM [DELETED]);
            END
            """);
        await SqlAsync("""
            CREATE TRIGGER [TROpportunityAD] ON [Opportunity] AFTER DELETE AS
            BEGIN
                SET NOCOUNT ON;
                INSERT INTO [SysOpportunityLog] ([Id], [Number], [Name], [CreatedOn], [RecordId]) SELECT NEWID(), -1, N'deleted', '20230101', [Id] FROM [DELETED];
                INSERT INTO [IntegrationLog] ([Id], [Number], [Name], [CreatedOn]) SELECT NEWID(), -1, N'deleted', '20230101' FROM [DELETED];
            END
            """);
        await SqlAsync("""
            CREATE TRIGGER [TRAccountCommunicationID] ON [AccountCommunication] INSTEAD OF DELETE AS
            BEGIN
                SET NOCOUNT ON;
                DELETE FROM [AccountCommunication] WHERE [Id] IN (SELECT [Id] FROM [DELETED]);
            END
            """);
        if (extraSql is not null)
        {
            await SqlAsync(extraSql);
        }
    }

    public async Task<Dictionary<string, Dictionary<int, MatrixRow>>> ReadAsync()
    {
        var found = new Dictionary<string, Dictionary<int, MatrixRow>>();
        foreach (var table in MatrixSchema.Tables)
        {
            var columns = table.Links.Select(link => link.Column).Distinct().ToList();
            string sql = $"SELECT Number, {(table.HasId ? "Id" : "CONVERT(uniqueidentifier, NULL)")}, {(table.HasCreatedOn ? "CreatedOn" : "CONVERT(datetime2, NULL)")}, {(table.HasContent ? "Name" : "CONVERT(nvarchar(50), NULL)")}"
                + string.Concat(columns.Select(column => $", [{column}]")) + $" FROM [{table.Name}] WHERE Number > 0";
            await using var command = new SqlCommand(sql, _connection);
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new Dictionary<int, MatrixRow>();
            while (await reader.ReadAsync())
            {
                var row = new MatrixRow
                {
                    Number = reader.GetInt32(0),
                    Id = reader.IsDBNull(1) ? null : reader.GetGuid(1),
                    CreatedOn = reader.IsDBNull(2) ? null : reader.GetDateTime(2),
                    Name = reader.IsDBNull(3) ? null : reader.GetString(3)
                };
                for (int index = 0; index < columns.Count; index++)
                {
                    row.Links[columns[index]] = reader.IsDBNull(4 + index) ? null : reader.GetGuid(4 + index);
                }

                rows.Add(row.Number, row);
            }

            found[table.Name] = rows;
        }

        return found;
    }

    public async Task<IReadOnlyList<string>> SchemaAsync()
    {
        const string sql = """
            SELECT CONCAT('key ', k.name, ' ', OBJECT_NAME(k.parent_object_id), ' -> ', OBJECT_NAME(k.referenced_object_id), ' ', k.delete_referential_action_desc, ' ', k.update_referential_action_desc, ' disabled ', k.is_disabled, ' untrusted ', k.is_not_trusted) COLLATE DATABASE_DEFAULT FROM sys.foreign_keys k
            UNION ALL SELECT CONCAT('trigger ', t.name, ' disabled ', t.is_disabled, ' ', CHECKSUM(OBJECT_DEFINITION(t.object_id))) COLLATE DATABASE_DEFAULT FROM sys.triggers t WHERE t.parent_class = 1
            UNION ALL SELECT CONCAT('index ', OBJECT_NAME(i.object_id), '.', i.name, ' ', i.type_desc, ' unique ', i.is_unique, ' disabled ', i.is_disabled, ' ', i.filter_definition) COLLATE DATABASE_DEFAULT FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id WHERE t.name NOT LIKE '[_]ch[_]%'
            UNION ALL SELECT CONCAT('column ', t.name, '.', c.name, ' ', TYPE_NAME(c.user_type_id), ' ', c.max_length, ' null ', c.is_nullable, ' identity ', c.is_identity) COLLATE DATABASE_DEFAULT FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id WHERE t.name NOT LIKE '[_]ch[_]%'
            UNION ALL SELECT CONCAT('table ', t.name, ' ', t.temporal_type_desc) COLLATE DATABASE_DEFAULT FROM sys.tables t WHERE t.name NOT LIKE '[_]ch[_]%'
            ORDER BY 1
            """;
        return await TextsAsync(sql);
    }

    public async Task<IReadOnlyList<string>> TextsAsync(string sql)
    {
        var lines = new List<string>();
        await using var command = new SqlCommand(sql, _connection);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }

        return lines;
    }

    public async Task<int> NumberAsync(string sql)
    {
        await using var command = new SqlCommand(sql, _connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    public async Task<int> ReadNextNumberAsync()
    {
        return await NumberAsync("""
            SET NOCOUNT ON;
            DECLARE @next int;
            BEGIN TRANSACTION;
            ALTER TABLE [OrderProduct] NOCHECK CONSTRAINT ALL;
            INSERT INTO [OrderProduct] ([Number], [Id], [OrderId]) VALUES (-1, NEWID(), NEWID());
            SET @next = SCOPE_IDENTITY();
            ROLLBACK TRANSACTION;
            SELECT @next;
            """);
    }

    public async Task SqlAsync(string sql)
    {
        await using var command = new SqlCommand(sql, _connection) { CommandTimeout = 60 };
        await command.ExecuteNonQueryAsync();
    }

    public async Task<(SchemaIntrospectionResult Introspection, CleanupPlan Plan)> PlanAsync(CleanupProfile profile)
    {
        var introspection = await new MsSqlSchemaIntrospector(new CleanupProfileStore(), new MsSqlCreatioProductRepository()).IntrospectAsync(ConnectionString, null, CancellationToken.None);
        return (introspection, new CleanupPlanner().BuildPlan(introspection, new CleanupClassifier().Classify(introspection), profile, null));
    }

    public static ICleanupExecutor Executor(ICleanupWorkingSetRepository? sets = null, ICleanupJournalRepository? journal = null, ICleanupSchemaRepository? schema = null, ICleanupMaintenanceRepository? maintenance = null)
    {
        var settings = new Mock<IAppSettingsManager>();
        settings.Setup(manager => manager.Load()).Returns(new AppSettings { OrphanProbeLanes = 1, CleanupBatchSize = 100, SuspendUpdateTriggersOnRepoint = true });
        return new CleanupExecutor(settings.Object, journal ?? new MsSqlCleanupJournalRepository(), schema ?? new MsSqlCleanupSchemaRepository(), new MsSqlCleanupSessionFactory(),
            sets ?? new MsSqlCleanupWorkingSetRepository(), new MsSqlCleanupDataRepository(), new MsSqlCleanupDbErrors(), maintenance ?? new MsSqlCleanupMaintenanceRepository());
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection.State == System.Data.ConnectionState.Open)
        {
            await DropAsync();
            await SqlAsync("IF SCHEMA_ID('history') IS NOT NULL DROP SCHEMA history");
        }

        await _connection.DisposeAsync();
    }

    private async Task DropAsync()
    {
        string own = string.Join(", ", MatrixSchema.Tables.Select(table => table.Name).Concat(Helpers).Append("AccountAddressHistory").Select(name => $"'{name}'"));
        await SqlAsync($"""
            IF OBJECT_ID('AccountAddress') IS NOT NULL AND OBJECTPROPERTY(OBJECT_ID('AccountAddress'), 'TableTemporalType') = 2
            BEGIN
                ALTER TABLE [AccountAddress] SET (SYSTEM_VERSIONING = OFF);
            END
            DECLARE @sql nvarchar(max) = N'';
            SELECT @sql += N'ALTER TABLE ' + QUOTENAME(OBJECT_NAME(parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(name) + N';' FROM sys.foreign_keys;
            SELECT @sql += N'DROP TABLE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) + N';'
            FROM sys.tables WHERE is_ms_shipped = 0 AND (name LIKE '[_]ch[_]%' OR name IN ({own}));
            EXEC sp_executesql @sql;
            """);
    }

    private static string CreateTable(MatrixTable table)
    {
        var columns = new List<string> { "[Number] int NOT NULL" };
        if (table.HasId)
        {
            columns.Add(table.Shape == "twins" ? "[Id] uniqueidentifier NULL" : "[Id] uniqueidentifier NOT NULL");
        }

        if (table.HasContent)
        {
            columns.Add("[Name] nvarchar(50) NULL");
        }

        if (table.HasCreatedOn)
        {
            columns.Add("[CreatedOn] datetime2 NULL");
        }

        columns.AddRange(table.Links.DistinctBy(link => link.Column).Select(link => $"[{link.Column}] uniqueidentifier {(link.Nullable ? "NULL" : "NOT NULL")}"));
        if (table.Extra.Length > 0)
        {
            columns.Add(table.Extra);
        }

        string primary = $"CONSTRAINT [PK{table.Name}] PRIMARY KEY";
        string after = string.Empty;
        switch (table.Shape)
        {
            case "clustered":
                columns.Add(primary + " CLUSTERED ([Id])");
                break;
            case "heap":
                columns.Add(primary + " NONCLUSTERED ([Id])");
                break;
            case "by date":
                columns.Add(primary + " NONCLUSTERED ([Id])");
                after = $"CREATE CLUSTERED INDEX [CX{table.Name}] ON [{table.Name}] ([CreatedOn]);";
                break;
            case "by number":
                columns.Add(primary + " NONCLUSTERED ([Id])");
                after = $"CREATE CLUSTERED INDEX [CX{table.Name}] ON [{table.Name}] ([Number]);";
                break;
            case "identity":
                columns.Add("[Position] int IDENTITY(1, 1) NOT NULL");
                columns.Add(primary + " CLUSTERED ([Id])");
                break;
            case "temporal":
                columns.Add("[ValidFrom] datetime2 GENERATED ALWAYS AS ROW START HIDDEN NOT NULL, [ValidTo] datetime2 GENERATED ALWAYS AS ROW END HIDDEN NOT NULL, PERIOD FOR SYSTEM_TIME ([ValidFrom], [ValidTo])");
                columns.Add(primary + " CLUSTERED ([Id])");
                return $"CREATE TABLE [{table.Name}] ({string.Join(", ", columns)}) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = history.[{table.Name}History]));";
            case "twins":
                after = $"CREATE CLUSTERED INDEX [CX{table.Name}] ON [{table.Name}] ([Id]);";
                break;
        }

        return $"CREATE TABLE [{table.Name}] ({string.Join(", ", columns)});" + after;
    }

    private async Task CopyAsync(MatrixTable table, List<MatrixRow> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        using var data = new DataTable();
        data.Columns.Add("Number", typeof(int));
        if (table.HasId)
        {
            data.Columns.Add("Id", typeof(Guid));
        }

        if (table.HasContent)
        {
            data.Columns.Add("Name", typeof(string));
        }

        if (table.HasCreatedOn)
        {
            data.Columns.Add("CreatedOn", typeof(DateTime));
        }

        foreach (var column in table.Links.Select(link => link.Column).Distinct())
        {
            data.Columns.Add(column, typeof(Guid));
        }

        foreach (var pair in rows.SelectMany(row => row.Extra).DistinctBy(pair => pair.Key))
        {
            data.Columns.Add(pair.Key, pair.Value!.GetType());
        }

        foreach (var row in rows)
        {
            var values = data.NewRow();
            foreach (DataColumn column in data.Columns)
            {
                values[column] = column.ColumnName switch
                {
                    "Number" => row.Number,
                    "Id" => row.Id,
                    "Name" => row.Name,
                    "CreatedOn" => row.CreatedOn,
                    _ => row.Links.TryGetValue(column.ColumnName, out var link) ? link : row.Extra.GetValueOrDefault(column.ColumnName)
                } ?? (object)DBNull.Value;
            }

            data.Rows.Add(values);
        }

        using var copy = new SqlBulkCopy(_connection) { DestinationTableName = $"[{table.Name}]" };
        foreach (DataColumn column in data.Columns)
        {
            copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        }

        await copy.WriteToServerAsync(data);
    }

    private static string HelperTables()
    {
        var sql = new StringBuilder("""
            CREATE TABLE [SysSchema] ([Id] uniqueidentifier NOT NULL CONSTRAINT [PKSysSchema] PRIMARY KEY, [UId] uniqueidentifier NOT NULL, [Name] nvarchar(250) NOT NULL, [ParentId] uniqueidentifier NULL, [ManagerName] nvarchar(250) NOT NULL);
            CREATE TABLE [SysEntitySchemaReference] ([Id] uniqueidentifier NOT NULL CONSTRAINT [PKSysEntitySchemaReference] PRIMARY KEY, [SysSchemaId] uniqueidentifier NOT NULL, [ColumnName] nvarchar(250) NOT NULL, [ReferenceSchemaId] uniqueidentifier NOT NULL);
            CREATE TABLE [SysPackage] ([Id] uniqueidentifier NOT NULL CONSTRAINT [PKSysPackage] PRIMARY KEY, [Name] nvarchar(250) NOT NULL);
            CREATE TABLE [SysPackageSchemaData] ([Id] uniqueidentifier NOT NULL CONSTRAINT [PKSysPackageSchemaData] PRIMARY KEY, [SysSchemaId] uniqueidentifier NOT NULL);
            CREATE TABLE [SysSettings] ([Id] uniqueidentifier NOT NULL CONSTRAINT [PKSysSettings] PRIMARY KEY, [Code] nvarchar(250) NOT NULL);
            INSERT INTO [SysPackage] VALUES (NEWID(), 'MarketingSoftkey'), (NEWID(), 'SalesEnterprise'), (NEWID(), 'CustomerCenterSoftkey');

            """);
        sql.AppendLine($"INSERT INTO [SysSettings] VALUES ('{MatrixSchema.IdOf("SysSettings", 1)}', 'ConfigurationVersion'), ('{MatrixSchema.IdOf("SysSettings", 2)}', 'PersonalValue');");
        Guid lookup = MatrixSchema.IdOf("SysSchema:BaseLookup", 0);
        sql.AppendLine($"INSERT INTO [SysSchema] VALUES ('{lookup}', NEWID(), 'BaseLookup', NULL, 'EntitySchemaManager');");
        foreach (var table in MatrixSchema.Tables)
        {
            string parent = table.Kind == MatrixKind.Lookup ? $"'{lookup}'" : "NULL";
            sql.AppendLine($"INSERT INTO [SysSchema] VALUES ('{MatrixSchema.IdOf("SysSchema:" + table.Name, 0)}', NEWID(), '{table.Name}', {parent}, 'EntitySchemaManager');");
            foreach (var link in table.Links.Where(link => link.Key == MatrixKey.Metadata))
            {
                sql.AppendLine($"INSERT INTO [SysEntitySchemaReference] VALUES (NEWID(), '{MatrixSchema.IdOf("SysSchema:" + table.Name, 0)}', '{link.Column[..^2]}', '{MatrixSchema.IdOf("SysSchema:" + link.Parent, 0)}');");
            }
        }

        return sql.ToString();
    }
}
