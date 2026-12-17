using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

internal static class CleanupFingerprint
{
    internal const string Sql = $@"
DECLARE @borrowed TABLE (ObjectName nvarchar(300), ChangeKind nvarchar(40), AppliedOn datetime2, RevertScript nvarchar(max));
IF OBJECT_ID('_ch_cleanup_schema_change') IS NOT NULL
BEGIN
    INSERT INTO @borrowed (ObjectName, ChangeKind, AppliedOn, RevertScript)
    SELECT ObjectName, ChangeKind, AppliedOn, RevertScript
    FROM _ch_cleanup_schema_change
    WHERE RevertedOn IS NULL AND ChangeKind IN ('{CleanupSchemaChangeKind.CascadeSuspended}', '{CleanupSchemaChangeKind.KeyDropped}', '{CleanupSchemaChangeKind.TriggerHeld}');
END
IF OBJECT_ID('_ch_cleanup_dropped_key') IS NOT NULL
BEGIN
    INSERT INTO @borrowed (ObjectName, ChangeKind, AppliedOn, RevertScript)
    SELECT ParentTable + '.' + Name, '{CleanupSchemaChangeKind.KeyDropped}', SYSDATETIME(), Definition + CASE WHEN WasTrusted = 1 THEN ' WITH CHECK CHECK CONSTRAINT' ELSE '' END
    FROM _ch_cleanup_dropped_key;
END

DECLARE @found TABLE (ObjectName nvarchar(300) PRIMARY KEY, IsDisabled bit NOT NULL, IsNotTrusted bit NOT NULL);
INSERT INTO @found (ObjectName, IsDisabled, IsNotTrusted)
SELECT b.ObjectName,
       CASE WHEN b.RevertScript LIKE '% NOCHECK CONSTRAINT %' THEN 1 ELSE 0 END,
       CASE WHEN b.RevertScript LIKE '%WITH CHECK CHECK CONSTRAINT%' THEN 0 ELSE 1 END
FROM (SELECT ObjectName, RevertScript, ROW_NUMBER() OVER (PARTITION BY ObjectName ORDER BY AppliedOn) AS Place
      FROM @borrowed WHERE ChangeKind <> '{CleanupSchemaChangeKind.TriggerHeld}') b
WHERE b.Place = 1;

DECLARE @keys TABLE (Name sysname, DeleteAction nvarchar(60), IsDisabled bit, IsNotTrusted bit);
INSERT INTO @keys (Name, DeleteAction, IsDisabled, IsNotTrusted)
SELECT fk.name,
       fk.delete_referential_action_desc,
       ISNULL(f.IsDisabled, fk.is_disabled),
       ISNULL(f.IsNotTrusted, fk.is_not_trusted)
FROM sys.foreign_keys fk
LEFT JOIN @found f ON f.ObjectName = OBJECT_NAME(fk.parent_object_id) + '.' + fk.name;
INSERT INTO @keys (Name, DeleteAction, IsDisabled, IsNotTrusted)
SELECT SUBSTRING(d.ObjectName, CHARINDEX('.', d.ObjectName) + 1, 128),
       CASE WHEN d.RevertScript LIKE '%ON DELETE CASCADE%' THEN 'CASCADE'
            WHEN d.RevertScript LIKE '%ON DELETE SET NULL%' THEN 'SET_NULL'
            WHEN d.RevertScript LIKE '%ON DELETE SET DEFAULT%' THEN 'SET_DEFAULT'
            ELSE 'NO_ACTION' END,
       f.IsDisabled,
       f.IsNotTrusted
FROM (SELECT ObjectName, MAX(RevertScript) AS RevertScript FROM @borrowed WHERE ChangeKind = '{CleanupSchemaChangeKind.KeyDropped}' GROUP BY ObjectName) d
JOIN @found f ON f.ObjectName = d.ObjectName
WHERE NOT EXISTS (SELECT 1 FROM sys.foreign_keys fk WHERE OBJECT_NAME(fk.parent_object_id) + '.' + fk.name = d.ObjectName);

DECLARE @triggers TABLE (Name sysname, IsDisabled bit);
INSERT INTO @triggers (Name, IsDisabled)
SELECT tr.name, CASE WHEN EXISTS (SELECT 1 FROM @borrowed b WHERE b.ChangeKind = '{CleanupSchemaChangeKind.TriggerHeld}' AND b.ObjectName = OBJECT_NAME(tr.parent_id) + '.' + tr.name) THEN 0 ELSE tr.is_disabled END
FROM sys.triggers tr
WHERE tr.parent_class = 1;

SELECT CONVERT(varchar(20), (SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped = 0 AND name NOT LIKE '[_]ch[_]%'))
     + '-' + CONVERT(varchar(20), (SELECT COUNT(*) FROM @keys))
     + '-' + CONVERT(varchar(20), (SELECT COUNT(*) FROM @keys WHERE IsDisabled = 1))
     + '-' + CONVERT(varchar(20), (SELECT COUNT(*) FROM @keys WHERE IsNotTrusted = 1))
     + '-' + CONVERT(varchar(20), (SELECT ISNULL(SUM(CONVERT(bigint, BINARY_CHECKSUM(k.Name, k.DeleteAction, k.IsDisabled, k.IsNotTrusted))), 0) FROM @keys k))
     + '-' + CONVERT(varchar(20), (SELECT COUNT(*) FROM @triggers WHERE IsDisabled = 0))
     + '-' + CONVERT(varchar(20), (SELECT ISNULL(SUM(CONVERT(bigint, BINARY_CHECKSUM(t.Name, t.IsDisabled))), 0) FROM @triggers t))";
}
