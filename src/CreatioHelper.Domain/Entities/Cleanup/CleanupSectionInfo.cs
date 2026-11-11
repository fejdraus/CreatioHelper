using System.Collections.Generic;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupSectionInfo(
    string Table,
    IReadOnlyList<string> Captions,
    int Registrations,
    int WorkplaceEntries,
    bool IsSystemModule);
