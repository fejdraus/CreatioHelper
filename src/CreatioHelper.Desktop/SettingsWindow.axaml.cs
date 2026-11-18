using System;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Services.Updates;
using CreatioHelper.Domain.Enums;
using CreatioHelper.ViewModels;

namespace CreatioHelper;

public partial class SettingsWindow : Window
{
    private readonly SettingsWindowViewModel _viewModel;
    private readonly IUpdateService? _updateService;
    private readonly Services.IOperationsService? _operationsService;

    public SettingsWindow()
    {
        InitializeComponent();
        _viewModel = new SettingsWindowViewModel();
        DataContext = _viewModel;
        StartLogoAnimation();
    }

    private DispatcherTimer? _logoTimer;
    private readonly System.Diagnostics.Stopwatch _logoClock = new();

    private void StartLogoAnimation()
    {
        _logoClock.Start();
        _logoTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnLogoTick);
        _logoTimer.Start();
        Closed += (_, _) => _logoTimer?.Stop();
    }

    private void OnLogoTick(object? sender, EventArgs e)
    {
        var seconds = _logoClock.Elapsed.TotalSeconds;
        Ring1.RenderTransform = new RotateTransform(seconds / 2d % 1d * 360d);
        Ring2.RenderTransform = new RotateTransform(360d - seconds / 1.5d % 1d * 360d);
    }

    public SettingsWindow(bool updateCheckEnabled, UpdateChannel updateChannel, int orphanProbeLanes, bool suspendUpdateTriggersOnRepoint, bool restoreDisabledIndexes, bool rebuildEmptyFilteredIndexes, IUpdateService updateService, Services.IOperationsService? operationsService = null)
    {
        InitializeComponent();
        _updateService = updateService;
        _operationsService = operationsService;
        _viewModel = new SettingsWindowViewModel
        {
            UpdateCheckEnabled = updateCheckEnabled,
            UpdateChannel = updateChannel,
            OrphanProbeLanes = orphanProbeLanes,
            SuspendUpdateTriggersOnRepoint = suspendUpdateTriggersOnRepoint,
            RestoreDisabledIndexes = restoreDisabledIndexes,
            RebuildEmptyFilteredIndexes = rebuildEmptyFilteredIndexes,
            CurrentVersion = updateService.CurrentVersion,
            LatestVersion = updateService.LastSeenVersion,
        };
        DataContext = _viewModel;
        StartLogoAnimation();

        ApplyUpdateState(updateService.State);
        updateService.StateChanged += OnUpdateServiceStateChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        if (_operationsService is not null)
        {
            _operationsService.PropertyChanged += OnOperationsServicePropertyChanged;
        }

        Closed += (_, _) =>
        {
            updateService.StateChanged -= OnUpdateServiceStateChanged;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            if (_operationsService is not null)
            {
                _operationsService.PropertyChanged -= OnOperationsServicePropertyChanged;
            }
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsWindowViewModel.UpdateChannel))
        {
            _viewModel.ActionButtonText = "Check for updates now";
            _viewModel.IsActionButtonEnabled = true;
            _viewModel.IsDownloadProgressVisible = false;
            _viewModel.DownloadProgressPercent = 0;
            _viewModel.IsUpdateAvailable = false;
            _viewModel.LatestVersion = null;
            _viewModel.CheckStatus = "Channel changed — click to check the selected channel.";
            _viewModel.IsStatusHighlighted = false;
        }
    }

    private void OnUpdateServiceStateChanged(object? sender, UpdateState state)
    {
        Dispatcher.UIThread.Post(() => ApplyUpdateState(state));
    }

    private bool IsOperationRunning => _operationsService?.IsBusy == true;

    private void OnOperationsServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Services.IOperationsService.IsBusy))
        {
            return;
        }

        var state = _updateService?.State;
        if (state is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => ApplyUpdateState(state));
    }

    private void ApplyUpdateState(UpdateState state)
    {
        switch (state)
        {
            case UpdateState.Checking:
                _viewModel.IsUpdateAvailable = false;
                _viewModel.IsCheckInFlight = true;
                _viewModel.CheckStatus = null;
                _viewModel.IsStatusHighlighted = false;
                _viewModel.ActionButtonText = "Checking…";
                _viewModel.IsActionButtonEnabled = false;
                _viewModel.IsDownloadProgressVisible = false;
                _viewModel.IsDownloadIndeterminate = false;
                break;

            case UpdateState.Available available:
                _viewModel.IsUpdateAvailable = true;
                _viewModel.IsCheckInFlight = false;
                _viewModel.LatestVersion = available.Version;
                _viewModel.CheckStatus = IsOperationRunning
                    ? "Update available - finish the running operation before installing"
                    : null;
                _viewModel.IsStatusHighlighted = IsOperationRunning;
                _viewModel.ActionButtonText = "Install update now";
                _viewModel.IsActionButtonEnabled = !IsOperationRunning;
                _viewModel.IsDownloadProgressVisible = false;
                _viewModel.IsDownloadIndeterminate = false;
                _viewModel.DownloadProgressPercent = 0;
                break;

            case UpdateState.Downloading downloading:
                _viewModel.IsUpdateAvailable = true;
                _viewModel.IsCheckInFlight = false;
                _viewModel.LatestVersion = downloading.Version;
                _viewModel.CheckStatus = null;
                _viewModel.IsStatusHighlighted = false;
                var hasProgress = downloading.Percent >= 1;
                _viewModel.ActionButtonText = hasProgress ? $"Downloading {downloading.Percent:F0}%" : "Downloading…";
                _viewModel.IsActionButtonEnabled = false;
                _viewModel.IsDownloadProgressVisible = true;
                _viewModel.IsDownloadIndeterminate = !hasProgress;
                _viewModel.DownloadProgressPercent = downloading.Percent;
                break;

            case UpdateState.Ready ready:
                _viewModel.IsUpdateAvailable = true;
                _viewModel.IsCheckInFlight = false;
                _viewModel.LatestVersion = ready.Version;
                _viewModel.CheckStatus = IsOperationRunning
                    ? "Update downloaded - finish the running operation before restarting"
                    : null;
                _viewModel.IsStatusHighlighted = IsOperationRunning;
                _viewModel.ActionButtonText = "Restart and apply update";
                _viewModel.IsActionButtonEnabled = !IsOperationRunning;
                _viewModel.IsDownloadProgressVisible = false;
                _viewModel.IsDownloadIndeterminate = false;
                _viewModel.DownloadProgressPercent = 100;
                break;

            case UpdateState.Idle idle:
                _viewModel.IsUpdateAvailable = false;
                _viewModel.IsCheckInFlight = false;
                _viewModel.IsDownloadProgressVisible = false;
                _viewModel.IsDownloadIndeterminate = false;
                _viewModel.DownloadProgressPercent = 0;
                _viewModel.ActionButtonText = "Check for updates now";
                _viewModel.IsActionButtonEnabled = true;
                if (!string.IsNullOrEmpty(idle.Error))
                {
                    _viewModel.CheckStatus = $"Check failed: {idle.Error}";
                    _viewModel.IsStatusHighlighted = false;
                }
                else if (idle.NotAvailable)
                {
                    if (_updateService is not null && !string.IsNullOrEmpty(_updateService.LastSeenVersion))
                    {
                        _viewModel.LatestVersion = _updateService.LastSeenVersion;
                    }
                    _viewModel.CheckStatus = null;
                    _viewModel.IsStatusHighlighted = false;
                }
                else
                {
                    if (_updateService is not null && !string.IsNullOrEmpty(_updateService.LastSeenVersion))
                    {
                        _viewModel.LatestVersion = _updateService.LastSeenVersion;
                    }
                    _viewModel.CheckStatus = null;
                    _viewModel.IsStatusHighlighted = false;
                }
                break;

            case UpdateState.Disabled:
                _viewModel.IsCheckInFlight = false;
                _viewModel.CheckStatus = "Update checks are disabled";
                _viewModel.IsStatusHighlighted = false;
                _viewModel.ActionButtonText = "Check for updates now";
                _viewModel.IsActionButtonEnabled = false;
                _viewModel.IsDownloadProgressVisible = false;
                break;
        }
    }

    private void OkButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(new SettingsResult
        {
            UpdateCheckEnabled = _viewModel.UpdateCheckEnabled,
            UpdateChannel = _viewModel.UpdateChannel,
            OrphanProbeLanes = _viewModel.OrphanProbeLanes,
            SuspendUpdateTriggersOnRepoint = _viewModel.SuspendUpdateTriggersOnRepoint,
            RestoreDisabledIndexes = _viewModel.RestoreDisabledIndexes,
            RebuildEmptyFilteredIndexes = _viewModel.RebuildEmptyFilteredIndexes,
        });
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }

    private async void ActionButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_updateService is null)
        {
            return;
        }

        if (IsOperationRunning && _updateService.State is UpdateState.Available or UpdateState.Ready)
        {
            return;
        }

        switch (_updateService.State)
        {
            case UpdateState.Available:
                try
                {
                    _ = _updateService.DownloadAndInstallAsync();
                }
                catch
                {
                    // Surfaced via state events.
                }
                break;

            case UpdateState.Ready:
                _updateService.QuitAndApply();
                break;

            default:
                try
                {
                    await _updateService.CheckNowAsync(explicitly: true, channelOverride: _viewModel.UpdateChannel);
                }
                catch
                {
                    // Surfaced via state events.
                }
                break;
        }
    }
}

public class SettingsResult
{
    public bool UpdateCheckEnabled { get; set; }
    public UpdateChannel UpdateChannel { get; set; }
    public int OrphanProbeLanes { get; set; }

    public bool SuspendUpdateTriggersOnRepoint { get; set; }

    public bool RestoreDisabledIndexes { get; set; }

    public bool RebuildEmptyFilteredIndexes { get; set; }
}
