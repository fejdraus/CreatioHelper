using System;
using System.Collections.Generic;
using System.Globalization;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.ViewModels;

public static class CleanupRowFilterText
{
    public const string None = "no date condition";

    public const string Before = "created before";

    public const string After = "created after";

    public const string OnDay = "created on";

    public const string Everything = "every row, ignore the global one";

    public static IReadOnlyList<string> Operators { get; } = new[] { None, Before, After, OnDay };

    public static IReadOnlyList<string> TableOperators { get; } = new[] { None, Before, After, OnDay, Everything };

    public static CleanupDateOperator Read(string? text)
    {
        return text switch
        {
            Before => CleanupDateOperator.Before,
            After => CleanupDateOperator.After,
            OnDay => CleanupDateOperator.OnDay,
            _ => CleanupDateOperator.None,
        };
    }

    public static string Write(CleanupDateOperator value)
    {
        return value switch
        {
            CleanupDateOperator.Before => Before,
            CleanupDateOperator.After => After,
            CleanupDateOperator.OnDay => OnDay,
            _ => None,
        };
    }

    public static CleanupRowFilter? Build(string? dateOperator, DateTimeOffset? date, string? maxRows, string? keepNewest = null)
    {
        if (string.Equals(dateOperator, Everything, StringComparison.Ordinal))
        {
            return new CleanupRowFilter(CleanupDateOperator.None, null, null, true);
        }

        var parsedOperator = Read(dateOperator);
        DateTime? day = parsedOperator == CleanupDateOperator.None || date is null ? null : date.Value.Date;
        long? limit = long.TryParse(maxRows, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;
        long? newest = long.TryParse(keepNewest, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedNewest) && parsedNewest > 0
            ? parsedNewest
            : null;
        var filter = new CleanupRowFilter(day is null ? CleanupDateOperator.None : parsedOperator, day, limit, false, newest);
        return filter.IsSet ? filter : null;
    }

    public static string? DescribeProblem(string? dateOperator, DateTimeOffset? date, string? maxRows, string? keepNewest = null)
    {
        if (string.Equals(dateOperator, Everything, StringComparison.Ordinal))
        {
            return null;
        }

        if (Read(dateOperator) != CleanupDateOperator.None && date is null)
        {
            return "a date condition is chosen but no date is picked";
        }

        if (!string.IsNullOrWhiteSpace(maxRows)
            && (!long.TryParse(maxRows, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0))
        {
            return $"the row limit \"{maxRows}\" is not a whole number above zero";
        }

        if (!string.IsNullOrWhiteSpace(keepNewest)
            && (!long.TryParse(keepNewest, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedNewest) || parsedNewest <= 0))
        {
            return $"the number of newest rows to keep, \"{keepNewest}\", is not a whole number above zero";
        }

        return null;
    }

    public static string WriteFilter(CleanupRowFilter? filter)
    {
        if (filter is null)
        {
            return None;
        }

        return filter.Unrestricted ? Everything : Write(filter.DateOperator);
    }
}
