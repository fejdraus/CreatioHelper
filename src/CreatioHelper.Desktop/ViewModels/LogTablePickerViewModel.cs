using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CreatioHelper.ViewModels;

public sealed partial class LogTablePickerViewModel : ObservableObject
{
    private readonly List<LogTablePickerRow> _all;

    [ObservableProperty]
    private string _searchText = string.Empty;

    public LogTablePickerViewModel(IEnumerable<LogTablePickerRow> tables)
    {
        _all = tables.ToList();
        Visible = new ObservableCollection<LogTablePickerRow>(_all);
    }

    public ObservableCollection<LogTablePickerRow> Visible { get; }

    public IReadOnlyList<string> Picked => _all.Where(row => row.Picked).Select(row => row.Table).ToList();

    partial void OnSearchTextChanged(string value)
    {
        var wanted = string.IsNullOrWhiteSpace(value)
            ? _all
            : _all.Where(row => row.Table.Contains(value, StringComparison.OrdinalIgnoreCase)).ToList();
        Visible.Clear();
        foreach (var row in wanted)
        {
            Visible.Add(row);
        }
    }
}

public sealed partial class LogTablePickerRow : ObservableObject
{
    [ObservableProperty]
    private bool _picked;

    public LogTablePickerRow(string table, long rows, double sizeMb, string tableClass, string rule)
    {
        Table = table;
        Rows = rows;
        SizeMb = sizeMb;
        TableClass = tableClass;
        Rule = rule;
    }

    public string Table { get; }

    public long Rows { get; }

    public double SizeMb { get; }

    public string TableClass { get; }

    public string Rule { get; }
}
