using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;

namespace CreatioHelper.ViewModels;

public sealed partial class KeepPickerViewModel : ObservableObject
{
    private const int PageSize = 50;
    private const int LoadAheadRows = 20;

    private readonly ICleanupKeepResolver _keepResolver;
    private readonly string _connectionString;

    [ObservableProperty]
    private KeepPickerTab? _selectedTab;

    [ObservableProperty]
    private string _state = string.Empty;

    public ObservableCollection<KeepPickerTab> Tabs { get; } = new();

    public KeepPickerViewModel(
        ICleanupKeepResolver keepResolver,
        string connectionString,
        IEnumerable<KeepPickerSource> sources,
        IEnumerable<CleanupKeepEntry> alreadyKept)
    {
        _keepResolver = keepResolver;
        _connectionString = connectionString;
        var kept = alreadyKept.ToList();
        foreach (var source in sources)
        {
            Tabs.Add(new KeepPickerTab(
                source.Table,
                source.Caption,
                source.Rows,
                kept.Where(entry => string.Equals(entry.Table, source.Table, StringComparison.OrdinalIgnoreCase))
                    .Select(entry => entry.Id)
                    .ToHashSet()));
        }

        SelectedTab = Tabs.FirstOrDefault();
        State = Tabs.Count == 0
            ? "no section holds records to pick from: tick a section on the Sections tab first"
            : $"{Tabs.Count} section(s) to pick from";
    }

    public IReadOnlyList<string> KeepChoices => CleanupKeepText.Choices;

    public IReadOnlyList<CleanupKeepEntry> Picked => Tabs
        .SelectMany(tab => tab.Records.Where(row => row.IsPicked))
        .Select(row => new CleanupKeepEntry(row.Table, row.Id, row.Name, "the owner picked this record by hand", !CleanupKeepText.DropsData(row.LinkedData)))
        .ToList();

    public int PickedCount => Tabs.Sum(tab => tab.Records.Count(row => row.IsPicked));

    private Comparison<KeepPickerRow>? _order;

    public void OrderBy(Comparison<KeepPickerRow>? order)
    {
        _order = order;
        foreach (var tab in Tabs)
        {
            ReorderLoadedRows(tab);
        }
    }

    private void ReorderLoadedRows(KeepPickerTab tab)
    {
        if (_order is null || tab.Records.Count < 2)
        {
            return;
        }

        var sorted = tab.Records.ToList();
        sorted.Sort(_order);
        if (tab.Records.SequenceEqual(sorted))
        {
            return;
        }

        tab.Records.Clear();
        foreach (var row in sorted)
        {
            tab.Records.Add(row);
        }
    }

    [RelayCommand]
    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (SelectedTab is null)
        {
            return;
        }

        await LoadPageAsync(SelectedTab, false, cancellationToken);
    }

    [RelayCommand]
    private async Task SearchAsync(CancellationToken cancellationToken)
    {
        if (SelectedTab is null)
        {
            return;
        }

        await LoadPageAsync(SelectedTab, true, cancellationToken);
    }

    public void NoteRowRealized(int index)
    {
        var tab = SelectedTab;
        if (tab is null || tab.IsLoading || !tab.HasMore)
        {
            return;
        }

        if (index < tab.Records.Count - LoadAheadRows)
        {
            return;
        }

        _ = LoadPageAsync(tab, false, CancellationToken.None);
    }

    private async Task LoadPageAsync(KeepPickerTab tab, bool restart, CancellationToken cancellationToken)
    {
        if (tab.IsLoading)
        {
            return;
        }

        tab.IsLoading = true;
        try
        {
            if (restart)
            {
                tab.Records.Clear();
                tab.Offset = 0;
                tab.HasMore = true;
            }

            var found = await _keepResolver.SearchRecordsAsync(
                _connectionString,
                tab.Table,
                tab.SearchText,
                tab.Offset,
                PageSize,
                cancellationToken);
            foreach (var entry in found)
            {
                tab.Records.Add(new KeepPickerRow(entry.Table, entry.Id, entry.Name)
                {
                    IsPicked = tab.AlreadyKept.Contains(entry.Id)
                });
            }

            tab.Offset += found.Count;
            ReorderLoadedRows(tab);
            tab.HasMore = found.Count == PageSize;
            State = found.Count == 0 && tab.Records.Count == 0
                ? $"{tab.Table}: nothing matches"
                : tab.HasMore
                    ? $"{tab.Table}: {tab.Records.Count:N0} record(s) loaded of {tab.RowCount:N0}, scroll down to load the rest"
                    : $"{tab.Table}: {tab.Records.Count:N0} record(s) loaded, that is all of them";
        }
        catch (Exception ex)
        {
            State = $"{tab.Table}: the records could not be read: {ex.Message}";
        }
        finally
        {
            tab.IsLoading = false;
        }
    }

    partial void OnSelectedTabChanged(KeepPickerTab? value)
    {
        if (value is null || value.Records.Count > 0)
        {
            return;
        }

        _ = LoadAsync(CancellationToken.None);
    }
}

public sealed record KeepPickerSource(string Table, string Caption, long Rows);

public sealed partial class KeepPickerTab : ObservableObject
{
    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasMore = true;

    public KeepPickerTab(string table, string caption, long rows, HashSet<Guid> alreadyKept)
    {
        Table = table;
        Caption = caption;
        RowCount = rows;
        AlreadyKept = alreadyKept;
    }

    public string Table { get; }

    public string Caption { get; }

    public long RowCount { get; }

    public HashSet<Guid> AlreadyKept { get; }

    public int Offset { get; set; }

    public string Header => RowCount > 0 ? $"{Table} ({RowCount:N0})" : Table;

    public ObservableCollection<KeepPickerRow> Records { get; } = new();
}

public sealed partial class KeepPickerRow : ObservableObject
{
    [ObservableProperty]
    private bool _isPicked;

    [ObservableProperty]
    private string _linkedData = CleanupKeepText.WithData;

    private string _lastLinkedData = CleanupKeepText.WithData;

    partial void OnLinkedDataChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            LinkedData = _lastLinkedData;
            return;
        }

        _lastLinkedData = value;
    }

    public KeepPickerRow(string table, Guid id, string name)
    {
        Table = table;
        Id = id;
        Name = name;
    }

    public string Table { get; }

    public Guid Id { get; }

    public string Name { get; }
}
