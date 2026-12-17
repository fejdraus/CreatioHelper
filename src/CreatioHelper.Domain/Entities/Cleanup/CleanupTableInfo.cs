using System;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupTableInfo(
    string Name,
    long Rows,
    double SizeMb,
    bool HasSchema,
    bool IsLookup,
    bool MentionedInModules,
    bool HasIdColumn,
    bool HasUniqueId,
    bool HasOwnContent,
    DateTime CreatedOn,
    bool HasCreatedOnColumn,
    bool IdMayBeEmpty = false);
