using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class MsSqlCleanupKeepResolver : ICleanupKeepResolver
{
    private const int MaxUsersNamedByConfigurationPointer = 20;

    private static readonly string[] PlatformUserNames = { "Supervisor", "SysPortalConnection", "Mandrill" };

    private static readonly string[] ExcludedPointerSuffixes = { "Visa", "Right", "Lcz", "Log", "History" };

    private const string SupervisorUserId = "7F3B869F-34F3-4F20-AB4D-7480A5FDF647";
    private const string SupervisorContactId = "410006E1-CA4E-4502-A9EC-E54D922D2C00";
    private const string MandrillUserId = "8AB1343F-CB58-49C7-95A2-058B5F60ACD3";
    private const string MandrillContactId = "5266908C-F3D1-4C5C-9097-F0DFBDBF900B";

    private static readonly string[] PerUserLinkTables =
    {
        "SysAdminUnitInRole",
        "AdminUnitFeatureState",
        "SysAdminUnitInWorkplace",
        "SysAdminUnitGrantedRight",
        "SysAdminOperationGrantee",
        "SysUserInRole",
        "FolderFavorite",
        "SysProfileData",
        "SysUserSession",
        "MultiDeleteQueue"
    };

    public async Task<IReadOnlyList<CleanupKeepEntry>> SearchRecordsAsync(
        string connectionString,
        string table,
        string term,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(table))
        {
            return Array.Empty<CleanupKeepEntry>();
        }

        var builder = new SqlConnectionStringBuilder(MsSqlConnectionStrings.Normalize(connectionString));

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        string? titleColumn = await ReadTitleColumnAsync(connection, table, cancellationToken);
        if (titleColumn is null)
        {
            return Array.Empty<CleanupKeepEntry>();
        }

        int take = limit < 1 ? 50 : limit;
        int skip = offset < 0 ? 0 : offset;
        string filter = string.IsNullOrWhiteSpace(term)
            ? string.Empty
            : $"WHERE t.{Quote(titleColumn)} LIKE @term";
        string sql = $@"
SELECT t.Id, CONVERT(nvarchar(400), t.{Quote(titleColumn)}) AS Title
FROM {Quote(table)} t
{filter}
ORDER BY t.{Quote(titleColumn)}, t.Id
OFFSET {skip} ROWS FETCH NEXT {take} ROWS ONLY";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        if (filter.Length > 0)
        {
            command.Parameters.AddWithValue("@term", "%" + term.Trim() + "%");
        }

        var found = new List<CleanupKeepEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetGuid(0);
            string name = reader.IsDBNull(1) ? id.ToString() : reader.GetString(1);
            found.Add(new CleanupKeepEntry(table, id, name, "the owner picked this record by hand"));
        }

        return found;
    }

    private static async Task<string?> ReadTitleColumnAsync(
        SqlConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT TOP 1 c.name
FROM sys.columns c
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE c.object_id = OBJECT_ID(@table)
  AND ty.name IN ('nvarchar', 'varchar', 'nchar', 'char')
  AND c.name NOT IN ('ProcessListeners')
ORDER BY CASE
    WHEN c.name = 'Name' THEN 1
    WHEN c.name = 'Title' THEN 2
    WHEN c.name = 'Caption' THEN 3
    WHEN c.name = 'Subject' THEN 4
    WHEN c.name = 'Code' THEN 5
    WHEN c.name LIKE '%Name' THEN 6
    WHEN c.name LIKE '%Number' THEN 7
    WHEN c.name LIKE '%Title' THEN 8
    WHEN c.name LIKE '%Subject' THEN 9
    WHEN c.name LIKE '%Code' THEN 10
    ELSE 11
  END, c.column_id";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("@table", table);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value as string;
    }

    public async Task<IReadOnlyList<CleanupKeepEntry>> ResolveAsync(
        string connectionString,
        SchemaIntrospectionResult introspection,
        IReadOnlyList<CleanupTableClassification> classes,
        CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(MsSqlConnectionStrings.Normalize(connectionString));

        var result = new List<CleanupKeepEntry>();
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        await AddAsync(connection, result, "SysAdminUnit", null,
            "SELECT u.Id, u.Name, 'the platform runs as this user and every product ships it with the same identifier' FROM SysAdminUnit u WHERE u.Id = '" + SupervisorUserId + "'",
            cancellationToken, true);
        await AddAsync(connection, result, "Contact", null,
            "SELECT c.Id, c.Name, 'the contact of the user the platform runs as, the same identifier in every product' FROM Contact c WHERE c.Id = '" + SupervisorContactId + "'",
            cancellationToken, true);

        string names = string.Join(", ", Array.ConvertAll(PlatformUserNames, n => "'" + n.Replace("'", "''") + "'"));

        await AddAsync(connection, result, "Contact", null, @"
SELECT DISTINCT c.Id, c.Name, 'named by system setting ' + st.Code
FROM Contact c
JOIN SysSettingsValue v ON v.GuidValue = c.Id
JOIN SysSettings st ON st.Id = v.SysSettingsId", cancellationToken);

        await AddAsync(connection, result, "Contact", null, @"
SELECT DISTINCT c.Id, c.Name + ' (user ' + u.Name + ')', 'the account named by system setting ' + st.Code
FROM Contact c
JOIN SysAdminUnit u ON u.ContactId = c.Id AND ISNULL(u.SynchronizeWithLDAP, 0) = 0
JOIN SysSettingsValue v ON v.GuidValue = u.Id
JOIN SysSettings st ON st.Id = v.SysSettingsId", cancellationToken);

        await AddAsync(connection, result, "Contact", "contact of a platform user listed in the resolver seed", $@"
SELECT DISTINCT c.Id, c.Name
FROM Contact c
JOIN SysAdminUnit u ON u.ContactId = c.Id
WHERE u.SysAdminUnitTypeValue IN (4, 5) AND u.Name IN ({names})", cancellationToken, true);

        await AddAsync(connection, result, "Contact", "contact of a service user the platform runs its services as", @"
SELECT DISTINCT c.Id, c.Name
FROM Contact c
JOIN SysAdminUnit u ON u.ContactId = c.Id
WHERE u.SysAdminUnitTypeValue = 7", cancellationToken, true);

        await AddAsync(connection, result, "SysAdminUnit", "service user the platform runs its services as", @"
SELECT u.Id, u.Name
FROM SysAdminUnit u
WHERE u.SysAdminUnitTypeValue = 7", cancellationToken, true);

        await AddAsync(connection, result, "Contact", null, @"
SELECT DISTINCT c.Id, c.Name + ' (user ' + u.Name + ')', 'owns personal values of settings: ' + STUFF((
    SELECT TOP 5 ', ' + st2.Code
    FROM SysSettingsValue v2
    JOIN SysSettings st2 ON st2.Id = v2.SysSettingsId
    WHERE v2.SysAdminUnitId = u.Id
    ORDER BY st2.Code
    FOR XML PATH('')), 1, 2, '')
FROM SysAdminUnit u
JOIN Contact c ON c.Id = u.ContactId
WHERE u.SysAdminUnitTypeValue IN (4, 5)
  AND ISNULL(u.SynchronizeWithLDAP, 0) = 0
  AND EXISTS (SELECT 1 FROM SysSettingsValue v3 WHERE v3.SysAdminUnitId = u.Id)
  AND EXISTS (
        SELECT 1 FROM SysSettingsValue v4
        JOIN SysSettings st4 ON st4.Id = v4.SysSettingsId
        WHERE v4.GuidValue = u.Id)", cancellationToken);

        await AddTechnicalUsersAsync(connection, result, introspection, classes, cancellationToken);

        await AddAsync(connection, result, "SysAdminUnit", null, $@"
SELECT DISTINCT u.Id, u.Name, 'platform user listed in the resolver seed'
FROM SysAdminUnit u
WHERE u.SysAdminUnitTypeValue IN (4, 5) AND u.Name IN ({names})", cancellationToken, true);

        await AddAsync(connection, result, "SysAdminUnit", null, @"
SELECT DISTINCT u.Id, u.Name, 'named by system setting ' + st.Code
FROM SysAdminUnit u
JOIN SysSettingsValue v ON v.GuidValue = u.Id
JOIN SysSettings st ON st.Id = v.SysSettingsId
WHERE u.SysAdminUnitTypeValue IN (4, 5)", cancellationToken);


        await AddAsync(connection, result, "Account", null, @"
SELECT DISTINCT a.Id, a.Name, 'account type is the one the platform ships as its own company'
FROM Account a
JOIN AccountType t ON t.Id = a.TypeId
WHERE t.Id = '57412FAD-53E6-DF11-971B-001D60E938C6'", cancellationToken);

        await AddAsync(connection, result, "Account", "account of a platform user", $@"
SELECT DISTINCT a.Id, a.Name
FROM Account a
JOIN SysAdminUnit u ON u.AccountId = a.Id
WHERE u.SysAdminUnitTypeValue IN (4, 5) AND u.Name IN ({names})", cancellationToken);

        await AddAsync(connection, result, "Account", null, @"
SELECT DISTINCT a.Id, a.Name, 'named by system setting ' + st.Code
FROM Account a
JOIN SysSettingsValue v ON v.GuidValue = a.Id
JOIN SysSettings st ON st.Id = v.SysSettingsId", cancellationToken);

        return CleanupKeepSurvival.Merge(result);
    }

    private static async Task AddTechnicalUsersAsync(
        SqlConnection connection,
        List<CleanupKeepEntry> result,
        SchemaIntrospectionResult introspection,
        IReadOnlyList<CleanupTableClassification> classes,
        CancellationToken cancellationToken)
    {
        var classByTable = classes.ToDictionary(c => c.Table, c => c, StringComparer.OrdinalIgnoreCase);
        var pointers = introspection.ForeignKeys
            .Where(fk => string.Equals(fk.ReferencedTable, "SysAdminUnit", StringComparison.OrdinalIgnoreCase))
            .Where(fk => !fk.IsDisabled)
            .Where(fk => !PerUserLinkTables.Contains(fk.ParentTable, StringComparer.OrdinalIgnoreCase))
            .Where(fk => !ExcludedPointerSuffixes.Any(suffix => fk.ParentTable.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            .Where(fk => classByTable.TryGetValue(fk.ParentTable, out var cls)
                && cls.Class is CleanupTableClass.Config or CleanupTableClass.Platform
                && cls.Rule is not ("rights" or "localization"))
            .GroupBy(fk => fk.ParentTable + "." + fk.ParentColumn, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        foreach (var pointer in pointers)
        {
            string countSql = $@"
SELECT COUNT(DISTINCT x.{Quote(pointer.ParentColumn)})
FROM {Quote(pointer.ParentTable)} x
JOIN SysAdminUnit u ON u.Id = x.{Quote(pointer.ParentColumn)} AND u.SysAdminUnitTypeValue IN (4, 5)";
            long named;
            await using (var probe = new SqlCommand(countSql, connection) { CommandTimeout = 0 })
            {
                named = Convert.ToInt64(await probe.ExecuteScalarAsync(cancellationToken));
            }

            if (named > MaxUsersNamedByConfigurationPointer)
            {
                continue;
            }

            string sql = $@"
SELECT DISTINCT c.Id, c.Name + ' (user ' + u.Name + ')'
FROM {Quote(pointer.ParentTable)} x
JOIN SysAdminUnit u ON u.Id = x.{Quote(pointer.ParentColumn)} AND u.SysAdminUnitTypeValue IN (4, 5) AND ISNULL(u.SynchronizeWithLDAP, 0) = 0
JOIN Contact c ON c.Id = u.ContactId";
            await AddAsync(connection, result, "Contact", "technical account named by configuration table " + pointer.ParentTable, sql, cancellationToken);
        }
    }

    private static async Task AddAsync(
        SqlConnection connection,
        List<CleanupKeepEntry> result,
        string table,
        string? reason,
        string sql,
        CancellationToken cancellationToken,
        bool mandatory = false)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetGuid(0);
            string name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            string why = reason ?? (reader.FieldCount > 2 && !reader.IsDBNull(2) ? reader.GetString(2) : "named by configuration");
            bool alwaysKept = mandatory
                || string.Equals(id.ToString(), SupervisorUserId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(id.ToString(), SupervisorContactId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(id.ToString(), MandrillUserId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(id.ToString(), MandrillContactId, StringComparison.OrdinalIgnoreCase);
            result.Add(new CleanupKeepEntry(table, id, name, why, true, alwaysKept));
        }
    }

    private static string Quote(string identifier)
    {
        return "[" + identifier.Replace("]", "]]") + "]";
    }
}
