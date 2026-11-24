using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Shared.Interfaces;

namespace CreatioHelper.ViewModels;

public partial class ScriptsViewModel : ObservableObject
{
    private readonly IOutputWriter _output;
    private readonly IWindowsFeaturesService _windowsFeatures;
    private readonly IModuleCleanupService _moduleCleanup;
    private readonly ITerrasoftSvnCleanupService _svnCleanup;
    private readonly Func<string?> _sitePathProvider;

    public event EventHandler? NavigateToLog;

    [ObservableProperty]
    private bool _isEnablingFeatures;

    [ObservableProperty]
    private double _featuresProgress;

    [ObservableProperty]
    private bool _canRunSiteTools;

    public string? SiteToolsHint => CanRunSiteTools ? null : "Select a site first";

    partial void OnCanRunSiteToolsChanged(bool value)
    {
        OnPropertyChanged(nameof(SiteToolsHint));
    }

    public ScriptsViewModel(
        IOutputWriter output,
        IWindowsFeaturesService windowsFeatures,
        IModuleCleanupService moduleCleanup,
        ITerrasoftSvnCleanupService svnCleanup,
        Func<string?> sitePathProvider)
    {
        _output = output;
        _windowsFeatures = windowsFeatures;
        _moduleCleanup = moduleCleanup;
        _svnCleanup = svnCleanup;
        _sitePathProvider = sitePathProvider;
    }

    [RelayCommand]
    private async Task RunWindowsFeaturesAsync()
    {
        _output.Clear();
        _output.WriteSeparator("Windows features");
        FeaturesProgress = 0;
        IsEnablingFeatures = true;
        try
        {
            var progress = new Progress<double>(percent => FeaturesProgress = percent);
            await _windowsFeatures.EnableCreatioFeaturesAsync(progress);
        }
        finally
        {
            IsEnablingFeatures = false;
        }

        NavigateToLog?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task RunModuleCleanupAsync()
    {
        var sitePath = _sitePathProvider();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            _output.WriteLine("[ERROR] Site path is not configured.");
            return;
        }

        _output.Clear();
        _output.WriteSeparator("Module cleanup");
        NavigateToLog?.Invoke(this, EventArgs.Empty);
        _output.WriteLine("[INFO] Removing redundant module records...");
        await _moduleCleanup.CleanupAsync(sitePath);
    }

    [RelayCommand]
    private async Task RunSvnCleanupAsync()
    {
        var sitePath = _sitePathProvider();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            _output.WriteLine("[ERROR] Site path is not configured.");
            return;
        }

        _output.Clear();
        _output.WriteSeparator("SVN settings cleanup");
        NavigateToLog?.Invoke(this, EventArgs.Empty);
        _output.WriteLine("[INFO] Removing Terrasoft SVN settings from Crt* packages...");
        await Task.Run(() => _svnCleanup.CleanupAsync(sitePath));
    }
}
