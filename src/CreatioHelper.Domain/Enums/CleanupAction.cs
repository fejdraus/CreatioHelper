namespace CreatioHelper.Domain.Enums;

public enum CleanupAction
{
    DeleteLinkedRows,
    DeleteAllRows,
    SetNull,
    RepointToSupervisor,
    ReverseGarbageCollect,
    DeleteOrphans,
    ClearOrphanReference,
    RepointOrphanAuthor,
    CollectUnusedBlobs,
    CollectOwnedRows,
    CollectOwnedHolderRows
}
