using System.Collections.Generic;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupPolymorphicPair(
    string Table,
    string IdColumn,
    string SchemaColumn,
    IReadOnlyList<CleanupPolymorphicTarget> Targets);

public sealed record CleanupPolymorphicTarget(
    string SchemaUId,
    string SchemaName,
    long Rows);
