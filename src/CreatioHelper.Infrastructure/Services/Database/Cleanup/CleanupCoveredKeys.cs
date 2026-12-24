using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Infrastructure.Services.Database.Cleanup;

internal static class CleanupCoveredKeys
{
    public static HashSet<string> Of(IEnumerable<CleanupPlanStep> steps)
    {
        return steps
            .Where(step => step.Column is not null && step.ParentTable is not null && step.FilterColumn is null
                && step.Action is CleanupAction.DeleteLinkedRows or CleanupAction.SetNull or CleanupAction.RepointToSupervisor)
            .Select(step => Key(step.Table, step.Column!, step.ParentTable!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static string Key(string table, string column, string parentTable)
    {
        return table + "." + column + "->" + parentTable;
    }
}
