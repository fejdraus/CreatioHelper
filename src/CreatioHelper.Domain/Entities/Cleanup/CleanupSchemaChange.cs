namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupSchemaChange(Guid Id, string ObjectName, string ChangeKind, string RevertScript);
