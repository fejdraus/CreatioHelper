using System;
using System.Collections.Generic;
using System.Linq;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup.Methods;

internal static class CleanupMethodFacts
{
    public static IReadOnlyList<string> KeysPointingAt(SchemaIntrospectionResult introspection, string table)
    {
        return introspection.ForeignKeys
            .Where(key => string.Equals(key.ReferencedTable, table, StringComparison.OrdinalIgnoreCase)
                && !key.IsSelfReference)
            .Select(key => key.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
