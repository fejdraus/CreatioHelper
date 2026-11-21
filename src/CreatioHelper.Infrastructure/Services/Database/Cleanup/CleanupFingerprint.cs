namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

internal static class CleanupFingerprint
{
    internal const string Sql = @"
DECLARE @suspended TABLE (ObjectName nvarchar(300) PRIMARY KEY, WasNotTrusted bit NOT NULL);
IF OBJECT_ID('_ch_cleanup_schema_change') IS NOT NULL
BEGIN
    INSERT INTO @suspended (ObjectName, WasNotTrusted)
    SELECT ObjectName,
           MAX(CASE WHEN RevertScript LIKE '%WITH CHECK%' THEN 0 ELSE 1 END)
    FROM _ch_cleanup_schema_change
    WHERE RevertedOn IS NULL AND ChangeKind = 'cascade-suspended'
    GROUP BY ObjectName;
END

DECLARE @keys TABLE (Name sysname, DeleteAction nvarchar(60), IsDisabled bit, IsNotTrusted bit);
INSERT INTO @keys (Name, DeleteAction, IsDisabled, IsNotTrusted)
SELECT fk.name,
       fk.delete_referential_action_desc,
       CASE WHEN s.ObjectName IS NULL THEN fk.is_disabled ELSE CONVERT(bit, 0) END,
       CASE WHEN s.ObjectName IS NULL THEN fk.is_not_trusted ELSE s.WasNotTrusted END
FROM sys.foreign_keys fk
LEFT JOIN @suspended s ON s.ObjectName = OBJECT_NAME(fk.parent_object_id) + '.' + fk.name;

SELECT CONVERT(varchar(20), (SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped = 0 AND name NOT LIKE '[_]ch[_]%'))
     + '-' + CONVERT(varchar(20), (SELECT COUNT(*) FROM @keys))
     + '-' + CONVERT(varchar(20), (SELECT COUNT(*) FROM @keys WHERE IsDisabled = 1))
     + '-' + CONVERT(varchar(20), (SELECT COUNT(*) FROM @keys WHERE IsNotTrusted = 1))
     + '-' + CONVERT(varchar(20), (SELECT ISNULL(SUM(CONVERT(bigint, BINARY_CHECKSUM(k.Name, k.DeleteAction, k.IsDisabled, k.IsNotTrusted))), 0) FROM @keys k))
     + '-' + CONVERT(varchar(20), (SELECT COUNT(*) FROM sys.triggers WHERE parent_class = 1 AND is_disabled = 0))
     + '-' + CONVERT(varchar(20), (SELECT ISNULL(SUM(CONVERT(bigint, BINARY_CHECKSUM(tr.name, tr.is_disabled))), 0) FROM sys.triggers tr WHERE tr.parent_class = 1))";
}
