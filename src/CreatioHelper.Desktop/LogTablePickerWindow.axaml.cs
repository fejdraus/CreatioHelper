using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CreatioHelper.ViewModels;

namespace CreatioHelper;

public partial class LogTablePickerWindow : Window
{
    public LogTablePickerWindow()
    {
        InitializeComponent();
        WireSorting();
    }

    public LogTablePickerWindow(LogTablePickerViewModel viewModel)
    {
        InitializeComponent();
        WireSorting();
        DataContext = viewModel;
    }

    private void WireSorting()
    {
        GridSorting.Use<LogTablePickerRow>(LogTablesGrid, LogTablePickerRow.Order,
            order => (DataContext as LogTablePickerViewModel)?.OrderBy(order));
    }

    private void AddButton_Click(object? sender, RoutedEventArgs e)
    {
        var picked = DataContext is LogTablePickerViewModel viewModel
            ? viewModel.Picked
            : new List<string>();
        Close(picked);
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}
