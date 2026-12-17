using System;
using System.Linq;

namespace CreatioHelper.Domain.Entities.Cleanup;

public static class CleanupKeepProtection
{
    public const string SupervisorUserId = "7F3B869F-34F3-4F20-AB4D-7480A5FDF647";

    public const string SupervisorContactId = "410006E1-CA4E-4502-A9EC-E54D922D2C00";

    private static readonly string[] ReplaceableParents = { "Contact", "SysAdminUnit" };

    public static bool HasBuiltInTarget(string parentTable)
    {
        return ReplaceableParents.Contains(parentTable, StringComparer.OrdinalIgnoreCase);
    }

    public static bool ParentHasReplacement(string parentTable, bool anyAccountIsKept)
    {
        if (string.Equals(parentTable, "Account", StringComparison.OrdinalIgnoreCase))
        {
            return anyAccountIsKept;
        }

        return HasBuiltInTarget(parentTable);
    }

    public static string? ReplacementFor(string parentTable, Guid? ownCompany)
    {
        if (string.Equals(parentTable, "Contact", StringComparison.OrdinalIgnoreCase))
        {
            return SupervisorContactId;
        }

        if (string.Equals(parentTable, "SysAdminUnit", StringComparison.OrdinalIgnoreCase))
        {
            return SupervisorUserId;
        }

        if (string.Equals(parentTable, "Account", StringComparison.OrdinalIgnoreCase) && ownCompany is not null)
        {
            return ownCompany.Value.ToString();
        }

        return null;
    }
}
