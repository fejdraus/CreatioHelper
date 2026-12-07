using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.ViewModels;

namespace CreatioHelper;

public partial class KeepPickerWindow : Window
{
    public KeepPickerWindow()
    {
        InitializeComponent();
    }

    public KeepPickerWindow(KeepPickerViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void Records_Loaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not DataGrid grid)
        {
            return;
        }

        GridSorting.Use<KeepPickerRow>(grid, KeepPickerRow.Order,
            order => (DataContext as KeepPickerViewModel)?.OrderBy(order));
    }

    private void Records_LoadingRow(object? sender, DataGridRowEventArgs e)
    {
        if (DataContext is KeepPickerViewModel viewModel)
        {
            viewModel.NoteRowRealized(e.Row.Index);
        }
    }

    private void AddButton_Click(object? sender, RoutedEventArgs e)
    {
        var picked = DataContext is KeepPickerViewModel viewModel
            ? viewModel.Picked
            : new List<CleanupKeepEntry>();
        Close(picked);
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}
