namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

internal static class CleanupFingerprint
{
    internal const string Sql = @"
SELECT CONVERT(varchar(20), (SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped = 0 AND name NOT LIKE '[_]ch[_]%'))
     + '-' + CONVERT(varchar(20), (SELECT COUNT(*) FROM sys.foreign_keys))
     + '-' + CONVERT(varchar(20), (SELECT COUNT(*) FROM sys.foreign_keys WHERE is_disabled = 1))
     + '-' + CONVERT(varchar(20), (SELECT COUNT(*) FROM sys.foreign_keys WHERE is_not_trusted = 1))
     + '-' + CONVERT(varchar(20), (SELECT ISNULL(SUM(CONVERT(bigint, BINARY_CHECKSUM(fk.name, fk.delete_referential_action_desc, fk.is_disabled, fk.is_not_trusted))), 0) FROM sys.foreign_keys fk))
     + '-' + CONVERT(varchar(20), (SELECT COUNT(*) FROM sys.triggers WHERE parent_class = 1 AND is_disabled = 0))
     + '-' + CONVERT(varchar(20), (SELECT ISNULL(SUM(CONVERT(bigint, BINARY_CHECKSUM(tr.name, tr.is_disabled))), 0) FROM sys.triggers tr WHERE tr.parent_class = 1))";
}
