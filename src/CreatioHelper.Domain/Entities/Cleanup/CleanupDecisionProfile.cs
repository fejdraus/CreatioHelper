using System.Collections.Generic;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupDecisionProfile(
    string Product,
    string Version,
    string Description,
    IReadOnlyList<CleanupProfileEntry> Entries);

public sealed record CleanupProfileEntry(
    string Table,
    CleanupOverrideAction Action,
    string Reason);
