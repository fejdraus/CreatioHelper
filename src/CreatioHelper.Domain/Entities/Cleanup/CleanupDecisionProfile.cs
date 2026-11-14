using System.Collections.Generic;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupDecisionProfile(
    string Product,
    string Version,
    string Description,
    IReadOnlyList<CleanupProfileEntry> Entries,
    IReadOnlyList<CleanupProfileOwnedReference>? OwnedReferences = null);

public sealed record CleanupProfileOwnedReference(
    string Table,
    string Column,
    string Target,
    string Reason);

public sealed record CleanupProfileEntry(
    string Table,
    CleanupOverrideAction Action,
    string Reason);
