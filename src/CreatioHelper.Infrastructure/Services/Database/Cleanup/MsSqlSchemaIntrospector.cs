using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using Microsoft.Data.SqlClient;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

public sealed class MsSqlSchemaIntrospector : IDbSchemaIntrospector
{
    private readonly ICleanupProfileStore _profiles;

    public MsSqlSchemaIntrospector(ICleanupProfileStore profiles)
    {
        _profiles = profiles;
    }

    private const int OrphanProbeLimit = 20;
    private static readonly string[] AuthorColumns = { "CreatedById", "ModifiedById" };
    private const string OwnContentSql = @"
SELECT DISTINCT t.name
FROM sys.tables t
JOIN sys.columns c ON c.object_id = t.object_id
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE t.is_ms_shipped = 0 AND SCHEMA_NAME(t.schema_id) = 'dbo' AND t.name NOT LIKE '[_]ch[_]%'
  AND c.name NOT IN ('Id', 'CreatedOn', 'CreatedById', 'ModifiedOn', 'ModifiedById', 'ProcessListeners')
  AND ty.name IN ('nvarchar', 'varchar', 'nchar', 'char', 'text', 'ntext', 'datetime', 'datetime2', 'date', 'varbinary', 'image')
ORDER BY t.name";

    private const string UniqueIdSql = @"
SELECT t.name
FROM sys.tables t
JOIN sys.indexes i ON i.object_id = t.object_id AND i.is_unique = 1
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN sys.columns c ON c.object_id = i.object_id AND c.column_id = ic.column_id
WHERE t.is_ms_shipped = 0 AND SCHEMA_NAME(t.schema_id) = 'dbo' AND t.name NOT LIKE '[_]ch[_]%' AND c.name = 'Id'
GROUP BY t.name, i.index_id
HAVING COUNT(*) = 1
ORDER BY t.name, i.index_id";

    private static readonly Regex IdentifierPattern = new("[A-Za-z_][A-Za-z0-9_]*", RegexOptions.Compiled);

    public async Task<SchemaIntrospectionResult> IntrospectAsync(string connectionString, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!connectionString.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
        {
            builder.TrustServerCertificate = true;
        }

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await ExecuteAsync(connection, "SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET CONCAT_NULL_YIELDS_NULL ON; SET ARITHABORT ON; SET NUMERIC_ROUNDABORT OFF;", cancellationToken);

        string serverVersion = connection.ServerVersion ?? "unknown";
        string fingerprint = Convert.ToString(await ScalarAsync(connection, CleanupFingerprint.Sql, cancellationToken)) ?? string.Empty;
        var lookups = await ReadLookupSchemasAsync(connection, cancellationToken);
        progress?.Report(4);
        var schemaTables = await ReadSchemaTableNamesAsync(connection, cancellationToken);
        progress?.Report(6);
        var moduleIdentifiers = await ReadModuleIdentifiersAsync(connection, cancellationToken);
        progress?.Report(12);
        var uniqueId = await ReadStringSetAsync(connection, UniqueIdSql, cancellationToken);
        progress?.Report(15);
        var ownContent = await ReadStringSetAsync(connection, OwnContentSql, cancellationToken);
        progress?.Report(18);
        var tables = await ReadTablesAsync(connection, schemaTables, lookups, moduleIdentifiers, uniqueId, ownContent, cancellationToken);
        progress?.Report(30);
        var sections = await ReadSectionsAsync(connection, cancellationToken);
        progress?.Report(33);
        var product = await ReadProductAsync(connection, cancellationToken);
        progress?.Report(35);
        var productProfile = _profiles.Resolve(product);
        var foreignKeys = await ReadForeignKeysAsync(connection, cancellationToken);
        progress?.Report(42);
        var triggers = await ReadTriggersAsync(connection, cancellationToken);
        progress?.Report(48);
        var guidColumns = await ReadGuidColumnsAsync(connection, foreignKeys, cancellationToken);
        progress?.Report(62);
        var schemaNameColumns = await ReadSchemaNameColumnsAsync(connection, cancellationToken);
        var introspectedTableNames = new HashSet<string>(tables.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
        var pairs = await ResolvePolymorphicTargetsAsync(connection, BuildPolymorphicPairs(guidColumns, schemaNameColumns), introspectedTableNames, progress, cancellationToken);
        progress?.Report(78);
        var resolved = ApplyPolymorphicResolution(guidColumns, pairs);
        var carriers = await ReadPersonalDataCarriersAsync(connection, foreignKeys, cancellationToken);
        progress?.Report(86);
        var sweep = await EstimateOrphanSweepAsync(connection, foreignKeys, cancellationToken);
        progress?.Report(92);
        var images = await ReadImageBreakdownAsync(connection, foreignKeys, cancellationToken);
        progress?.Report(96);

        var blobStores = await ReadBlobStoresAsync(connection, cancellationToken);
        progress?.Report(99);

        return new SchemaIntrospectionResult(
            connection.Database,
            serverVersion,
            DateTimeOffset.Now,
            fingerprint,
            product,
            productProfile,
            tables,
            sections,
            foreignKeys,
            triggers,
            resolved,
            pairs,
            carriers,
            sweep,
            images,
            blobStores);
    }

    private static async Task<CleanupProductInfo> ReadProductAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
DECLARE @allUsers uniqueidentifier = 'A29A3BA5-4B0D-DE11-9A51-005056C00008';
DECLARE @version nvarchar(250) = NULL, @culture nvarchar(250) = NULL, @product nvarchar(250) = NULL;
IF OBJECT_ID('SysSettingsValue') IS NOT NULL AND OBJECT_ID('SysSettings') IS NOT NULL
BEGIN
    SELECT @version = v.TextValue
    FROM SysSettingsValue v
    JOIN SysSettings s ON s.Id = v.SysSettingsId
    WHERE s.Code = 'ConfigurationVersion' AND v.SysAdminUnitId = @allUsers;

    IF OBJECT_ID('SysCulture') IS NOT NULL
    BEGIN
        SELECT @culture = c.Name
        FROM SysSettingsValue v
        JOIN SysSettings s ON s.Id = v.SysSettingsId
        JOIN SysCulture c ON c.Id = v.GuidValue
        WHERE s.Code = 'PrimaryCulture' AND v.SysAdminUnitId = @allUsers;
    END
END
IF OBJECT_ID('SysPackage') IS NOT NULL
BEGIN
    SELECT @product = CASE
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankOnboardingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankSalesSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'Lending%')
            THEN 'bank sales & bank customer journey & lending & marketing'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankOnboardingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankSalesSoftkey%')
            THEN 'bank sales & bank customer journey'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesEnterprise')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'ServiceEnterpriseSoftkey')
            THEN 'sales enterprise & marketing & service enterprise'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesEnterprise')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'CustomerCenterSoftkey')
            THEN 'sales enterprise & marketing & customer center'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesCommerce')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'CustomerCenterSoftkey')
            THEN 'sales commerce & marketing & customer center'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesTeam')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'CustomerCenterSoftkey')
            THEN 'sales team & marketing & customer center'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%')
            AND EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesTeam')
            THEN 'sales team & marketing'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesTeam') THEN 'sales team'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesCommerce') THEN 'sales commerce'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'SalesEnterprise') THEN 'sales enterprise'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'MarketingSoftkey%') THEN 'marketing'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'CustomerCenterSoftkey') THEN 'customer center'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name = 'ServiceEnterpriseSoftkey') THEN 'service enterprise'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'Studio%') THEN 'studio'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'Lending%') THEN 'lending'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankSalesSoftkey%') THEN 'bank sales'
        WHEN EXISTS(SELECT 1 FROM SysPackage WHERE Name LIKE 'BankOnboardingSoftkey%') THEN 'bank customer journey'
        ELSE NULL END;
END
SELECT @product, @version, @culture;";
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new CleanupProductInfo(string.Empty, string.Empty, string.Empty);
        }

        return new CleanupProductInfo(
            reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
            reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
            reader.IsDBNull(2) ? string.Empty : reader.GetString(2));
    }

    private static async Task<List<CleanupSectionInfo>> ReadSectionsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
IF OBJECT_ID('SysModule') IS NULL OR OBJECT_ID('SysModuleEntity') IS NULL OR OBJECT_ID('SysSchema') IS NULL
BEGIN
    SELECT CONVERT(nvarchar(128), NULL) AS TableName, CONVERT(nvarchar(250), NULL) AS Caption,
           CONVERT(int, 0) AS IsSystemModule, CONVERT(int, 0) AS Workplaces
    WHERE 1 = 0;
END
ELSE
BEGIN
    SELECT s.Name AS TableName,
           ISNULL(NULLIF(LTRIM(RTRIM(m.Caption)), ''), s.Name) AS Caption,
           CONVERT(int, ISNULL(m.IsSystem, 0)) AS IsSystemModule,
           CASE WHEN OBJECT_ID('SysModuleInWorkplace') IS NULL THEN 0
                ELSE (SELECT COUNT_BIG(*) FROM SysModuleInWorkplace w WHERE w.SysModuleId = m.Id) END AS Workplaces
    FROM SysModule m
    JOIN SysModuleEntity e ON e.Id = m.SysModuleEntityId
    JOIN SysSchema s ON s.UId = e.SysEntitySchemaUId AND s.ManagerName = 'EntitySchemaManager'
    ORDER BY s.Name, Caption, m.Id;
END";
        var captions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var registrations = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var workplaces = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var systemModule = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string table = reader.GetString(0);
            string caption = reader.IsDBNull(1) ? table : reader.GetString(1);
            bool isSystem = !reader.IsDBNull(2) && reader.GetInt32(2) != 0;
            int inWorkplaces = reader.IsDBNull(3) ? 0 : Convert.ToInt32(reader.GetValue(3));
            if (!captions.TryGetValue(table, out var list))
            {
                list = new List<string>();
                captions[table] = list;
                registrations[table] = 0;
                workplaces[table] = 0;
                systemModule[table] = false;
            }

            if (!list.Contains(caption, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(caption);
            }

            registrations[table]++;
            workplaces[table] += inWorkplaces;
            systemModule[table] = systemModule[table] || isSystem;
        }

        return captions
            .Select(pair => new CleanupSectionInfo(
                pair.Key,
                pair.Value.OrderByDescending(c => !string.Equals(c, pair.Key, StringComparison.OrdinalIgnoreCase))
                    .ThenBy(c => c, StringComparer.CurrentCulture)
                    .ToList(),
                registrations[pair.Key],
                workplaces[pair.Key],
                systemModule[pair.Key]))
            .OrderBy(section => section.Table, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<HashSet<string>> ReadModuleIdentifiersAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = "SELECT definition FROM sys.sql_modules WHERE definition IS NOT NULL";
        var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            foreach (var token in IdentifierPattern.Matches(reader.GetString(0)))
            {
                identifiers.Add(((Match)token).Value);
            }
        }
        return identifiers;
    }

    private static async Task<IReadOnlyList<string>> ReadBlobStoresAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT t.name
FROM sys.tables t
WHERE SCHEMA_NAME(t.schema_id) = 'dbo' AND t.name NOT LIKE '[_]ch[_]%'
  AND EXISTS (SELECT 1 FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
              WHERE c.object_id = t.object_id AND c.name = 'HasRef' AND ty.name = 'bit')
  AND EXISTS (SELECT 1 FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
              WHERE c.object_id = t.object_id AND c.name = 'Data' AND ty.name = 'varbinary')
  AND EXISTS (SELECT 1 FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
              WHERE c.object_id = t.object_id AND c.name = 'Id' AND ty.name = 'uniqueidentifier')
ORDER BY t.name";
        var result = new List<string>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetString(0));
        }
        return result;
    }

    private static async Task<SysImageBreakdown> ReadImageBreakdownAsync(
        SqlConnection connection,
        List<CleanupForeignKeyInfo> foreignKeys,
        CancellationToken cancellationToken)
    {
        if (await ScalarAsync(connection, "SELECT OBJECT_ID('SysImage')", cancellationToken) is null or DBNull)
        {
            return new SysImageBreakdown(0, 0, 0, 0);
        }

        long total = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT_BIG(*) FROM SysImage", cancellationToken));
        long bound = Convert.ToInt64(await ScalarAsync(
            connection,
            "SELECT COUNT_BIG(*) FROM SysPackageSchemaData d JOIN SysSchema s ON s.Id = d.SysSchemaId WHERE s.Name = 'SysImage'",
            cancellationToken));

        var sources = foreignKeys
            .Where(fk => string.Equals(fk.ReferencedTable, "SysImage", StringComparison.OrdinalIgnoreCase))
            .Where(fk => !fk.IsDisabled)
            .Select(fk => "SELECT " + Quote(fk.ParentColumn) + " AS Id FROM " + Quote(fk.ParentTable) + " WHERE " + Quote(fk.ParentColumn) + " IS NOT NULL")
            .ToList();
        if (sources.Count == 0)
        {
            return new SysImageBreakdown(total, bound, 0, total);
        }

        string unioned = string.Join(" UNION ALL ", sources);
        long referenced = Convert.ToInt64(await ScalarAsync(
            connection,
            "SELECT COUNT_BIG(*) FROM SysImage i WHERE EXISTS (SELECT 1 FROM (" + unioned + ") refs WHERE refs.Id = i.Id)",
            cancellationToken));
        return new SysImageBreakdown(total, bound, referenced, total - referenced);
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<HashSet<string>> ReadLookupSchemasAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
WITH lk AS (
    SELECT Id FROM SysSchema WHERE Name = 'BaseLookup'
    UNION ALL
    SELECT s.Id FROM SysSchema s JOIN lk ON s.ParentId = lk.Id
)
SELECT s.Name FROM SysSchema s JOIN lk ON lk.Id = s.Id ORDER BY s.Name, s.Id";
        return await ReadStringSetAsync(connection, sql, cancellationToken);
    }

    private static async Task<HashSet<string>> ReadSchemaTableNamesAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = "SELECT Name FROM SysSchema WHERE ManagerName = 'EntitySchemaManager' ORDER BY Name, Id";
        return await ReadStringSetAsync(connection, sql, cancellationToken);
    }

    private static async Task<HashSet<string>> ReadStringSetAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!reader.IsDBNull(0))
            {
                result.Add(reader.GetString(0));
            }
        }
        return result;
    }

    private static async Task<List<CleanupTableInfo>> ReadTablesAsync(
        SqlConnection connection,
        HashSet<string> schemaTables,
        HashSet<string> lookups,
        HashSet<string> moduleIdentifiers,
        HashSet<string> uniqueId,
        HashSet<string> ownContent,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT t.name,
       SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.row_count ELSE 0 END) AS rows_total,
       SUM(ps.reserved_page_count) * 8.0 / 1024.0 AS size_mb,
       MIN(t.create_date) AS created_on,
       MAX(CASE WHEN c.name = 'Id' AND ty.name = 'uniqueidentifier' THEN 1 ELSE 0 END) AS has_id
FROM sys.tables t
JOIN sys.dm_db_partition_stats ps ON ps.object_id = t.object_id
LEFT JOIN sys.columns c ON c.object_id = t.object_id AND c.name = 'Id'
LEFT JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE t.is_ms_shipped = 0 AND SCHEMA_NAME(t.schema_id) = 'dbo' AND t.name NOT LIKE '[_]ch[_]%' 
GROUP BY t.name
ORDER BY t.name";
        var result = new List<CleanupTableInfo>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string name = reader.GetString(0);
            result.Add(new CleanupTableInfo(
                name,
                reader.GetInt64(1),
                Math.Round(Convert.ToDouble(reader.GetDecimal(2)), 2),
                schemaTables.Contains(name),
                lookups.Contains(name),
                moduleIdentifiers.Contains(name),
                reader.GetInt32(4) == 1,
                uniqueId.Contains(name),
                ownContent.Contains(name),
                reader.GetDateTime(3)));
        }
        return result;
    }

    private static async Task<List<CleanupForeignKeyInfo>> ReadForeignKeysAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT fk.name,
       OBJECT_NAME(fk.parent_object_id),
       pc.name,
       OBJECT_NAME(fk.referenced_object_id),
       rc.name,
       fk.delete_referential_action_desc,
       fk.is_disabled,
       fk.is_not_trusted,
       pc.is_nullable,
       CASE WHEN fk.parent_object_id = fk.referenced_object_id THEN 1 ELSE 0 END
FROM sys.foreign_keys fk
JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
ORDER BY OBJECT_NAME(fk.parent_object_id), pc.name, OBJECT_NAME(fk.referenced_object_id), rc.name, fk.name";
        var result = new List<CleanupForeignKeyInfo>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new CleanupForeignKeyInfo(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetBoolean(6),
                reader.GetBoolean(7),
                reader.GetBoolean(8),
                reader.GetInt32(9) == 1));
        }
        return result;
    }

    private static async Task<List<CleanupTriggerInfo>> ReadTriggersAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT t.name,
       OBJECT_NAME(t.parent_id),
       t.is_instead_of_trigger,
       CONVERT(bit, OBJECTPROPERTY(t.object_id, 'ExecIsInsertTrigger')),
       CONVERT(bit, OBJECTPROPERTY(t.object_id, 'ExecIsUpdateTrigger')),
       CONVERT(bit, OBJECTPROPERTY(t.object_id, 'ExecIsDeleteTrigger')),
       t.is_disabled,
       ISNULL(m.definition, '')
FROM sys.triggers t
LEFT JOIN sys.sql_modules m ON m.object_id = t.object_id
WHERE t.parent_class = 1
ORDER BY OBJECT_NAME(t.parent_id), t.name";
        var result = new List<CleanupTriggerInfo>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new CleanupTriggerInfo(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetBoolean(2),
                reader.GetBoolean(3),
                reader.GetBoolean(4),
                reader.GetBoolean(5),
                reader.GetBoolean(6),
                reader.GetString(7)));
        }
        return result;
    }

    private static async Task<List<CleanupGuidColumnInfo>> ReadGuidColumnsAsync(
        SqlConnection connection,
        List<CleanupForeignKeyInfo> foreignKeys,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT t.name AS table_name,
       c.name AS column_name,
       c.is_nullable,
       MAX(CONVERT(nvarchar(128), target.Name)) AS reference_target
FROM sys.tables t
JOIN sys.columns c ON c.object_id = t.object_id
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
LEFT JOIN SysSchema owner ON owner.Name = t.name AND owner.ManagerName = 'EntitySchemaManager'
LEFT JOIN SysEntitySchemaReference r ON r.SysSchemaId = owner.Id AND (r.ColumnName = c.name OR r.ColumnName + 'Id' = c.name)
LEFT JOIN SysSchema target ON target.Id = r.ReferenceSchemaId
WHERE t.is_ms_shipped = 0 AND SCHEMA_NAME(t.schema_id) = 'dbo' AND t.name NOT LIKE '[_]ch[_]%'
  AND ty.name = 'uniqueidentifier'
  AND c.name <> 'Id'
GROUP BY t.name, c.name, c.is_nullable
ORDER BY t.name, c.name";

        var fkByColumn = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fk in foreignKeys)
        {
            fkByColumn[fk.ParentTable + "." + fk.ParentColumn] = fk.ReferencedTable;
        }

        var result = new List<CleanupGuidColumnInfo>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string table = reader.GetString(0);
            string column = reader.GetString(1);
            bool nullable = reader.GetBoolean(2);
            string? referenceTarget = reader.IsDBNull(3) ? null : reader.GetString(3);

            if (fkByColumn.TryGetValue(table + "." + column, out var fkTarget))
            {
                result.Add(new CleanupGuidColumnInfo(table, column, nullable, fkTarget, GuidColumnResolution.ForeignKey));
                continue;
            }

            if (referenceTarget is not null)
            {
                result.Add(new CleanupGuidColumnInfo(table, column, nullable, referenceTarget, GuidColumnResolution.SchemaReference));
                continue;
            }

            if (AuthorColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(new CleanupGuidColumnInfo(table, column, nullable, "Contact", GuidColumnResolution.AuthorConvention));
                continue;
            }

            result.Add(new CleanupGuidColumnInfo(table, column, nullable, null, GuidColumnResolution.Unresolved));
        }
        return result;
    }

    private static readonly string[] SchemaNameSuffixes = { "SchemaName", "EntityName", "ObjectName" };
    private static readonly string[] GenericRecordColumns = { "EntityId", "RecordId", "MasterRecordId" };

    private static async Task<List<SchemaNameColumn>> ReadSchemaNameColumnsAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT t.name AS table_name, c.name AS column_name
FROM sys.tables t
JOIN sys.columns c ON c.object_id = t.object_id
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE t.is_ms_shipped = 0 AND SCHEMA_NAME(t.schema_id) = 'dbo' AND t.name NOT LIKE '[_]ch[_]%'
  AND ty.name IN ('nvarchar', 'varchar')
  AND (c.name LIKE '%SchemaName' OR c.name LIKE '%EntityName' OR c.name LIKE '%ObjectName')
ORDER BY t.name, c.name";

        var result = new List<SchemaNameColumn>();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new SchemaNameColumn(reader.GetString(0), reader.GetString(1)));
        }
        return result;
    }

    private static List<CleanupPolymorphicPair> BuildPolymorphicPairs(
        List<CleanupGuidColumnInfo> guidColumns,
        List<SchemaNameColumn> schemaNameColumns)
    {
        var result = BuildUidPairs(guidColumns);
        result.AddRange(BuildNamePairs(guidColumns, schemaNameColumns));
        return result;
    }

    private static List<CleanupPolymorphicPair> BuildUidPairs(List<CleanupGuidColumnInfo> guidColumns)
    {
        const string suffix = "SchemaUId";
        var result = new List<CleanupPolymorphicPair>();
        foreach (var group in guidColumns.GroupBy(c => c.Table, StringComparer.OrdinalIgnoreCase))
        {
            var schemaColumns = group
                .Where(c => c.Column.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (schemaColumns.Count == 0)
            {
                continue;
            }

            var candidates = group
                .Where(c => c.Resolution == GuidColumnResolution.Unresolved)
                .Where(c => !c.Column.EndsWith("UId", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (candidates.Count == 0)
            {
                continue;
            }

            foreach (var schemaColumn in schemaColumns)
            {
                string prefix = schemaColumn.Column.Substring(0, schemaColumn.Column.Length - suffix.Length);
                var match = candidates.FirstOrDefault(c => string.Equals(c.Column, prefix + "Id", StringComparison.OrdinalIgnoreCase));
                if (match is null && prefix.Length > 0)
                {
                    match = candidates.FirstOrDefault(c => c.Column.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                }
                if (match is null && schemaColumns.Count == 1 && candidates.Count == 1)
                {
                    match = candidates[0];
                }
                if (match is not null)
                {
                    result.Add(new CleanupPolymorphicPair(group.Key, match.Column, schemaColumn.Column, new List<CleanupPolymorphicTarget>()));
                }
            }
        }
        return result;
    }

    private static List<CleanupPolymorphicPair> BuildNamePairs(
        List<CleanupGuidColumnInfo> guidColumns,
        List<SchemaNameColumn> schemaNameColumns)
    {
        var result = new List<CleanupPolymorphicPair>();
        var candidatesByTable = guidColumns
            .Where(c => c.Resolution == GuidColumnResolution.Unresolved)
            .Where(c => !c.Column.EndsWith("UId", StringComparison.OrdinalIgnoreCase))
            .GroupBy(c => c.Table, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var group in schemaNameColumns.GroupBy(c => c.Table, StringComparer.OrdinalIgnoreCase))
        {
            if (!candidatesByTable.TryGetValue(group.Key, out var candidates))
            {
                continue;
            }

            var discriminators = group.ToList();
            foreach (var discriminator in discriminators)
            {
                string? prefix = PrefixOfSchemaNameColumn(discriminator.Column);
                if (prefix is null)
                {
                    continue;
                }

                CleanupGuidColumnInfo? match = null;
                if (prefix.Length > 0)
                {
                    match = candidates.FirstOrDefault(c => string.Equals(c.Column, prefix + "Id", StringComparison.OrdinalIgnoreCase));
                }
                if (match is null && discriminators.Count == 1)
                {
                    match = candidates.FirstOrDefault(c => GenericRecordColumns.Contains(c.Column, StringComparer.OrdinalIgnoreCase));
                }
                if (match is not null)
                {
                    result.Add(new CleanupPolymorphicPair(group.Key, match.Column, discriminator.Column, new List<CleanupPolymorphicTarget>(), true));
                }
            }
        }
        return result;
    }

    private static string? PrefixOfSchemaNameColumn(string column)
    {
        foreach (var suffix in SchemaNameSuffixes)
        {
            if (column.Length >= suffix.Length && column.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return column.Substring(0, column.Length - suffix.Length);
            }
        }
        return null;
    }

    private static async Task<List<CleanupPolymorphicPair>> ResolvePolymorphicTargetsAsync(
        SqlConnection connection,
        List<CleanupPolymorphicPair> pairs,
        HashSet<string> tableNames,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var result = new List<CleanupPolymorphicPair>(pairs.Count);
        int done = 0;
        foreach (var pair in pairs)
        {
            done++;
            if (pairs.Count > 0 && done % 5 == 0)
            {
                progress?.Report(62 + 16.0 * done / pairs.Count);
            }

            var targets = pair.SchemaColumnHoldsName
                ? await ReadNameTargetsAsync(connection, pair, tableNames, cancellationToken)
                : await ReadUidTargetsAsync(connection, pair, cancellationToken);
            result.Add(pair with { Targets = targets });
        }
        return result;
    }

    private static async Task<List<CleanupPolymorphicTarget>> ReadUidTargetsAsync(
        SqlConnection connection,
        CleanupPolymorphicPair pair,
        CancellationToken cancellationToken)
    {
        string sql = $@"
SELECT TOP 20 CONVERT(varchar(40), t.{Quote(pair.SchemaColumn)}) AS uid, MAX(s.Name) AS schema_name, COUNT_BIG(*) AS rows_count
FROM {Quote(pair.Table)} t
LEFT JOIN SysSchema s ON s.UId = t.{Quote(pair.SchemaColumn)}
WHERE t.{Quote(pair.SchemaColumn)} IS NOT NULL AND t.{Quote(pair.IdColumn)} IS NOT NULL
GROUP BY t.{Quote(pair.SchemaColumn)}
ORDER BY COUNT_BIG(*) DESC, CONVERT(varchar(40), t.{Quote(pair.SchemaColumn)})";
        var targets = new List<CleanupPolymorphicTarget>();
        try
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.IsDBNull(1))
                {
                    continue;
                }
                targets.Add(new CleanupPolymorphicTarget(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
            }
        }
        catch (SqlException)
        {
            targets.Clear();
        }
        return targets;
    }

    private static async Task<List<CleanupPolymorphicTarget>> ReadNameTargetsAsync(
        SqlConnection connection,
        CleanupPolymorphicPair pair,
        HashSet<string> tableNames,
        CancellationToken cancellationToken)
    {
        string sql = $@"
SELECT TOP 20 t.{Quote(pair.SchemaColumn)} AS schema_name, COUNT_BIG(*) AS rows_count
FROM {Quote(pair.Table)} t
WHERE t.{Quote(pair.SchemaColumn)} IS NOT NULL AND t.{Quote(pair.SchemaColumn)} <> '' AND t.{Quote(pair.IdColumn)} IS NOT NULL
GROUP BY t.{Quote(pair.SchemaColumn)}
ORDER BY COUNT_BIG(*) DESC, t.{Quote(pair.SchemaColumn)}";
        var targets = new List<CleanupPolymorphicTarget>();
        try
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string name = reader.GetString(0);
                if (!tableNames.Contains(name))
                {
                    continue;
                }
                targets.Add(new CleanupPolymorphicTarget(string.Empty, name, reader.GetInt64(1)));
            }
        }
        catch (SqlException)
        {
            targets.Clear();
        }
        return targets;
    }

    private sealed record SchemaNameColumn(string Table, string Column);

    private static List<CleanupGuidColumnInfo> ApplyPolymorphicResolution(
        List<CleanupGuidColumnInfo> guidColumns,
        List<CleanupPolymorphicPair> pairs)
    {
        var paired = new HashSet<string>(pairs.Select(p => p.Table + "." + p.IdColumn), StringComparer.OrdinalIgnoreCase);
        var result = new List<CleanupGuidColumnInfo>(guidColumns.Count);
        foreach (var column in guidColumns)
        {
            if (column.Resolution == GuidColumnResolution.Unresolved && paired.Contains(column.Table + "." + column.Column))
            {
                result.Add(column with { Resolution = GuidColumnResolution.PolymorphicPair });
                continue;
            }
            result.Add(column);
        }
        return result;
    }

    private static async Task<List<PersonalDataCarrierInfo>> ReadPersonalDataCarriersAsync(
        SqlConnection connection,
        List<CleanupForeignKeyInfo> foreignKeys,
        CancellationToken cancellationToken)
    {
        var result = new List<PersonalDataCarrierInfo>();

        var imageSources = foreignKeys
            .Where(fk => string.Equals(fk.ReferencedTable, "SysImage", StringComparison.OrdinalIgnoreCase))
            .Where(fk => !fk.IsDisabled)
            .Select(fk => "SELECT " + Quote(fk.ParentColumn) + " AS Id FROM " + Quote(fk.ParentTable) + " WHERE " + Quote(fk.ParentColumn) + " IS NOT NULL")
            .ToList();
        if (imageSources.Count > 0)
        {
            string unioned = string.Join(" UNION ALL ", imageSources);
            string sql = "SELECT COUNT_BIG(*) FROM SysImage i WHERE NOT EXISTS (SELECT 1 FROM (" + unioned + ") refs WHERE refs.Id = i.Id)";
            long orphanImages = Convert.ToInt64(await ScalarAsync(connection, sql, cancellationToken));
            result.Add(new PersonalDataCarrierInfo("SysImage", "Data", PersonalDataReason.ImageWithoutReference, orphanImages));
        }

        const string candidateSql = @"
SELECT t.name, c.name, ty.name
FROM sys.tables t
JOIN sys.columns c ON c.object_id = t.object_id
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE t.is_ms_shipped = 0 AND SCHEMA_NAME(t.schema_id) = 'dbo' AND t.name NOT LIKE '[_]ch[_]%'
  AND (
        (ty.name IN ('varbinary', 'image') AND c.name = 'Data')
     OR c.name LIKE '%OldValue'
     OR c.name LIKE '%NewValue'
     OR (ty.name IN ('nvarchar', 'varchar') AND c.name LIKE '%Url')
      )";
        var candidates = new List<CarrierCandidate>();
        await using (var command = new SqlCommand(candidateSql, connection) { CommandTimeout = 0 })
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                candidates.Add(new CarrierCandidate(reader.GetString(0), reader.GetString(1)));
            }
        }

        var logTables = new HashSet<string>(
            candidates.Where(c => c.Table.EndsWith("Log", StringComparison.OrdinalIgnoreCase)).Select(c => c.Table),
            StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in candidates)
        {
            PersonalDataReason? reason = null;
            if (candidate.Column.Equals("Data", StringComparison.OrdinalIgnoreCase) && logTables.Contains(candidate.Table))
            {
                reason = PersonalDataReason.ChangeLogWithBinaryData;
            }
            else if (candidate.Column.EndsWith("OldValue", StringComparison.OrdinalIgnoreCase)
                || candidate.Column.EndsWith("NewValue", StringComparison.OrdinalIgnoreCase))
            {
                reason = PersonalDataReason.ChangeLogValuePair;
            }
            else if (candidate.Column.EndsWith("Url", StringComparison.OrdinalIgnoreCase) && logTables.Contains(candidate.Table))
            {
                reason = PersonalDataReason.ExternalMediaUrl;
            }

            if (reason is null)
            {
                continue;
            }

            long rows = Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT_BIG(*) FROM " + Quote(candidate.Table), cancellationToken));
            result.Add(new PersonalDataCarrierInfo(candidate.Table, candidate.Column, reason.Value, rows));
        }

        return result;
    }

    private static async Task<OrphanSweepEstimate> EstimateOrphanSweepAsync(
        SqlConnection connection,
        List<CleanupForeignKeyInfo> foreignKeys,
        CancellationToken cancellationToken)
    {
        var enabled = foreignKeys.Where(fk => !fk.IsDisabled && !fk.IsSelfReference).ToList();
        if (enabled.Count == 0)
        {
            return new OrphanSweepEstimate(0, 0, 0, 0);
        }

        int step = Math.Max(1, enabled.Count / OrphanProbeLimit);
        var probes = enabled.Where((_, index) => index % step == 0).Take(OrphanProbeLimit).ToList();
        var stopwatch = Stopwatch.StartNew();
        foreach (var fk in probes)
        {
            string sql = "SELECT COUNT_BIG(*) FROM " + Quote(fk.ParentTable) + " p LEFT JOIN " + Quote(fk.ReferencedTable)
                + " r ON r." + Quote(fk.ReferencedColumn) + " = p." + Quote(fk.ParentColumn)
                + " WHERE p." + Quote(fk.ParentColumn) + " IS NOT NULL AND r." + Quote(fk.ReferencedColumn) + " IS NULL";
            await ScalarAsync(connection, sql, cancellationToken);
        }
        stopwatch.Stop();

        double probeSeconds = stopwatch.Elapsed.TotalSeconds;
        double estimate = probeSeconds / probes.Count * enabled.Count;
        return new OrphanSweepEstimate(enabled.Count, probes.Count, Math.Round(probeSeconds, 2), Math.Round(estimate, 1));
    }

    private static async Task<object?> ScalarAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static string Quote(string identifier)
    {
        return "[" + identifier.Replace("]", "]]") + "]";
    }

    private sealed record CarrierCandidate(string Table, string Column);
}
