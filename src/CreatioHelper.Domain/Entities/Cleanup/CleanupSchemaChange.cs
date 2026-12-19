namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupSchemaChange(Guid Id, string ObjectName, string ChangeKind, string RevertScript);

public sealed record CleanupIncomingKey(
    string Name,
    string ChildTable,
    IReadOnlyList<CleanupKeyColumn> Columns,
    bool RefusesDelete,
    bool IsDisabled,
    bool IsSelfReference,
    string DropScript,
    string RestoreScript,
    bool MayDrop = true);

public sealed record CleanupKeyColumn(string Child, string Parent);

public sealed record CleanupTableTraits(
    string? WhyOnlyBatches,
    bool HasLiveDeleteTrigger,
    bool HasInsteadOfDeleteTrigger,
    bool IdMayBeEmpty,
    string? IdIndex,
    string? OtherIdIndex,
    bool HasIndexedView = false,
    bool IsReplicated = false,
    bool IsTrackedByCdc = false,
    bool IsTemporal = false,
    bool IsMemoryOptimized = false,
    bool IsGraphOrLedger = false,
    bool CanAlter = true,
    bool CanDelete = true,
    bool CannotRestoreValues = false,
    bool HasInsertTrigger = false,
    bool KeepIncomingKeys = false,
    bool CanSelect = true,
    bool CanInsert = true,
    bool CanCreateCopy = true);

public sealed record CleanupTriggerTarget(string Table, string Trigger, string Target, bool Inserts, bool Deletes);

public sealed record CleanupIndexScripts(string WithoutFilter, string WithFilter);

public static class CleanupSchemaChangeKind
{
    public const string IndexRestored = "index-restored";

    public const string IndexUnfiltered = "index-unfiltered";

    public const string IndexHeld = "index-held";

    public const string CascadeSuspended = "cascade-suspended";

    public const string TriggerHeld = "trigger-held";

    public const string KeyDropped = "key-dropped";
}
