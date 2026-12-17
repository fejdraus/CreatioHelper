using System;
using System.Collections.Generic;
using System.Globalization;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupRowFilter(
    CleanupDateOperator DateOperator = CleanupDateOperator.None,
    DateTime? Date = null,
    long? MaxRows = null,
    long? KeepNewest = null,
    bool DropData = false)
{
    public const string OperatorOption = "RowFilterOperator";

    public const string DateOption = "RowFilterDate";

    public const string MaxRowsOption = "RowFilterMaxRows";

    public const string KeepNewestOption = "RowFilterKeepNewest";

    public const string DropDataOption = "RowFilterDropData";

    public const string UnrestrictedMarker = "Unrestricted";

    public static readonly IReadOnlyList<string> GeneralConditionOptions = new[] { OperatorOption, DateOption, MaxRowsOption, KeepNewestOption, DropDataOption };

    public bool HasDate => DateOperator != CleanupDateOperator.None && Date is not null;

    public bool HasLimit => MaxRows is > 0;

    public bool HasKeepNewest => KeepNewest is > 0;

    public bool HoldsRowsBack => HasDate || HasKeepNewest;

    public bool IsEmpty => !HasDate && !HasLimit && !HasKeepNewest;

    public bool IsSet => !IsEmpty;

    public static CleanupRowFilter? FromOptions(IReadOnlyDictionary<string, string>? options)
    {
        if (options is null)
        {
            return null;
        }

        var dateOperator = CleanupDateOperator.None;
        DateTime? date = null;
        if (options.TryGetValue(OperatorOption, out var rawOperator)
            && Enum.TryParse<CleanupDateOperator>(rawOperator, true, out var parsedOperator)
            && parsedOperator != CleanupDateOperator.None
            && options.TryGetValue(DateOption, out var rawDate)
            && DateTime.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
        {
            dateOperator = parsedOperator;
            date = parsedDate.Date;
        }

        bool dropData = options.TryGetValue(DropDataOption, out var rawDropData) && rawDropData == "1";
        var filter = new CleanupRowFilter(dateOperator, date, ReadCount(options, MaxRowsOption), ReadCount(options, KeepNewestOption), dropData);
        return filter.IsSet ? filter : null;
    }

    private static long? ReadCount(IReadOnlyDictionary<string, string> options, string key)
    {
        return options.TryGetValue(key, out var raw)
            && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
                ? parsed
                : null;
    }

    public string Describe()
    {

        if (IsEmpty)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        if (HasDate)
        {
            string op = DateOperator switch
            {
                CleanupDateOperator.Before => "CreatedOn < ",
                CleanupDateOperator.After => "CreatedOn > ",
                _ => "CreatedOn on ",
            };
            parts.Add(op + Date!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (HasKeepNewest)
        {
            parts.Add($"the newest {KeepNewest!.Value:N0} row(s) stay");
        }

        if (HoldsRowsBack && DropData)
        {
            parts.Add("the linked data of the rows that stay goes");
        }

        if (HasLimit)
        {
            parts.Add($"at most {MaxRows!.Value:N0} row(s)");
        }

        return string.Join(" and ", parts);
    }
}
