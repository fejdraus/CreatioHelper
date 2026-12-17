using System;
using System.Collections.Generic;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupTableStay(
    string Table,
    CleanupStayKind Kind,
    long? StayingRows = null,
    CleanupStayRules? Condition = null,
    bool HoldsKeptRows = false,
    long RowsAbove = 0);

public sealed record CleanupStayRules(
    string Table,
    bool HasId,
    bool IdIsUnique,
    bool HasKeepSet,
    IReadOnlyList<CleanupStaySelection> Selections,
    IReadOnlyList<CleanupStayOrphan> Orphans,
    IReadOnlyList<CleanupStayLink> Links,
    IReadOnlyList<CleanupStayPointer> Owners,
    IReadOnlyList<CleanupStayPointer> Holders,
    IReadOnlyList<string> ProtectedIds,
    IReadOnlyList<string> DropDataIds,
    IReadOnlyList<int>? RemovableUnitTypes,
    CleanupRowFilter? RowFilter,
    bool HasWithoutDataSet = false,
    IReadOnlyList<CleanupDataLink>? HoldingLinks = null);

public sealed record CleanupStaySelection(
    string? FilterColumn,
    string? FilterValue,
    CleanupStayBorder? Border = null);

public sealed record CleanupStayBorder(Guid Id, string? CreatedOn, bool OrderedByDate);

public sealed record CleanupLimitBorder(long Taken, CleanupStayBorder? Border);

public sealed record CleanupStayOrphan(
    string Column,
    string ParentTable,
    string? FilterColumn,
    string? FilterValue);

public sealed record CleanupStayLink(
    string Column,
    CleanupTableStay Parent,
    string? FilterColumn,
    string? FilterValue,
    bool BelongsToParent,
    bool CannotLetGo,
    bool GoesWithTheRecord = false,
    bool SharesTheLimit = false,
    CleanupLimitBorder? Limit = null);

public sealed record CleanupLinkToSearch(string Table, string Column, string ParentTable);

public sealed record CleanupStayPointer(CleanupTableStay Table, string Column);

public sealed record CleanupSetSize(int Tables, long Rows, double SizeMb);

public sealed record CleanupStaySetSize(string Table, long Rows, double SizeMb);

public sealed record CleanupTableRows(long Standing, long Going);

public sealed record CleanupTruncatedTable(long Rows, string? NextNumber);

public sealed record CleanupEmptiedTable(long Removed, CleanupStrategy Way);

public sealed record CleanupIdWalk(string Index, string? SelfReferenceColumn, int BatchSize, bool TriggerDeletes);

public sealed record CleanupIdBorder(object Value, string Type);

public sealed record CleanupWalkedRange(long Deleted, CleanupIdBorder? UpTo);

public sealed record CleanupReferenceChange(
    CleanupTableStay Rows,
    string Column,
    CleanupTableStay Parent,
    string? FilterColumn,
    string? FilterValue,
    Guid? Value,
    IReadOnlyList<string> KeptIds,
    Guid? KeptValue);

public sealed record CleanupRefusal(string Status, string Reason);

public sealed record CleanupSurvivorsResult(
    IReadOnlyDictionary<string, CleanupTableStay> Tables,
    long StayingRowsInSets,
    IReadOnlyList<string> Notes,
    CleanupRefusal? Refusal);
