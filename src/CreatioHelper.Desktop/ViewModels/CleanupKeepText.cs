using System;
using System.Collections.Generic;

namespace CreatioHelper.ViewModels;

public static class CleanupKeepText
{
    public const string WithData = "keep with its data";

    public const string DropData = "keep, drop its data";

    public static IReadOnlyList<string> Choices { get; } = new[] { WithData, DropData };

    public static bool DropsData(string? choice)
    {
        return string.Equals(choice, DropData, StringComparison.Ordinal);
    }

    public static string Write(bool dropData)
    {
        return dropData ? DropData : WithData;
    }
}