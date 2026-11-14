using System;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupKeepEntry(
    string Table,
    Guid Id,
    string Name,
    string Reason,
    bool KeepLinkedData = true,
    bool Mandatory = false,
    bool RepointTarget = false);
