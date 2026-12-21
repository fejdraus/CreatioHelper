using Avalonia.Controls;
using Avalonia.Interactivity;
using CreatioHelper.ViewModels;

namespace CreatioHelper;

public partial class CleanupOptionsWindow : Window
{
    public CleanupOptionsWindow()
    {
        InitializeComponent();
    }

    public CleanupOptionsWindow(CleanupOptionsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void OkButton_Click(object? sender, RoutedEventArgs e)
    {
        Close((DataContext as CleanupOptionsViewModel)?.Choice(false));
    }

    private void RunNowButton_Click(object? sender, RoutedEventArgs e)
    {
        Close((DataContext as CleanupOptionsViewModel)?.Choice(true));
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}
