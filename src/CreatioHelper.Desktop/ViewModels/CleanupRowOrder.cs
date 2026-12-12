using System;
using System.Globalization;

namespace CreatioHelper.ViewModels;

public sealed partial class CleanupSectionRow
{
    public static Comparison<CleanupSectionRow>? Order(string path) => path switch
    {
        nameof(Table) => (a, b) => string.Compare(a.Table, b.Table, StringComparison.OrdinalIgnoreCase),
        nameof(Rows) => (a, b) => a.Rows.CompareTo(b.Rows),
        nameof(Captions) => (a, b) => string.Compare(a.Captions, b.Captions, StringComparison.OrdinalIgnoreCase),
        nameof(Marks) => (a, b) => string.Compare(a.Marks, b.Marks, StringComparison.OrdinalIgnoreCase),
        nameof(Reach) => (a, b) => string.Compare(a.Reach, b.Reach, StringComparison.OrdinalIgnoreCase),
        nameof(ReachedByPlan) => (a, b) => a.ReachedByPlan.CompareTo(b.ReachedByPlan),
        nameof(Keep) => (a, b) => a.Keep.CompareTo(b.Keep),
        nameof(DeleteData) => (a, b) => a.DeleteData.CompareTo(b.DeleteData),
        nameof(Planned) => (a, b) => a.Planned.CompareTo(b.Planned),
        _ => null
    };
}

public sealed partial class CleanupTableRow
{
    public static Comparison<CleanupTableRow>? Order(string path) => path switch
    {
        nameof(Table) => (a, b) => string.Compare(a.Table, b.Table, StringComparison.OrdinalIgnoreCase),
        nameof(Rows) => (a, b) => a.Rows.CompareTo(b.Rows),
        nameof(SizeMb) => (a, b) => a.SizeMb.CompareTo(b.SizeMb),
        nameof(TableClass) => (a, b) => string.Compare(a.TableClass, b.TableClass, StringComparison.OrdinalIgnoreCase),
        nameof(Rule) => (a, b) => string.Compare(a.Rule, b.Rule, StringComparison.OrdinalIgnoreCase),
        nameof(PlannedAction) => (a, b) => string.Compare(a.PlannedAction, b.PlannedAction, StringComparison.OrdinalIgnoreCase),
        nameof(Decision) => (a, b) => string.Compare(a.Decision, b.Decision, StringComparison.OrdinalIgnoreCase),
        nameof(Planned) => (a, b) => a.Planned.CompareTo(b.Planned),
        nameof(KeepAtRisk) => (a, b) => a.KeepAtRisk.CompareTo(b.KeepAtRisk),
        nameof(FilterOperator) => (a, b) => string.Compare(a.FilterOperator, b.FilterOperator, StringComparison.OrdinalIgnoreCase),
        nameof(FilterDate) => (a, b) => Nullable.Compare(a.FilterDate, b.FilterDate),
        nameof(FilterMaxRows) => (a, b) => string.Compare(a.FilterMaxRows, b.FilterMaxRows, StringComparison.OrdinalIgnoreCase),
        nameof(FilterKeepNewest) => (a, b) => AsCount(a.FilterKeepNewest).CompareTo(AsCount(b.FilterKeepNewest)),
        _ => null
    };

    private static long AsCount(string? value)
    {
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
    }
}

public sealed partial class CleanupKeepRow
{
    public static Comparison<CleanupKeepRow>? Order(string path) => path switch
    {
        nameof(Table) => (a, b) => string.Compare(a.Table, b.Table, StringComparison.OrdinalIgnoreCase),
        nameof(Name) => (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
        nameof(Reason) => (a, b) => string.Compare(a.Reason, b.Reason, StringComparison.OrdinalIgnoreCase),
        nameof(Decision) => (a, b) => string.Compare(a.Decision, b.Decision, StringComparison.OrdinalIgnoreCase),
        nameof(KeepRiskNote) => (a, b) => string.Compare(a.KeepRiskNote, b.KeepRiskNote, StringComparison.OrdinalIgnoreCase),
        nameof(KeepAtRisk) => (a, b) => a.KeepAtRisk.CompareTo(b.KeepAtRisk),
        nameof(Mandatory) => (a, b) => a.Mandatory.CompareTo(b.Mandatory),
        nameof(IsRepointTarget) => (a, b) => a.IsRepointTarget.CompareTo(b.IsRepointTarget),
        _ => null
    };
}

public sealed partial class CleanupLogTableRow
{
    public static Comparison<CleanupLogTableRow>? Order(string path) => path switch
    {
        nameof(Table) => (a, b) => string.Compare(a.Table, b.Table, StringComparison.OrdinalIgnoreCase),
        nameof(Rows) => (a, b) => a.Rows.CompareTo(b.Rows),
        nameof(SizeMb) => (a, b) => a.SizeMb.CompareTo(b.SizeMb),
        nameof(Rule) => (a, b) => string.Compare(a.Rule, b.Rule, StringComparison.OrdinalIgnoreCase),
        nameof(Keep) => (a, b) => a.Keep.CompareTo(b.Keep),
        nameof(AddedByOwner) => (a, b) => a.AddedByOwner.CompareTo(b.AddedByOwner),
        _ => null
    };
}