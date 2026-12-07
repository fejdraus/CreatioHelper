using System;
using System.Runtime.CompilerServices;

namespace CreatioHelper.Infrastructure.Services.Updates;

public static class DesktopUpdateAssets
{
    public const string LegacySingleFilePrefix = "CreatioHelper-Desktop-";

    public const string SingleFilePrefix = "CreatioHelper-SingleFile-Desktop-";

    public const string AotMarker = "-AOT-Edition-";

    public static bool RunningEditionIsAot => !RuntimeFeature.IsDynamicCodeSupported;

    public static bool Matches(string? name, string runtimeIdentifier, bool aotEdition)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        if (!name.Contains(runtimeIdentifier, StringComparison.OrdinalIgnoreCase)
            || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (name.Contains(AotMarker, StringComparison.OrdinalIgnoreCase))
        {
            return aotEdition;
        }

        if (aotEdition)
        {
            return false;
        }

        return name.StartsWith(SingleFilePrefix, StringComparison.Ordinal)
            || name.StartsWith(LegacySingleFilePrefix, StringComparison.Ordinal);
    }
}
