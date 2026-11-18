using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using CreatioHelper.Domain.Enums;

namespace CreatioHelper.ViewModels;

public class SettingsWindowViewModel : INotifyPropertyChanged
{
    private bool _updateCheckEnabled = true;
    private UpdateChannel _updateChannel = UpdateChannel.Beta;
    private string _currentVersion = string.Empty;
    private string? _latestVersion;
    private string? _checkStatus;
    private bool _isCheckInFlight;
    private bool _isStatusHighlighted;
    private bool _isUpdateAvailable;
    private string _actionButtonText = "Check for updates now";
    private bool _isActionButtonEnabled = true;
    private bool _isDownloadProgressVisible;
    private double _downloadProgressPercent;
    private bool _isDownloadIndeterminate;
    private int _orphanProbeLanes = 4;
    private bool _suspendUpdateTriggersOnRepoint;
    private bool _restoreDisabledIndexes;
    private bool _rebuildEmptyFilteredIndexes;

    public IReadOnlyList<UpdateChannel> AvailableChannels { get; } = new[] { UpdateChannel.Stable, UpdateChannel.Beta };

    public bool UpdateCheckEnabled
    {
        get => _updateCheckEnabled;
        set
        {
            if (_updateCheckEnabled == value)
            {
                return;
            }
            _updateCheckEnabled = value;
            OnPropertyChanged();
        }
    }

    public UpdateChannel UpdateChannel
    {
        get => _updateChannel;
        set
        {
            if (_updateChannel == value)
            {
                return;
            }
            _updateChannel = value;
            OnPropertyChanged();
        }
    }

    public string CurrentVersion
    {
        get => _currentVersion;
        set
        {
            if (_currentVersion == value)
            {
                return;
            }
            _currentVersion = value;
            OnPropertyChanged();
        }
    }

    public string? LatestVersion
    {
        get => _latestVersion;
        set
        {
            if (_latestVersion == value)
            {
                return;
            }
            _latestVersion = value;
            OnPropertyChanged();
        }
    }

    public string? CheckStatus
    {
        get => _checkStatus;
        set
        {
            if (_checkStatus == value)
            {
                return;
            }
            _checkStatus = value;
            OnPropertyChanged();
        }
    }

    public bool IsCheckInFlight
    {
        get => _isCheckInFlight;
        set
        {
            if (_isCheckInFlight == value)
            {
                return;
            }
            _isCheckInFlight = value;
            OnPropertyChanged();
        }
    }

    public bool IsUpdateAvailable
    {
        get => _isUpdateAvailable;
        set
        {
            if (_isUpdateAvailable == value)
            {
                return;
            }
            _isUpdateAvailable = value;
            OnPropertyChanged();
        }
    }

    public bool IsStatusHighlighted
    {
        get => _isStatusHighlighted;
        set
        {
            if (_isStatusHighlighted == value)
            {
                return;
            }
            _isStatusHighlighted = value;
            OnPropertyChanged();
        }
    }

    public string ActionButtonText
    {
        get => _actionButtonText;
        set
        {
            if (_actionButtonText == value)
            {
                return;
            }
            _actionButtonText = value;
            OnPropertyChanged();
        }
    }

    public bool IsActionButtonEnabled
    {
        get => _isActionButtonEnabled;
        set
        {
            if (_isActionButtonEnabled == value)
            {
                return;
            }
            _isActionButtonEnabled = value;
            OnPropertyChanged();
        }
    }

    public bool IsDownloadProgressVisible
    {
        get => _isDownloadProgressVisible;
        set
        {
            if (_isDownloadProgressVisible == value)
            {
                return;
            }
            _isDownloadProgressVisible = value;
            OnPropertyChanged();
        }
    }

    public double DownloadProgressPercent
    {
        get => _downloadProgressPercent;
        set
        {
            if (_downloadProgressPercent == value)
            {
                return;
            }
            _downloadProgressPercent = value;
            OnPropertyChanged();
        }
    }

    public bool IsDownloadIndeterminate
    {
        get => _isDownloadIndeterminate;
        set
        {
            if (_isDownloadIndeterminate == value)
            {
                return;
            }
            _isDownloadIndeterminate = value;
            OnPropertyChanged();
        }
    }

    public int OrphanProbeLanes
    {
        get => _orphanProbeLanes;
        set
        {
            if (_orphanProbeLanes == value)
            {
                return;
            }
            _orphanProbeLanes = value;
            OnPropertyChanged();
        }
    }

    public bool RebuildEmptyFilteredIndexes
    {
        get => _rebuildEmptyFilteredIndexes;
        set
        {
            if (_rebuildEmptyFilteredIndexes == value)
            {
                return;
            }
            _rebuildEmptyFilteredIndexes = value;
            OnPropertyChanged();
        }
    }

    public bool RestoreDisabledIndexes
    {
        get => _restoreDisabledIndexes;
        set
        {
            if (_restoreDisabledIndexes == value)
            {
                return;
            }
            _restoreDisabledIndexes = value;
            OnPropertyChanged();
        }
    }

    public bool SuspendUpdateTriggersOnRepoint
    {
        get => _suspendUpdateTriggersOnRepoint;
        set
        {
            if (_suspendUpdateTriggersOnRepoint == value)
            {
                return;
            }
            _suspendUpdateTriggersOnRepoint = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
