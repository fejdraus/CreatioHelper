using System;
using System.Collections.Generic;
using System.Globalization;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.Domain.Entities.Cleanup;

public sealed record CleanupRowFilter(
    CleanupDateOperator DateOperator = CleanupDateOperator.None,
    DateTime? Date = null,
    long? MaxRows = null,
    bool Unrestricted = false)
{
    public const string OperatorOption = "RowFilterOperator";

    public const string DateOption = "RowFilterDate";

    public const string MaxRowsOption = "RowFilterMaxRows";

    public const string UnrestrictedMarker = "Unrestricted";

    public bool HasDate => DateOperator != CleanupDateOperator.None && Date is not null;

    public bool HasLimit => MaxRows is > 0;

    public bool IsEmpty => !HasDate && !HasLimit;

    public bool IsSet => !IsEmpty || Unrestricted;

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

        long? maxRows = options.TryGetValue(MaxRowsOption, out var rawMaxRows)
            && long.TryParse(rawMaxRows, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMaxRows)
            && parsedMaxRows > 0
                ? parsedMaxRows
                : null;
        var filter = new CleanupRowFilter(dateOperator, date, maxRows);
        return filter.IsSet ? filter : null;
    }

    public string Describe()
    {
        if (Unrestricted)
        {
            return "every row, whatever the condition set for all tables says";
        }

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

        if (HasLimit)
        {
            parts.Add($"at most {MaxRows!.Value:N0} row(s)");
        }

        return string.Join(" and ", parts);
    }
}
