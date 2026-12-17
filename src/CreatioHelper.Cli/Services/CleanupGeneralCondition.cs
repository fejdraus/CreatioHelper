using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Shared.Interfaces;

namespace CreatioHelper.Cli.Services;

internal static class CleanupGeneralCondition
{
    public static bool IsRefused(CleanupDecisions stored, IOutputWriter output)
    {
        if (CleanupRowFilter.FromOptions(stored.Options) is not { } condition)
        {
            return false;
        }

        output.WriteLine($"[ERROR] The decisions of this database hold a condition for every table: {condition.Describe()}. This version has no such condition, and without it more rows would go than the condition allowed, so nothing is planned or run. Open the database in the Desktop, set the condition on the tables that need it, on the Advanced tab, and save: the save removes the old condition. Without the Desktop: delete the rows of _ch_cleanup_option whose Name starts with RowFilter");
        return true;
    }
}
