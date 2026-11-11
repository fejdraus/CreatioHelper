using System.Collections.Generic;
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
