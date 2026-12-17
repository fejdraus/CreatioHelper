using System;

namespace CreatioHelper.ViewModels;

public sealed partial class KeepPickerRow
{
    public static Comparison<KeepPickerRow>? Order(string path) => path switch
    {
        nameof(Table) => (a, b) => string.Compare(a.Table, b.Table, StringComparison.OrdinalIgnoreCase),
        nameof(Name) => (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
        nameof(IsPicked) => (a, b) => a.IsPicked.CompareTo(b.IsPicked),
        nameof(LinkedData) => (a, b) => string.Compare(a.LinkedData, b.LinkedData, StringComparison.OrdinalIgnoreCase),
        _ => null
    };
}

public sealed partial class LogTablePickerRow
{
    public static Comparison<LogTablePickerRow>? Order(string path) => path switch
    {
        nameof(Table) => (a, b) => string.Compare(a.Table, b.Table, StringComparison.OrdinalIgnoreCase),
        nameof(Rows) => (a, b) => a.Rows.CompareTo(b.Rows),
        nameof(SizeMb) => (a, b) => a.SizeMb.CompareTo(b.SizeMb),
        nameof(TableClass) => (a, b) => string.Compare(a.TableClass, b.TableClass, StringComparison.OrdinalIgnoreCase),
        nameof(Rule) => (a, b) => string.Compare(a.Rule, b.Rule, StringComparison.OrdinalIgnoreCase),
        nameof(Picked) => (a, b) => a.Picked.CompareTo(b.Picked),
        _ => null
    };
}