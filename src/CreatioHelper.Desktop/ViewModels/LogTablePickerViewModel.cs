using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CreatioHelper.ViewModels;

public sealed partial class LogTablePickerViewModel : ObservableObject
{
    private readonly List<LogTablePickerRow> _all;
    private Comparison<LogTablePickerRow>? _order;

    [ObservableProperty]
    private string _searchText = string.Empty;

    public LogTablePickerViewModel(IEnumerable<LogTablePickerRow> tables)
    {
        _all = tables.ToList();
        Visible = new ObservableCollection<LogTablePickerRow>(_all);
    }

    public ObservableCollection<LogTablePickerRow> Visible { get; }

    public IReadOnlyList<string> Picked => _all.Where(row => row.Picked).Select(row => row.Table).ToList();

    public void OrderBy(Comparison<LogTablePickerRow>? order)
    {
        _order = order;
        Show();
    }

    partial void OnSearchTextChanged(string value)
    {
        Show();
    }

    private void Show()
    {
        var wanted = string.IsNullOrWhiteSpace(SearchText)
            ? _all.ToList()
            : _all.Where(row => row.Table.Contains(SearchText, StringComparison.OrdinalIgnoreCase)).ToList();
        if (_order is not null)
        {
            wanted.Sort(_order);
        }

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
