using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Infrastructure.Services.Database.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Services;
using CreatioHelper.Shared.Interfaces;
using CreatioHelper.Shared.Utils;

namespace CreatioHelper.ViewModels;

public sealed partial class CleanupViewModel : ObservableObject
{
    private readonly IDbSchemaIntrospector _introspector;
    private readonly ICleanupClassifier _classifier;
    private readonly ICleanupPlanner _planner;
    private readonly ICleanupKeepResolver _keepResolver;
    private readonly ICleanupKeepStore _keepStore;
    private readonly ICleanupOverrideStore _overrideStore;
    private readonly ICleanupExecutor _executor;
    private readonly ICleanupDecisionStore _decisions;
    private readonly ICleanupSettingsProfileStore _settingsProfiles;
    private readonly IConnectionStringsEditor _connectionStrings;
    private readonly IDialogService _dialogs;
    private readonly IOutputWriter _output;
    private readonly IOperationsService _operations;
    private readonly Func<string?> _resolveSitePath;
    private readonly Func<ServerInfo?> _resolveLocalServer;

    private SchemaIntrospectionResult? _introspection;
    private CleanupOpenRun? _storedRun;
    private IReadOnlyList<CleanupTableClassification> _classes = Array.Empty<CleanupTableClassification>();
    private CleanupPlan? _plan;
    private CleanupProfile? _profile;
    private string _savedSignature = string.Empty;
    private bool _rootsChosenByOwner;
    private bool _syncingSections;
    private readonly HashSet<string> _keptBySection = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CleanupKeepEntry> _manualKeeps = new();
    private readonly Dictionary<string, Guid> _repointTargets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _declaredLogs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<CleanupLogTableRow> _visibleLogTables = new();

    private readonly Dictionary<string, bool> _keepDataChoice = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _storedRoots = new();
    private int _lastTracedStep;
    private int _runEpoch;
    private Avalonia.Threading.DispatcherTimer? _liveRunWatch;
    public static string ExecutionLogPath { get; } = "cleanup-log.txt";

    public static string WarningsLogPath { get; } = "cleanup-warnings.txt";

    public static string RunReportLogPath { get; } = "cleanup-report.txt";
    private readonly ObservableCollection<CleanupTableRow> _visibleTables = new();
    private bool _tablesStale;
    private bool _sectionsStale;
    private bool _keepsStale;
    private readonly ObservableCollection<CleanupSectionRow> _visibleSections = new();
    private readonly ObservableCollection<CleanupKeepRow> _visibleKeeps = new();
    private const string AccountTable = "Account";
    private readonly HashSet<string> _droppedKeeps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _releasedNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CleanupOverrideAction> _savedOverrides = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, CleanupRowFilter> _savedFilters = new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _persistGate = new(1, 1);
    private Task _persistInFlight = Task.CompletedTask;

    private CleanupDecisions? _persistedDecisions;

    private bool _persistFailureReported;

    private bool _applyingStoredState;

    private int _siteGeneration;
    private int _runWatchIssued;
    private int _runWatchApplied;
    private Comparison<CleanupTableRow>? _tableOrder;
    private Comparison<CleanupSectionRow>? _sectionOrder;
    private Comparison<CleanupKeepRow>? _keepOrder;
    private Comparison<CleanupLogTableRow>? _logTableOrder;
    private readonly HashSet<string> _touchedOptions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _profilesOfFilesChecked = new(StringComparer.OrdinalIgnoreCase);


    [ObservableProperty]
    private string _databaseName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    [NotifyPropertyChangedFor(nameof(CanBuildPlan))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyPropertyChangedFor(nameof(CanApplySettingsProfile))]
    [NotifyPropertyChangedFor(nameof(CanResetRun))]
    [NotifyPropertyChangedFor(nameof(CanContinueCleanup))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _showOnlyUndecided = true;

    [ObservableProperty]
    private string? _generalConditionWarning;

    [ObservableProperty]
    private int _emptiedTables;

    [ObservableProperty]
    private int _thinnedTables;

    [ObservableProperty]
    private int _untouchedTables;

    [ObservableProperty]
    private int _untouchedSystemTables;


    [ObservableProperty]
    private string _sectionFilter = string.Empty;

    [ObservableProperty]
    private string _tableFilter = string.Empty;

    [ObservableProperty]
    private string _keepFilter = string.Empty;

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProgressBar))]
    [NotifyPropertyChangedFor(nameof(ProgressValue))]
    [NotifyPropertyChangedFor(nameof(CanResetRun))]
    [NotifyPropertyChangedFor(nameof(CanContinueCleanup))]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResetRun))]
    [NotifyPropertyChangedFor(nameof(CanContinueCleanup))]
    [NotifyPropertyChangedFor(nameof(CanBuildPlan))]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    private bool _hasOpenRun;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanContinueCleanup))]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    private string? _openRunIsStuck;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProgressBar))]
    [NotifyPropertyChangedFor(nameof(ProgressValue))]
    [NotifyPropertyChangedFor(nameof(CanResetRun))]
    [NotifyPropertyChangedFor(nameof(CanContinueCleanup))]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    [NotifyPropertyChangedFor(nameof(CanBuildPlan))]
    private bool _hasLiveRunElsewhere;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanContinueCleanup))]
    private bool _isContinuation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanContinueCleanup))]
    private bool _hasStoredPlan;

    [ObservableProperty]
    private bool _saveExecutionLogToFile;

    [ObservableProperty]
    private bool _executionLogAutoScroll = true;

    [ObservableProperty]
    private bool _executionLogWrap;

    [ObservableProperty]
    private bool _warningsAutoScroll = true;

    [ObservableProperty]
    private bool _warningsWrap = true;

    [ObservableProperty]
    private bool _runReportAutoScroll = true;

    [ObservableProperty]
    private bool _runReportWrap = true;

    [ObservableProperty]
    private bool _saveWarningsToFile;

    [ObservableProperty]
    private bool _saveRunReportToFile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProgressBar))]
    [NotifyPropertyChangedFor(nameof(ProgressValue))]
    private bool _isBuilding;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    private bool _hasUnsavedDecisions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    [NotifyPropertyChangedFor(nameof(CanBuildPlan))]
    private bool _planMatchesDecisions;

    [ObservableProperty]
    private string _runStateText = string.Empty;

    [ObservableProperty]
    private string _runStateLabel = string.Empty;

    [ObservableProperty]
    private string _runStepsText = string.Empty;

    [ObservableProperty]
    private string _runOperationsText = string.Empty;

    [ObservableProperty]
    private string _runElapsedText = string.Empty;

    [ObservableProperty]
    private string _runCurrentText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRunNote))]
    private string _runNoteText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    private bool _isPreparing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressValue))]
    private double _buildProgress;


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressValue))]
    private double _runProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProgressBar))]
    [NotifyPropertyChangedFor(nameof(ProgressValue))]
    private bool _isMaintaining;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressValue))]
    private double _maintenanceProgress;


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    private bool _confirmExecute;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    private bool _planWaitsForRepointTargets;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    private bool _planHasSteps;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplySettingsProfile))]
    private bool _planWasBuilt;

    [ObservableProperty]
    private bool _emptyLogTables;

    [ObservableProperty]
    private bool _emptyProcessState;

    partial void OnEmptyLogTablesChanged(bool value)
    {
        MarkOptionTouched("EmptyLogTables");
        MarkDecisionsChanged();
        Report(value
            ? "journals are emptied whole by the plan"
            : "journals are left alone: no step empties them, they can still lose rows linked to deleted records");
    }

    partial void OnEmptyProcessStateChanged(bool value)
    {
        MarkOptionTouched("EmptyProcessState");
        MarkDecisionsChanged();
        Report(value
            ? "the state of process instances is emptied whole by the plan"
            : "the state of process instances is left alone: no step empties it, unfinished processes stay as they are");
    }

    [ObservableProperty]
    private bool _collectOrphans;

    partial void OnCollectOrphansChanged(bool value)
    {
        MarkOptionTouched("CollectOrphans");
        MarkDecisionsChanged();
        Report(value
            ? "orphan rows are collected: rows whose parent no longer exists are deleted, their dangling references cleared and their author moved to the chosen target"
            : "orphan rows are left alone: references that were already broken before this cleanup stay as they are");
    }

    [ObservableProperty]
    private CleanupAfterRun _afterRun = CleanupAfterRun.Nothing;

    [ObservableProperty]
    private CleanupBrokerChoice _broker = CleanupBrokerChoice.Leave;

    partial void OnAfterRunChanged(CleanupAfterRun value)
    {
        MarkOptionTouched(CleanupMaintenanceChoices.AfterRunOption);
        Report($"after the cleanup: {CleanupMaintenanceChoices.NameOf(value)}");
    }

    partial void OnBrokerChanged(CleanupBrokerChoice value)
    {
        MarkOptionTouched(CleanupMaintenanceChoices.BrokerOption);
        Report($"Service Broker after the cleanup: {CleanupMaintenanceChoices.NameOf(value)}");
    }

    [ObservableProperty]
    private CleanupSectionRow? _selectedSection;

    [ObservableProperty]
    private CleanupKeepRow? _selectedKeepRow;

    public List<CleanupKeepRow> KeepRows { get; } = new();

    public List<CleanupTableRow> TableRows { get; } = new();

    public ObservableCollection<string> Warnings { get; } = new();

    public List<CleanupSectionRow> SectionRows { get; } = new();

    public ObservableCollection<string> RunReport { get; } = new();

    public ObservableCollection<string> ExecutionLog { get; } = new();

    public bool ShowProgressBar => IsBuilding || IsRunning || IsMaintaining || HasLiveRunElsewhere;

    public double ProgressValue => IsBuilding ? BuildProgress : IsMaintaining ? MaintenanceProgress : RunProgress;

    public IReadOnlyList<string> KeepChoices { get; } = CleanupKeepText.Choices;

    public IReadOnlyList<string> TableChoices { get; } = new[] { "auto", "keep", "empty", "clean" };

    public CleanupViewModel(
        IDbSchemaIntrospector introspector,
        ICleanupClassifier classifier,
        ICleanupPlanner planner,
        ICleanupKeepResolver keepResolver,
        ICleanupKeepStore keepStore,
        ICleanupOverrideStore overrideStore,
        ICleanupExecutor executor,
        ICleanupDecisionStore decisions,
        ICleanupSettingsProfileStore settingsProfiles,
        IConnectionStringsEditor connectionStrings,
        IDialogService dialogs,
        IOutputWriter output,
        IOperationsService operations,
        Func<string?> resolveSitePath,
        Func<ServerInfo?> resolveLocalServer)
    {
        _introspector = introspector;
        _classifier = classifier;
        _planner = planner;
        _keepResolver = keepResolver;
        _keepStore = keepStore;
        _overrideStore = overrideStore;
        _executor = executor;
        _decisions = decisions;
        _settingsProfiles = settingsProfiles;
        _connectionStrings = connectionStrings;
        _dialogs = dialogs;
        _output = output;
        _operations = operations;
        _resolveSitePath = resolveSitePath;
        _resolveLocalServer = resolveLocalServer;
        WatchCollectionForFile(Warnings, WarningsLogPath, () => SaveWarningsToFile, () => SaveWarningsToFile = false);
        WatchCollectionForFile(RunReport, RunReportLogPath, () => SaveRunReportToFile, () => SaveRunReportToFile = false);
    }

    private async Task<bool> StopSiteAsync()
    {
        var local = _resolveLocalServer();
        if (local is null
            || (string.IsNullOrWhiteSpace(local.SiteName)
                && string.IsNullOrWhiteSpace(local.PoolName)
                && string.IsNullOrWhiteSpace(local.ServiceName)))
        {
            Report("nothing of this machine is selected to serve this database, so nothing was stopped: stop by hand every node that serves it, or the rows it writes break the plan this run was built from");
            return true;
        }

        string sitePath = _resolveSitePath() ?? string.Empty;
        Report($"stopping what serves this database, and waiting until it is fully stopped, so that the database does not change between the plan and the run: {Describe(local)}");
        bool stopped = await _operations.StopLocalServerAsync(local, sitePath, local.ServiceName);
        if (!stopped)
        {
            Report($"the cleanup does not go on: {Describe(local)} did not reach the stopped state, and a running site writes rows the plan cannot see. The output of the Deployment tab says which one refused");
            return false;
        }

        Report("it stays stopped when the cleanup finishes: start it by hand once the database is the way its owner wants it");
        return true;
    }

    private static string Describe(ServerInfo server)
    {
        if (!string.IsNullOrWhiteSpace(server.ServiceName))
        {
            return $"service {server.ServiceName}";
        }

        if (string.IsNullOrWhiteSpace(server.SiteName))
        {
            return $"pool {server.PoolName}, the site itself is left alone because this one is an application nested in it";
        }

        return $"site {server.SiteName}, pool {server.PoolName}";
    }

    private void Report(string message)
    {
        _output.WriteLine("[cleanup] " + message);
        string line = $"{DateTime.Now:HH:mm:ss}  {message}";
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            AddExecutionLine(line);
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() => AddExecutionLine(line));
    }

    private void AddExecutionLine(string line)
    {
        lock (_runLogBuffer)
        {
            _runLogBuffer.Add(line);
        }

        if (_activeRunId != Guid.Empty)
        {
            _ = FlushRunLogAsync(false);
        }

        ExecutionLog.Add(line);
        WriteExecutionLogLine(line);
    }

    public ObservableCollection<CleanupTableRow> VisibleTableRows => _visibleTables;

    public ObservableCollection<CleanupLogTableRow> LogTableRows { get; } = new();

    [ObservableProperty]
    private string _logTableFilter = string.Empty;

    partial void OnLogTableFilterChanged(string value)
    {
        RefreshVisibleLogTables();
    }

    public ObservableCollection<CleanupLogTableRow> VisibleLogTableRows => _visibleLogTables;

    private void RefreshVisibleLogTables()
    {
        var wanted = LogTableRows.Where(row => Matches(LogTableFilter, row.Table, row.Rule)).ToList();
        if (_logTableOrder is not null)
        {
            wanted.Sort(_logTableOrder);
        }

        _visibleLogTables.Clear();
        foreach (var row in wanted)
        {
            _visibleLogTables.Add(row);
        }
    }

    public IReadOnlyList<CleanupTableInfo> TablesOutsideLogList()
    {
        if (_introspection is null)
        {
            return new List<CleanupTableInfo>();
        }

        var listed = new HashSet<string>(LogTableRows.Select(row => row.Table), StringComparer.OrdinalIgnoreCase);
        return _introspection.Tables
            .Where(table => !listed.Contains(table.Name))
            .OrderByDescending(table => table.Rows)
            .ToList();
    }

    public string RuleOf(string table)
    {
        var found = _classes?.FirstOrDefault(entry => string.Equals(entry.Table, table, StringComparison.OrdinalIgnoreCase));
        return found is null ? string.Empty : found.Rule;
    }

    public string ClassOf(string table)
    {
        var found = _classes?.FirstOrDefault(entry => string.Equals(entry.Table, table, StringComparison.OrdinalIgnoreCase));
        return found is null ? "Unknown" : found.Class.ToString();
    }

    public void DeclareLogTables(IReadOnlyList<string> tables)
    {
        int added = 0;
        foreach (var table in tables)
        {
            if (LogTableRows.Any(row => string.Equals(row.Table, table, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _declaredLogs.Add(table);
            var info = _introspection?.Tables.FirstOrDefault(entry => string.Equals(entry.Name, table, StringComparison.OrdinalIgnoreCase));
            AddLogTableRow(new CleanupLogTableRow(
                table,
                info?.Rows ?? 0,
                Math.Round(info?.SizeMb ?? 0, 1),
                "added by the owner",
                true));
            added++;
        }

        if (added == 0)
        {
            return;
        }

        RefreshVisibleLogTables();
        MarkDecisionsChanged();
        Report($"{added} table(s) are treated as journals: they are emptied whole when journals are emptied");
    }

    [RelayCommand]
    private void DropLogTable(CleanupLogTableRow? row)
    {
        if (row is null || !row.AddedByOwner)
        {
            return;
        }

        _declaredLogs.Remove(row.Table);
        row.PropertyChanged -= OnLogTableRowChanged;
        LogTableRows.Remove(row);
        RefreshVisibleLogTables();
        MarkDecisionsChanged();
        Report($"{row.Table} is no longer treated as a journal");
    }

    private void AddLogTableRow(CleanupLogTableRow row)
    {
        row.Keep = _savedOverrides.TryGetValue(row.Table, out var decided) && decided == CleanupOverrideAction.Keep;
        row.PropertyChanged += OnLogTableRowChanged;
        LogTableRows.Add(row);
    }

    private void ClearLogTableRows()
    {
        foreach (var row in LogTableRows)
        {
            row.PropertyChanged -= OnLogTableRowChanged;
        }

        LogTableRows.Clear();
    }

    private void OnLogTableRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(CleanupLogTableRow.Keep) || sender is not CleanupLogTableRow row)
        {
            return;
        }

        bool known = _savedOverrides.TryGetValue(row.Table, out var stored);
        if (row.Keep)
        {
            if (known && stored == CleanupOverrideAction.Keep)
            {
                return;
            }

            _savedOverrides[row.Table] = CleanupOverrideAction.Keep;
        }
        else
        {
            if (!known || stored != CleanupOverrideAction.Keep)
            {
                return;
            }

            _savedOverrides.Remove(row.Table);
        }

        var tableRow = TableRows.FirstOrDefault(entry => string.Equals(entry.Table, row.Table, StringComparison.OrdinalIgnoreCase));
        if (tableRow is not null)
        {
            tableRow.Decision = row.Keep ? "keep" : "auto";
        }

        MarkDecisionsChanged();
    }

    public bool IsIdle => !IsBusy;

    public bool CanBuildPlan => !IsBusy && !HasLiveRunElsewhere && !HasOpenRun && FilterProblem is null;

    public string? FilterProblem
    {
        get
        {

            foreach (var row in TableRows)
            {
                string? problem = CleanupRowFilterText.DescribeProblem(row.FilterOperator, row.FilterDate, row.FilterMaxRows, row.FilterKeepNewest);
                if (problem is not null)
                {
                    return $"the condition of {row.Table} is not finished: {problem}";
                }
            }

            return null;
        }
    }

    public bool CanResetRun => HasOpenRun && !IsRunning && !IsBusy;

    public bool CanContinueCleanup => HasStoredPlan && !IsRunning && !IsBusy && !IsContinuation && !HasLiveRunElsewhere && OpenRunIsStuck is null;

    public bool CanRunCleanup => ConfirmExecute && !IsBusy && !IsRunning && !IsPreparing && !HasUnsavedDecisions && PlanMatchesDecisions && PlanHasSteps && !HasLiveRunElsewhere && OpenRunIsStuck is null && FilterProblem is null;

    public ObservableCollection<CleanupSectionRow> VisibleSectionRows => _visibleSections;

    public ObservableCollection<CleanupKeepRow> VisibleKeepRows => _visibleKeeps;

    private const int SectionsTab = 0;
    private const int KeepTab = 1;
    private const int TablesTab = 3;

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == SectionsTab && _sectionsStale)
        {
            RefreshVisibleSections();
        }
        else if (value == KeepTab && _keepsStale)
        {
            RefreshVisibleKeeps();
        }
        else if (value == TablesTab && _tablesStale)
        {
            RefreshVisibleTables();
        }
    }

    public void StartStallWatch()
    {
        _ = Task.Run(() =>
        {
            try
            {
                var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder("Data Source=.;Initial Catalog=none");
                _ = builder.ConnectionString;
            }
            catch (Exception ex)
            {
                Report("warm-up of the database driver failed: " + ex.Message);
            }
        });

        var since = System.Diagnostics.Stopwatch.StartNew();
        int gen0 = GC.CollectionCount(0);
        int gen1 = GC.CollectionCount(1);
        int gen2 = GC.CollectionCount(2);
        var timer = new Avalonia.Threading.DispatcherTimer(
            TimeSpan.FromMilliseconds(50),
            Avalonia.Threading.DispatcherPriority.Send,
            (_, _) =>
            {
                double gap = since.Elapsed.TotalMilliseconds;
                since.Restart();
                int newGen0 = GC.CollectionCount(0);
                int newGen1 = GC.CollectionCount(1);
                int newGen2 = GC.CollectionCount(2);
                int d0 = newGen0 - gen0;
                int d1 = newGen1 - gen1;
                int d2 = newGen2 - gen2;
                gen0 = newGen0;
                gen1 = newGen1;
                gen2 = newGen2;
                if (gap >= 250)
                {
                    Report($"the window could not answer for {gap:N0} ms at top priority; collections in that gap: {d0} gen0, {d1} gen1, {d2} gen2; heap {GC.GetTotalMemory(false) / (1024 * 1024)} MB");
                }
            });
        timer.Start();
    }

    public void OrderTablesBy(Comparison<CleanupTableRow>? order)
    {
        _tableOrder = order;
        RefreshVisibleTables();
    }

    public void OrderSectionsBy(Comparison<CleanupSectionRow>? order)
    {
        _sectionOrder = order;
        RefreshVisibleSections();
    }

    public void OrderKeepsBy(Comparison<CleanupKeepRow>? order)
    {
        _keepOrder = order;
        RefreshVisibleKeeps();
    }

    public void OrderLogTablesBy(Comparison<CleanupLogTableRow>? order)
    {
        _logTableOrder = order;
        RefreshVisibleLogTables();
    }

    private void RefreshVisibleTables()
    {
        if (SelectedTabIndex != TablesTab)
        {
            _tablesStale = true;
            return;
        }

        _tablesStale = false;
        var wanted = (ShowOnlyUndecided && string.IsNullOrWhiteSpace(TableFilter)
                ? TableRows.Where(r => r.NeedsDecision || r.Planned || r.Decision != "auto")
                : TableRows)
            .Where(r => Matches(TableFilter, r.Table, r.TableClass, r.Rule, r.PlannedAction, r.CanSetLinkedData ? r.FilterLinkedData : string.Empty))
            .ToList();
        if (_tableOrder is not null)
        {
            wanted.Sort(_tableOrder);
        }

        if (_visibleTables.SequenceEqual(wanted))
        {
            return;
        }

        _visibleTables.Clear();
        foreach (var row in wanted)
        {
            _visibleTables.Add(row);
        }
    }

    private void RefreshVisibleSections()
    {
        if (SelectedTabIndex != SectionsTab)
        {
            _sectionsStale = true;
            return;
        }

        _sectionsStale = false;
        var wanted = (string.IsNullOrWhiteSpace(SectionFilter)
                ? SectionRows.Where(r => r.Rows > 0)
                : SectionRows)
            .Where(r => Matches(SectionFilter, r.Table, r.Captions, r.Marks, r.Reach))
            .ToList();
        if (_sectionOrder is not null)
        {
            wanted.Sort(_sectionOrder);
        }

        if (_visibleSections.SequenceEqual(wanted))
        {
            return;
        }

        var chosenSection = SelectedSection;
        _visibleSections.Clear();
        foreach (var row in wanted)
        {
            _visibleSections.Add(row);
        }

        if (chosenSection is not null && wanted.Contains(chosenSection))
        {
            SelectedSection = chosenSection;
        }
    }

    private void RefreshVisibleKeeps()
    {
        if (SelectedTabIndex != KeepTab)
        {
            _keepsStale = true;
            return;
        }

        _keepsStale = false;
        var wanted = KeepRows
            .Where(r => Matches(KeepFilter, r.Table, r.Name, r.Reason))
            .ToList();
        if (_keepOrder is not null)
        {
            wanted.Sort(_keepOrder);
        }

        if (_visibleKeeps.SequenceEqual(wanted))
        {
            return;
        }

        var chosenKeep = SelectedKeepRow;
        _visibleKeeps.Clear();
        foreach (var row in wanted)
        {
            _visibleKeeps.Add(row);
        }

        if (chosenKeep is not null && wanted.Contains(chosenKeep))
        {
            SelectedKeepRow = chosenKeep;
        }
    }

    private void OnTableRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(CleanupTableRow.FilterOperator)
            or nameof(CleanupTableRow.FilterDate)
            or nameof(CleanupTableRow.FilterMaxRows)
            or nameof(CleanupTableRow.FilterKeepNewest)
            or nameof(CleanupTableRow.FilterLinkedData))
        {
            if (sender is CleanupTableRow edited)
            {
                if (args.PropertyName == nameof(CleanupTableRow.FilterOperator)
                    && edited.FilterDate is null
                    && CleanupRowFilterText.Read(edited.FilterOperator) != CleanupDateOperator.None)
                {
                    edited.FilterDate = AsDay(DateTime.Today);
                    return;
                }

                string? problem = CleanupRowFilterText.DescribeProblem(edited.FilterOperator, edited.FilterDate, edited.FilterMaxRows, edited.FilterKeepNewest);
                if (problem is not null)
                {
                    Report($"{edited.Table}: {problem}, so the row condition it already has stays as it is");
                    RefreshFilterProblem();
                    return;
                }

                var filter = CleanupRowFilterText.Build(edited.FilterOperator, edited.FilterDate, edited.FilterMaxRows, edited.FilterKeepNewest, edited.FilterLinkedData);
                if (filter is null)
                {
                    if (_savedFilters.Remove(edited.Table))
                    {
                        Report($"{edited.Table}: the row condition is removed");
                    }
                }
                else
                {
                    _savedFilters[edited.Table] = filter;
                    Report($"{edited.Table}: {filter.Describe()}");
                }
            }

            RefreshFilterProblem();
            MarkDecisionsChanged();
            return;
        }

        if (args.PropertyName != nameof(CleanupTableRow.Decision))
        {
            return;
        }

        if (sender is CleanupTableRow changed)
        {
            bool reads = TryReadDecision(changed.Decision, out var decided);
            bool known = _savedOverrides.TryGetValue(changed.Table, out var stored);
            if (reads && known && stored == decided)
            {
                return;
            }

            if (!reads && !known)
            {
                return;
            }

            if (reads)
            {
                _savedOverrides[changed.Table] = decided;
            }
            else
            {
                _savedOverrides.Remove(changed.Table);
            }

            if (!_syncingSections)
            {
                SyncSectionKeep(changed.Table, string.Equals(changed.Decision, "keep", StringComparison.OrdinalIgnoreCase));
            }
        }

        MarkDecisionsChanged();
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => OnPropertyChanged(nameof(VisibleTableRows)),
            Avalonia.Threading.DispatcherPriority.Background);
    }

    private void AddKeepRow(CleanupKeepRow row)
    {
        row.PropertyChanged += OnKeepRowChanged;
        KeepRows.Add(row);
        row.CanRemove = Removable(row);
        RefreshKeepRemoval(row);
    }

    private void DropKeepRow(CleanupKeepRow row)
    {
        _releasedNames[row.Table + "|" + row.Id] = row.Name;
        row.PropertyChanged -= OnKeepRowChanged;
        KeepRows.Remove(row);
        _visibleKeeps.Remove(row);
        RefreshKeepRemoval(row);
    }

    private void LoadRepointTargets(IReadOnlyList<CleanupKeepEntry> stored)
    {
        _repointTargets.Clear();
        foreach (var entry in stored.Where(record => record.RepointTarget))
        {
            _repointTargets[entry.Table] = entry.Id;
        }
    }

    private void ApplyRepointTarget(CleanupKeepRow changed)
    {
        if (!changed.IsRepointTarget)
        {
            if (_repointTargets.TryGetValue(changed.Table, out var current) && current == changed.Id)
            {
                _repointTargets.Remove(changed.Table);
            }

            changed.CanRemove = Removable(changed);
            return;
        }

        _repointTargets[changed.Table] = changed.Id;
        foreach (var row in KeepRows)
        {
            if (row != changed && row.IsRepointTarget && string.Equals(row.Table, changed.Table, StringComparison.OrdinalIgnoreCase))
            {
                row.IsRepointTarget = false;
            }
        }

        changed.CanRemove = Removable(changed);
    }

    private static bool HeldByConfiguration(CleanupKeepRow row)
    {
        return CleanupKeepSurvival.HeldByConfiguration(row.Reason);
    }

    private bool Removable(CleanupKeepRow row)
    {
        if (row.Mandatory || row.IsRepointTarget)
        {
            return false;
        }

        return !IsLastAccount(row);
    }

    private void RefreshKeepRemoval(CleanupKeepRow changed)
    {
        if (!string.Equals(changed.Table, AccountTable, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        foreach (var entry in KeepRows.Where(row => string.Equals(row.Table, AccountTable, StringComparison.OrdinalIgnoreCase)))
        {
            entry.CanRemove = Removable(entry);
        }
    }

    private void ClearKeepRows()
    {
        foreach (var row in KeepRows)
        {
            row.PropertyChanged -= OnKeepRowChanged;
        }

        KeepRows.Clear();
    }

    private void AddSectionRow(CleanupSectionRow row)
    {
        row.PropertyChanged += OnSectionRowChanged;
        SectionRows.Add(row);
    }

    private void ClearSectionRows()
    {
        foreach (var row in SectionRows)
        {
            row.PropertyChanged -= OnSectionRowChanged;
        }

        SectionRows.Clear();
    }

    private void OnKeepRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(CleanupKeepRow.IsRepointTarget))
        {
            if (sender is CleanupKeepRow target)
            {
                ApplyRepointTarget(target);
            }

            MarkDecisionsChanged();
            return;
        }

        if (args.PropertyName != nameof(CleanupKeepRow.Decision))
        {
            return;
        }

        if (sender is CleanupKeepRow row)
        {
            _keepDataChoice[KeepKey(row.Table, row.Id)] = row.Decision != CleanupKeepText.DropData;
        }

        MarkDecisionsChanged();
    }

    private static string KeepKey(string table, Guid id)
    {
        return table + "|" + id;
    }

    private void OnSectionRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (sender is not CleanupSectionRow row)
        {
            return;
        }

        if (args.PropertyName == nameof(CleanupSectionRow.DeleteData))
        {
            if (row.DeleteData && row.Keep && !_syncingSections)
            {
                _syncingSections = true;
                row.Keep = false;
                SyncTableDecision(row.Table, false);
                _syncingSections = false;
            }

            MarkDecisionsChanged();
            return;
        }

        if (args.PropertyName != nameof(CleanupSectionRow.Keep))
        {
            return;
        }

        if (!_syncingSections)
        {
            _syncingSections = true;
            if (row.Keep && row.DeleteData)
            {
                row.DeleteData = false;
            }

            SyncTableDecision(row.Table, row.Keep);
            _syncingSections = false;
        }

        MarkDecisionsChanged();
    }

    private void SyncTableDecision(string table, bool keep)
    {
        var tableRow = TableRows.FirstOrDefault(entry => string.Equals(entry.Table, table, StringComparison.OrdinalIgnoreCase));
        if (keep)
        {
            _savedOverrides[table] = CleanupOverrideAction.Keep;
            if (tableRow is not null)
            {
                tableRow.Decision = "keep";
            }

            return;
        }

        if (_savedOverrides.TryGetValue(table, out var current) && current == CleanupOverrideAction.Keep)
        {
            _savedOverrides.Remove(table);
        }

        if (tableRow is not null && string.Equals(tableRow.Decision, "keep", StringComparison.OrdinalIgnoreCase))
        {
            tableRow.Decision = "auto";
        }
    }

    private void SyncSectionKeep(string table, bool keep)
    {
        var sectionRow = SectionRows.FirstOrDefault(entry => string.Equals(entry.Table, table, StringComparison.OrdinalIgnoreCase));
        if (sectionRow is null || sectionRow.Keep == keep)
        {
            return;
        }

        _syncingSections = true;
        sectionRow.Keep = keep;
        if (keep)
        {
            sectionRow.DeleteData = false;
        }

        _syncingSections = false;
    }

    public ObservableCollection<string> SettingsProfiles { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplySettingsProfile))]
    private string? _selectedSettingsProfile;

    private const string ChosenProfileOption = "ChosenProfile";

    private Guid _appliedProfileId;
    private CleanupSettingsProfile? _appliedProfile;
    private bool _leavingNothingBehind;

    private IReadOnlyDictionary<string, string>? _rememberedOptions;

    private readonly List<string> _runLogBuffer = new();

    private Guid _activeRunId;

    private string? _activeRunConnection;

    private string _lastRunStateReported = string.Empty;

    private readonly SemaphoreSlim _runLogGate = new(1, 1);

    partial void OnSelectedSettingsProfileChanged(string? value)
    {
        OnPropertyChanged(nameof(CanApplySettingsProfile));
    }

    private async Task MoveProfilesOfFilesIntoDatabaseAsync()
    {
        string scope = ProfileScope();
        string? sitePath = _resolveSitePath();
        if (scope.Length == 0 || string.IsNullOrWhiteSpace(sitePath) || !_profilesOfFilesChecked.Add(sitePath))
        {
            return;
        }

        try
        {
            int moved = await _settingsProfiles.ImportFolderAsync(
                scope,
                FileCleanupSettingsProfileStore.LegacyFolderFor(sitePath),
                CancellationToken.None);
            if (moved > 0)
            {
                Report($"{moved} profile(s) kept in files on this computer are now kept in the database of this site. A build older than this one reads profiles from files only, so it will not list them: their files are still there with a .moved name next to them, and renaming one back makes that build see it again");
            }
        }
        catch (Exception ex)
        {
            Report("the profiles kept in files could not be moved into the database: " + ex.Message);
        }
    }

    private string ProfileScope()
    {
        return TryGetConnectionString(quiet: true) ?? string.Empty;
    }

    public async Task RefreshSettingsProfilesAsync()
    {
        int generation = _siteGeneration;
        IReadOnlyList<string> names;
        try
        {
            await MoveProfilesOfFilesIntoDatabaseAsync();
            names = await _settingsProfiles.ListAsync(ProfileScope(), CancellationToken.None)
                ?? Array.Empty<string>();
        }
        catch (Exception ex)
        {
            if (generation != _siteGeneration)
            {
                return;
            }

            Report("the saved profiles could not be listed: " + ex.Message);
            return;
        }

        if (generation != _siteGeneration)
        {
            return;
        }

        var active = await ReadChosenProfileAsync();
        if (generation != _siteGeneration)
        {
            return;
        }

        string? chosen = SelectedSettingsProfile ?? active?.Name;
        SettingsProfiles.Clear();
        foreach (var name in names)
        {
            SettingsProfiles.Add(name);
        }

        _applyingStoredState = true;
        try
        {
            SelectedSettingsProfile = chosen is not null && SettingsProfiles.Contains(chosen) ? chosen : null;
        }
        finally
        {
            _applyingStoredState = false;
        }

        if (active is not null && _appliedProfileId == Guid.Empty)
        {
            _appliedProfileId = active.Id;
            _appliedProfile = active;
        }
    }

    [RelayCommand]
    private async Task SaveSettingsProfileAsync()
    {
        if (FilterProblem is { } unreadable)
        {
            Report("the settings are not saved as a profile: " + unreadable);
            await _dialogs.ErrorAsync("The settings are not saved", unreadable);
            return;
        }

        string? name = await _dialogs.PromptAsync(
            "Save these settings as a profile",
            "Name of the profile",
            SelectedSettingsProfile);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (SettingsProfiles.Contains(name, StringComparer.CurrentCultureIgnoreCase)
            && !await _dialogs.ConfirmAsync("The profile exists", $"Replace the settings saved under {name}?"))
        {
            return;
        }

        try
        {
            await _settingsProfiles.SaveAsync(ProfileScope(), BuildSettingsProfile(name), CancellationToken.None);
        }
        catch (Exception ex)
        {
            Report("the profile could not be saved: " + ex.Message);
            await _dialogs.ErrorAsync("The profile could not be saved", ex.Message);
            return;
        }

        await RefreshSettingsProfilesAsync();
        SelectedSettingsProfile = name;
        Report($"the settings are saved as the profile {name}");
    }

    [RelayCommand]
    private async Task DeleteSettingsProfileAsync()
    {
        string? name = SelectedSettingsProfile;
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (!await _dialogs.ConfirmAsync("Delete the profile", $"Delete the profile {name}? The settings in the database are not touched."))
        {
            return;
        }

        try
        {
            await _settingsProfiles.DeleteAsync(ProfileScope(), name, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Report("the profile could not be deleted: " + ex.Message);
            await _dialogs.ErrorAsync("The profile could not be deleted", ex.Message);
            return;
        }

        await RefreshSettingsProfilesAsync();
        Report($"the profile {name} is deleted");
    }

    [RelayCommand]
    private async Task ApplySettingsProfileAsync()
    {
        string? name = SelectedSettingsProfile;
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        int generation = _siteGeneration;
        CleanupSettingsProfile? profile;
        try
        {
            profile = await _settingsProfiles.LoadAsync(ProfileScope(), name, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Report("the profile could not be read: " + ex.Message);
            await _dialogs.ErrorAsync("The profile could not be read", ex.Message);
            return;
        }

        if (generation != _siteGeneration)
        {
            return;
        }

        if (profile is null)
        {
            await _dialogs.ErrorAsync("The profile could not be read", $"{name} no longer exists on this computer.");
            await RefreshSettingsProfilesAsync();
            return;
        }

        _applyingStoredState = true;
        try
        {
            ApplySettingsProfile(profile);
        }
        finally
        {
            _applyingStoredState = false;
        }

        _appliedProfileId = profile.Id;
        _appliedProfile = profile;
        await WriteChosenProfileAsync(profile.Id);

        MarkDecisionsChanged();
        Report($"the settings of {profile.Name} are on screen and the next plan records that it was built from this profile");
    }

    [RelayCommand]
    private async Task ExportSettingsProfileAsync()
    {
        string? name = SelectedSettingsProfile;
        if (string.IsNullOrWhiteSpace(name))
        {
            await _dialogs.InfoAsync("Nothing to export", "Choose a profile first, or save the settings on screen as one.");
            return;
        }

        CleanupSettingsProfile? profile;
        try
        {
            profile = await _settingsProfiles.LoadAsync(ProfileScope(), name, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Report("the profile could not be read: " + ex.Message);
            await _dialogs.ErrorAsync("The profile could not be read", ex.Message);
            return;
        }

        if (profile is null)
        {
            await _dialogs.ErrorAsync("The profile could not be read", $"{name} no longer exists on this computer.");
            await RefreshSettingsProfilesAsync();
            return;
        }

        string? path = await _dialogs.SaveFilePickerAsync("Export the profile", name + ".json", new[] { "*.json" });
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await _settingsProfiles.WriteFileAsync(path, profile, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Report("the profile could not be exported: " + ex.Message);
            await _dialogs.ErrorAsync("The profile could not be exported", ex.Message);
            return;
        }

        Report($"the profile {name} is written to {path}");
    }

    [RelayCommand]
    private async Task ImportSettingsProfileAsync()
    {
        string? path = await _dialogs.OpenFilePickerAsync("Import a profile", new[] { "*.json" });
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        CleanupSettingsProfile? profile;
        try
        {
            profile = await _settingsProfiles.ReadFileAsync(path, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Report("the file could not be read as a profile: " + ex.Message);
            await _dialogs.ErrorAsync("The file could not be read as a profile", ex.Message);
            return;
        }

        if (profile is null)
        {
            await _dialogs.ErrorAsync("The file could not be read as a profile", "The file holds no profile.");
            return;
        }

        string fallback = Path.GetFileNameWithoutExtension(path);
        string? name = await _dialogs.PromptAsync(
            "Import the profile",
            "Name to save it under on this computer",
            string.IsNullOrWhiteSpace(profile.Name) ? fallback : profile.Name);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (SettingsProfiles.Contains(name, StringComparer.CurrentCultureIgnoreCase)
            && !await _dialogs.ConfirmAsync("The profile exists", $"Replace the settings saved under {name}?"))
        {
            return;
        }

        try
        {
            await _settingsProfiles.SaveAsync(ProfileScope(), profile with { Name = name, Id = Guid.NewGuid() }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Report("the profile could not be saved: " + ex.Message);
            await _dialogs.ErrorAsync("The profile could not be saved", ex.Message);
            return;
        }

        await RefreshSettingsProfilesAsync();
        SelectedSettingsProfile = name;
        Report($"the profile {name} is imported from {path}");
    }

    private CleanupSettingsProfile BuildSettingsProfile(string name)
    {
        var released = _droppedKeeps
            .Select(entry => entry.Split('|'))
            .Where(parts => parts.Length == 2)
            .Select(parts => new CleanupSettingsRecordRef(parts[0], NameOfReleased(parts[0], parts[1])))
            .Where(entry => entry.Record.Length > 0)
            .ToList();

        return new CleanupSettingsProfile(
            name,
            DateTimeOffset.Now,
            SectionRows.Where(row => row.DeleteData).Select(row => row.Table).ToList(),
            CurrentOptions(),
            SectionRows.Where(row => row.Keep).Select(row => row.Table).ToList(),
            LogTableRows.Where(row => row.Keep).Select(row => row.Table).ToList(),
            _declaredLogs.OrderBy(table => table, StringComparer.OrdinalIgnoreCase).ToList(),
            TableRows
                .Where(row => !string.Equals(row.Decision, "auto", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(row.FilterOperator, CleanupRowFilterText.None, StringComparison.Ordinal)
                    || !string.IsNullOrWhiteSpace(row.FilterMaxRows)
                    || !string.IsNullOrWhiteSpace(row.FilterKeepNewest))
                .Select(row => new CleanupSettingsTableDecision(
                    row.Table,
                    row.Decision,
                    row.FilterOperator,
                    row.FilterDate is null ? string.Empty : row.FilterDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    long.TryParse(row.FilterMaxRows, NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit) && limit > 0 ? limit : 0,
                    long.TryParse(row.FilterKeepNewest, NumberStyles.Integer, CultureInfo.InvariantCulture, out var newest) && newest > 0 ? newest : 0,
                    row.CanSetLinkedData && CleanupKeepText.DropsData(row.FilterLinkedData)))
                .ToList(),
            KeepRows.Select(row => new CleanupSettingsKeepRecord(row.Table, row.Name, row.Decision, row.IsRepointTarget)).ToList(),
            released);
    }

    private string NameOfReleased(string table, string id)
    {
        var known = _releasedNames.TryGetValue(table + "|" + id, out var name) ? name : null;
        return known ?? string.Empty;
    }

    private void ApplySettingsProfile(CleanupSettingsProfile profile)
    {
        var roots = new HashSet<string>(profile.Roots, StringComparer.OrdinalIgnoreCase);
        var keptSections = new HashSet<string>(profile.KeptSections, StringComparer.OrdinalIgnoreCase);
        _syncingSections = true;
        _keptBySection.Clear();
        foreach (var row in SectionRows)
        {
            row.DeleteData = roots.Contains(row.Table);
            row.Keep = keptSections.Contains(row.Table);
            if (row.Keep)
            {
                _keptBySection.Add(row.Table);
            }
        }

        _syncingSections = false;
        _rootsChosenByOwner = SectionRows.Any(row => row.DeleteData);
        ApplyStoredOptions(profile.Options);

        var declared = new HashSet<string>(profile.DeclaredLogTables, StringComparer.OrdinalIgnoreCase);
        foreach (var row in LogTableRows.Where(entry => entry.AddedByOwner && !declared.Contains(entry.Table)).ToList())
        {
            _declaredLogs.Remove(row.Table);
            row.PropertyChanged -= OnLogTableRowChanged;
            LogTableRows.Remove(row);
        }

        var inDatabase = new HashSet<string>(
            _introspection?.Tables.Select(entry => entry.Name) ?? Enumerable.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        var missingLogs = profile.DeclaredLogTables.Where(table => !inDatabase.Contains(table)).ToList();
        DeclareLogTables(profile.DeclaredLogTables.Where(inDatabase.Contains).ToList());

        var keptLogs = new HashSet<string>(profile.KeptLogTables, StringComparer.OrdinalIgnoreCase);
        foreach (var row in LogTableRows)
        {
            row.Keep = keptLogs.Contains(row.Table);
        }

        var decisions = profile.TableDecisions.ToDictionary(entry => entry.Table, entry => entry, StringComparer.OrdinalIgnoreCase);
        _savedOverrides.Clear();
        _savedFilters.Clear();
        foreach (var row in TableRows)
        {
            if (!decisions.TryGetValue(row.Table, out var saved))
            {
                row.Decision = "auto";
                row.FilterOperator = CleanupRowFilterText.None;
                row.FilterDate = null;
                row.FilterMaxRows = string.Empty;
                row.FilterKeepNewest = string.Empty;
                row.FilterLinkedData = CleanupKeepText.WithData;
                continue;
            }

            row.Decision = saved.Decision;
            row.FilterOperator = CleanupRowFilterText.Operators.Contains(saved.DateCondition) ? saved.DateCondition : CleanupRowFilterText.None;
            row.FilterDate = DateTime.TryParse(saved.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var savedDate)
                ? AsDay(savedDate)
                : null;
            row.FilterMaxRows = saved.MaxRows > 0 ? saved.MaxRows.ToString(CultureInfo.InvariantCulture) : string.Empty;
            row.FilterKeepNewest = saved.KeepNewest > 0 ? saved.KeepNewest.ToString(CultureInfo.InvariantCulture) : string.Empty;
            row.FilterLinkedData = CleanupKeepText.Write(saved.DropData);
            var rebuilt = CleanupRowFilterText.Build(row.FilterOperator, row.FilterDate, row.FilterMaxRows, row.FilterKeepNewest, row.FilterLinkedData);
            if (rebuilt is not null)
            {
                _savedFilters[row.Table] = rebuilt;
            }
        }

        var keptRecords = profile.KeptRecords.ToDictionary(
            entry => entry.Table + "|" + entry.Record,
            entry => entry,
            StringComparer.CurrentCultureIgnoreCase);
        var releasedRecords = new HashSet<string>(
            profile.ReleasedRecords.Select(entry => entry.Table + "|" + entry.Record),
            StringComparer.CurrentCultureIgnoreCase);
        foreach (var row in KeepRows.ToList())
        {
            string key = row.Table + "|" + row.Name;
            if (keptRecords.TryGetValue(key, out var saved))
            {
                row.Decision = saved.Decision;
                row.IsRepointTarget = saved.IsRepointTarget;
                continue;
            }

            if (releasedRecords.Contains(key) && !row.Mandatory && !row.IsRepointTarget && !IsLastAccount(row))
            {
                int index = _manualKeeps.FindIndex(entry => entry.Id == row.Id && string.Equals(entry.Table, row.Table, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    _manualKeeps.RemoveAt(index);
                }

                _droppedKeeps.Add(row.Table + "|" + row.Id);
                DropKeepRow(row);
            }
        }

        CollectOverrides();
        RefreshVisibleTables();
        RefreshVisibleSections();
        RefreshVisibleLogTables();
        RefreshVisibleKeeps();
        MarkDecisionsChanged();
        Report($"the profile {profile.Name} is applied: {SectionRows.Count(row => row.DeleteData)} section(s) to delete, "
            + $"{_declaredLogs.Count} journal(s) declared, {KeepRows.Count} record(s) kept. Build the plan again to let it take effect");
        if (missingLogs.Count > 0)
        {
            Report($"{missingLogs.Count} journal(s) of the profile are not in this database and were skipped: {string.Join(", ", missingLogs.Take(10))}");
        }
    }

    private void MarkDecisionsChanged()
    {
        if (_applyingStoredState)
        {
            return;
        }

        PlanMatchesDecisions = false;
        RefreshDecisionState();
        _persistInFlight = PersistDecisionsAsync();
    }

    private async Task WaitForPendingWritesAsync()
    {
        var running = _persistInFlight;
        try
        {
            await running;
        }
        catch (Exception ex)
        {
            Report("the decisions written in the background ended with an error: " + ex.Message);
        }

        await _persistGate.WaitAsync();
        _persistGate.Release();
    }

    private static string BodyOf(CleanupSettingsProfile profile)
    {
        var parts = new List<string>
        {
            "roots:" + string.Join(",", profile.Roots.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)),
            "keptSections:" + string.Join(",", profile.KeptSections.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)),
            "keptLogs:" + string.Join(",", profile.KeptLogTables.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)),
            "declaredLogs:" + string.Join(",", profile.DeclaredLogTables.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)),
            "options:" + string.Join(",", OptionsThatCount(profile.Options)
                .Where(pair => !string.Equals(pair.Key, ChosenProfileOption, StringComparison.OrdinalIgnoreCase))
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => pair.Key + "=" + pair.Value)),
            "tables:" + string.Join(",", profile.TableDecisions
                .OrderBy(entry => entry.Table, StringComparer.OrdinalIgnoreCase)
                .Select(entry => entry.Table + "=" + entry.Decision + "|" + entry.DateCondition + "|" + entry.Date + "|" + entry.MaxRows + "|" + entry.KeepNewest + "|" + entry.DropData)),
            "kept:" + string.Join(",", profile.KeptRecords
                .OrderBy(entry => entry.Table, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.Record, StringComparer.OrdinalIgnoreCase)
                .Select(entry => entry.Table + "/" + entry.Record + "=" + entry.Decision + "|" + entry.IsRepointTarget)),
            "released:" + string.Join(",", profile.ReleasedRecords
                .OrderBy(entry => entry.Table, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.Record, StringComparer.OrdinalIgnoreCase)
                .Select(entry => entry.Table + "/" + entry.Record))
        };
        return string.Join("\n", parts);
    }

    private static string RecordKeyOf(string table, string? record)
    {
        return table + "/" + (record ?? string.Empty);
    }

    private bool SettingsStillMatch(CleanupSettingsProfile profile)
    {
        var refused = new HashSet<string>(
            KeepRows.Where(row => row.Mandatory || row.IsRepointTarget || IsLastAccount(row) || HeldByConfiguration(row))
                .Select(row => RecordKeyOf(row.Table, row.Name)),
            StringComparer.OrdinalIgnoreCase);
        var namedKeeps = new HashSet<string>(
            profile.KeptRecords.Select(entry => RecordKeyOf(entry.Table, entry.Record)),
            StringComparer.OrdinalIgnoreCase);
        var namedReleases = new HashSet<string>(
            profile.ReleasedRecords.Select(entry => RecordKeyOf(entry.Table, entry.Record)),
            StringComparer.OrdinalIgnoreCase);

        var asked = profile with
        {
            ReleasedRecords = profile.ReleasedRecords
                .Where(entry => !refused.Contains(RecordKeyOf(entry.Table, entry.Record)))
                .ToList()
        };
        var screen = BuildSettingsProfile(profile.Name);
        var held = screen with
        {
            KeptRecords = screen.KeptRecords
                .Where(entry => namedKeeps.Contains(RecordKeyOf(entry.Table, entry.Record)))
                .ToList(),
            ReleasedRecords = screen.ReleasedRecords
                .Where(entry => namedReleases.Contains(RecordKeyOf(entry.Table, entry.Record)))
                .ToList()
        };
        return string.Equals(BodyOf(asked), BodyOf(held), StringComparison.Ordinal);
    }

    private async Task DropProfileWhenSettingsDifferAsync()
    {
        if (_appliedProfileId == Guid.Empty || _appliedProfile is null)
        {
            return;
        }

        if (SettingsStillMatch(_appliedProfile))
        {
            return;
        }

        _appliedProfileId = Guid.Empty;
        _appliedProfile = null;
        _applyingStoredState = true;
        try
        {
            SelectedSettingsProfile = null;
        }
        finally
        {
            _applyingStoredState = false;
        }

        await WriteChosenProfileAsync(Guid.Empty);
        Report("the settings no longer match the profile that was applied, so this database works with no profile until one is applied again");
    }

    private async Task WriteChosenProfileAsync(Guid id)
    {
        string? connectionString = TryGetConnectionString(quiet: true);
        if (connectionString is null)
        {
            return;
        }

        try
        {
            await _decisions.WriteOptionAsync(
                connectionString,
                ChosenProfileOption,
                id == Guid.Empty ? string.Empty : id.ToString(),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            Report("the database could not be told which profile is applied now: " + ex.Message);
        }
    }

    private async Task<CleanupSettingsProfile?> ReadChosenProfileAsync()
    {
        string? connectionString = TryGetConnectionString(quiet: true);
        if (connectionString is null)
        {
            return null;
        }

        try
        {
            var stored = await _decisions.LoadAsync(connectionString, CancellationToken.None);
            if (stored.Options is null
                || !stored.Options.TryGetValue(ChosenProfileOption, out var value)
                || !Guid.TryParse(value, out var id))
            {
                return null;
            }

            return await _settingsProfiles.LoadByIdAsync(ProfileScope(), id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Report("the profile this database works with could not be read: " + ex.Message);
            return null;
        }
    }

    private async Task PersistDecisionsAsync()
    {
        int generation = _siteGeneration;
        await _persistGate.WaitAsync();
        try
        {
            if (generation != _siteGeneration)
            {
                return;
            }

            bool hadPlan = _plan is not null;
            var wanted = CurrentDecisions();

            if (!hadPlan)
            {
                await PersistOptionsOnlyAsync(wanted, generation);
                return;
            }

            if (_persistedDecisions is null && IsEmptyDecisionSet(wanted))
            {
                return;
            }

            string? connectionString = TryGetConnectionString(quiet: true);
            if (connectionString is null)
            {
                if (!_persistFailureReported)
                {
                    _persistFailureReported = true;
                    Report("the decisions stay on screen only: there is no reachable MS SQL database to write them to. Pick a site that runs on MS SQL and they are written again");
                }

                return;
            }

            var known = _persistedDecisions ?? await _decisions.LoadAsync(connectionString, CancellationToken.None);
            int written = await WriteDecisionDeltaAsync(connectionString, known, wanted);
            if (written > 0)
            {
                int conditions = wanted.Tables.Count(table => table.RowFilter is not null && table.RowFilter.IsSet);
                Report($"decisions written to the database: {written} change(s), the database now holds {wanted.Tables.Count} table decision(s), {conditions} of them with a row condition");
            }

            if (generation != _siteGeneration)
            {
                return;
            }

            if (CleanupRowFilter.FromOptions(known.Options) is not null)
            {
                GeneralConditionWarning = null;
            }

            _persistedDecisions = wanted;
            _rememberedOptions = wanted.Options is null
                ? _rememberedOptions
                : new Dictionary<string, string>(wanted.Options, StringComparer.OrdinalIgnoreCase);
            _savedSignature = Signature(wanted);
            _persistFailureReported = false;
            RefreshDecisionState();
            await DropProfileWhenSettingsDifferAsync();
        }
        catch (Exception ex)
        {
            _persistedDecisions = null;
            if (!_persistFailureReported)
            {
                _persistFailureReported = true;
                Report("the decisions could not be written to the database and stay on screen only: " + ex.Message);
            }
        }
        finally
        {
            _persistGate.Release();
        }
    }

    private static bool IsEmptyDecisionSet(CleanupDecisions decisions)
    {
        return decisions.Tables.Count == 0
            && decisions.KeptRecords.Count == 0
            && decisions.ReleasedRecords.Count == 0
            && decisions.Roots.Count == 0
            && (decisions.LogTables is null || decisions.LogTables.Count == 0);
    }

    private async Task StoreBuiltPlanAsync()
    {
        if (_plan is not { } plan || _profile is not { } profile || _storedRun is not null)
        {
            return;
        }

        int generation = _siteGeneration;
        string? connectionString = TryGetConnectionString(quiet: true);
        if (connectionString is null)
        {
            Report("the plan stays on screen only: this site has no connection string the cleanup can read, so Load plan will not bring it back");
            return;
        }

        try
        {
            int stored = await _executor.StorePlanAsync(connectionString, plan, profile, CancellationToken.None);
            if (generation != _siteGeneration)
            {
                return;
            }

            if (stored == plan.Steps.Count)
            {
                Report($"the plan is kept in the database: {stored:N0} step(s) read back. Load plan brings it back after a restart");
            }
            else
            {
                Report($"the plan was written but the database reads back {stored:N0} of {plan.Steps.Count:N0} step(s): Load plan would bring back an incomplete plan, so build it again");
            }
        }
        catch (Exception ex)
        {
            if (generation != _siteGeneration)
            {
                return;
            }

            Report("the plan could not be kept in the database: " + ex.Message);
        }
    }

    private void ApplyRememberedOptionsIfUntouched()
    {
        if (_rememberedOptions is null)
        {
            return;
        }

        var options = _rememberedOptions;
        _applyingStoredState = true;
        try
        {
            if (!_touchedOptions.Contains("EmptyLogTables") && options.TryGetValue("EmptyLogTables", out var logs))
            {
                EmptyLogTables = logs == "1";
            }

            if (!_touchedOptions.Contains("EmptyProcessState") && options.TryGetValue("EmptyProcessState", out var state))
            {
                EmptyProcessState = state == "1";
            }

            if (!_touchedOptions.Contains("CollectOrphans") && options.TryGetValue("CollectOrphans", out var orphans))
            {
                CollectOrphans = orphans == "1";
            }

        }
        finally
        {
            _applyingStoredState = false;
        }
    }

    private async Task PersistOptionsOnlyAsync(CleanupDecisions wanted, int generation)
    {
        if (wanted.Options is null || wanted.Options.Count == 0)
        {
            return;
        }

        string? connectionString = TryGetConnectionString(quiet: true);
        if (connectionString is null)
        {
            return;
        }

        var known = _persistedDecisions?.Options;
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in wanted.Options)
        {
            if (!_touchedOptions.Contains(option.Key) && !CleanupRowFilter.GeneralConditionOptions.Contains(option.Key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (known is not null && known.TryGetValue(option.Key, out var before) && string.Equals(before, option.Value, StringComparison.Ordinal))
            {
                continue;
            }

            await _decisions.WriteOptionAsync(connectionString, option.Key, option.Value, CancellationToken.None);
            written.Add(option.Key);
        }

        if (written.Count == 0 || generation != _siteGeneration)
        {
            return;
        }

        if (CleanupRowFilter.FromOptions(_rememberedOptions) is not null)
        {
            GeneralConditionWarning = null;
        }

        _rememberedOptions = MergedOptions(_rememberedOptions, wanted.Options, written);
        if (_persistedDecisions is not null)
        {
            _persistedDecisions = _persistedDecisions with { Options = MergedOptions(_persistedDecisions.Options, wanted.Options, written) };
        }
    }

    private static Dictionary<string, string> MergedOptions(
        IReadOnlyDictionary<string, string>? known,
        IReadOnlyDictionary<string, string> wanted,
        HashSet<string> written)
    {
        var merged = known is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(known, StringComparer.OrdinalIgnoreCase);
        foreach (string name in written)
        {
            if (wanted.TryGetValue(name, out var value))
            {
                merged[name] = value;
            }
        }

        return merged;
    }

    private async Task<int> WriteDecisionDeltaAsync(string connectionString, CleanupDecisions known, CleanupDecisions wanted)
    {
        int written = 0;
        var knownTables = known.Tables.ToDictionary(t => t.Table, t => t, StringComparer.OrdinalIgnoreCase);
        var wantedTables = wanted.Tables.ToDictionary(t => t.Table, t => t, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in wantedTables)
        {
            if (!knownTables.TryGetValue(pair.Key, out var before) || !SameDecision(before, pair.Value))
            {
                await _decisions.WriteTableDecisionAsync(connectionString, pair.Value, CancellationToken.None);
                written++;
            }
        }

        foreach (var table in knownTables.Keys.Where(name => !wantedTables.ContainsKey(name)))
        {
            await _decisions.DropTableDecisionAsync(connectionString, table, CancellationToken.None);
            written++;
        }

        var knownKept = known.KeptRecords.ToDictionary(r => KeepKey(r.Table, r.Id), r => r, StringComparer.OrdinalIgnoreCase);
        var wantedKept = wanted.KeptRecords.ToDictionary(r => KeepKey(r.Table, r.Id), r => r, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in wantedKept)
        {
            if (!knownKept.TryGetValue(pair.Key, out var before) || !SameKeep(before, pair.Value))
            {
                await _decisions.WriteKeptRecordAsync(connectionString, pair.Value, CancellationToken.None);
                written++;
            }
        }

        foreach (var gone in knownKept.Where(pair => !wantedKept.ContainsKey(pair.Key)).Select(pair => pair.Value))
        {
            await _decisions.ReleaseKeptRecordAsync(connectionString, gone.Table, gone.Id, CancellationToken.None);
            written++;
        }

        var knownReleased = new HashSet<string>(known.ReleasedRecords, StringComparer.OrdinalIgnoreCase);
        foreach (var released in wanted.ReleasedRecords.Where(entry => !knownReleased.Contains(entry)))
        {
            var parts = released.Split('|');
            if (parts.Length != 2 || !Guid.TryParse(parts[1], out var releasedId))
            {
                continue;
            }

            await _decisions.ReleaseKeptRecordAsync(connectionString, parts[0], releasedId, CancellationToken.None);
            written++;
        }

        written += await WriteNameDeltaAsync(known.Roots, wanted.Roots,
            name => _decisions.WriteRootAsync(connectionString, name, CancellationToken.None),
            name => _decisions.DropRootAsync(connectionString, name, CancellationToken.None));

        written += await WriteNameDeltaAsync(known.LogTables ?? new List<string>(), wanted.LogTables ?? new List<string>(),
            name => _decisions.WriteLogTableAsync(connectionString, name, CancellationToken.None),
            name => _decisions.DropLogTableAsync(connectionString, name, CancellationToken.None));

        foreach (var option in wanted.Options ?? new Dictionary<string, string>())
        {
            string? knownValue = known.Options is not null && known.Options.TryGetValue(option.Key, out var found) ? found : null;
            if (string.Equals(knownValue, option.Value, StringComparison.Ordinal))
            {
                continue;
            }

            await _decisions.WriteOptionAsync(connectionString, option.Key, option.Value, CancellationToken.None);
            written++;
        }

        return written;
    }

    private static async Task<int> WriteNameDeltaAsync(
        IReadOnlyCollection<string> known,
        IReadOnlyCollection<string> wanted,
        Func<string, Task> write,
        Func<string, Task> drop)
    {
        int written = 0;
        var before = new HashSet<string>(known, StringComparer.OrdinalIgnoreCase);
        var after = new HashSet<string>(wanted, StringComparer.OrdinalIgnoreCase);
        foreach (var name in after.Where(name => !before.Contains(name)))
        {
            await write(name);
            written++;
        }

        foreach (var name in before.Where(name => !after.Contains(name)))
        {
            await drop(name);
            written++;
        }

        return written;
    }

    private static bool SameDecision(CleanupTableOverride left, CleanupTableOverride right)
    {
        return left.Action == right.Action
            && string.Equals(DescribeFilter(left.RowFilter), DescribeFilter(right.RowFilter), StringComparison.Ordinal);
    }

    private static string DescribeFilter(CleanupRowFilter? filter)
    {
        return filter is null ? string.Empty : filter.Describe();
    }

    private static bool SameKeep(CleanupKeepEntry left, CleanupKeepEntry right)
    {
        return left.KeepLinkedData == right.KeepLinkedData && left.RepointTarget == right.RepointTarget;
    }

    private void RefreshDecisionState()
    {
        HasUnsavedDecisions = _plan is not null && Signature(CurrentDecisions()) != _savedSignature;
    }

    private CleanupDecisions CurrentDecisions()
    {
        var entries = KeepRows
            .Select(r => new CleanupKeepEntry(r.Table, r.Id, r.Name, r.Reason, r.Decision != CleanupKeepText.DropData, r.Mandatory, r.IsRepointTarget))
            .ToList();
        var overrides = CollectOverrides();
        var roots = SectionRows.Where(r => r.DeleteData).Select(r => r.Table).ToList();
        if (roots.Count == 0)
        {
            roots = _storedRoots.ToList();
        }

        return new CleanupDecisions(overrides.Values.ToList(), entries, _droppedKeeps.ToList(), roots, CurrentOptions(), _declaredLogs.OrderBy(table => table, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static string DescribePlannedAction(IGrouping<string, CleanupPlanStep> steps)
    {
        if (steps.Any(step => step.Action == CleanupAction.DeleteAllRows))
        {
            return "emptied whole";
        }

        if (steps.Any(step => step.Action == CleanupAction.DeleteLinkedRows))
        {
            return "rows linked to deleted records";
        }

        if (steps.Any(step => step.Action == CleanupAction.DeleteOrphans))
        {
            return "orphan rows, if any are left";
        }

        if (steps.Any(step => step.Action == CleanupAction.CollectUnusedBlobs))
        {
            return "files no record holds";
        }

        if (steps.Any(step => step.Action == CleanupAction.CollectOwnedRows))
        {
            return "rows the deleted records owned";
        }

        if (steps.Any(step => step.Action == CleanupAction.CollectOwnedHolderRows))
        {
            return "rows pointing at what the deleted records owned";
        }

        return "rows nothing points at";
    }

    private Dictionary<string, string> CurrentOptions()
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["EmptyLogTables"] = EmptyLogTables ? "1" : "0",
            ["EmptyProcessState"] = EmptyProcessState ? "1" : "0",
            ["CollectOrphans"] = CollectOrphans ? "1" : "0",
            [CleanupMaintenanceChoices.AfterRunOption] = CleanupMaintenanceChoices.NameOf(AfterRun),
            [CleanupMaintenanceChoices.BrokerOption] = CleanupMaintenanceChoices.NameOf(Broker),
            [ChosenProfileOption] = _appliedProfileId == Guid.Empty ? string.Empty : _appliedProfileId.ToString()
        };
        if (CleanupRowFilter.FromOptions(_rememberedOptions) is not null)
        {
            foreach (string key in CleanupRowFilter.GeneralConditionOptions.Where(_rememberedOptions!.ContainsKey))
            {
                options[key] = string.Empty;
            }
        }

        return options;
    }

    private void ApplyStoredOptions(IReadOnlyDictionary<string, string>? options)
    {
        if (options is null)
        {
            return;
        }

        if (options.TryGetValue("EmptyLogTables", out var logs))
        {
            EmptyLogTables = logs == "1";
        }

        if (options.TryGetValue("EmptyProcessState", out var state))
        {
            EmptyProcessState = state == "1";
        }

        if (options.TryGetValue(CleanupMaintenanceChoices.AfterRunOption, out var afterRun) && CleanupMaintenanceChoices.ParseAfterRun(afterRun) is { } storedAfterRun)
        {
            AfterRun = storedAfterRun;
        }

        if (options.TryGetValue(CleanupMaintenanceChoices.BrokerOption, out var broker) && CleanupMaintenanceChoices.ParseBroker(broker) is { } storedBroker)
        {
            Broker = storedBroker;
        }

        if (options.TryGetValue("CollectOrphans", out var orphans))
        {
            CollectOrphans = orphans == "1";
        }

        WarnAboutGeneralCondition(options, "The applied profile");
    }

    private void WarnAboutGeneralCondition(IReadOnlyDictionary<string, string>? options, string holder)
    {
        if (CleanupRowFilter.FromOptions(options) is not { } condition)
        {
            return;
        }

        GeneralConditionWarning = $"{holder} holds a condition for every table: {condition.Describe()}. This version has no such condition, so it is NOT applied and more rows go than before. Set it on the tables that need it, on the Advanced tab. The next save removes it from the stored settings";
        Report("WARNING: " + GeneralConditionWarning);
    }

    private static IEnumerable<KeyValuePair<string, string>> OptionsThatCount(IReadOnlyDictionary<string, string> options)
    {
        return CleanupRowFilter.FromOptions(options) is not null
            ? options
            : options.Where(option => !CleanupRowFilter.GeneralConditionOptions.Contains(option.Key, StringComparer.OrdinalIgnoreCase));
    }

    private static string Signature(CleanupDecisions decisions)
    {
        var parts = new List<string>();
        foreach (var table in decisions.Tables)
        {
            parts.Add("t:" + table.Table.ToLowerInvariant() + "=" + table.Action
                + (table.RowFilter is null ? string.Empty : "|" + table.RowFilter.Describe()));
        }

        foreach (var kept in decisions.KeptRecords)
        {
            parts.Add("k:" + kept.Table.ToLowerInvariant() + "|" + kept.Id.ToString("D") + "=" + (kept.KeepLinkedData ? "1" : "0"));
        }

        foreach (var released in decisions.ReleasedRecords)
        {
            parts.Add("r:" + released.ToLowerInvariant());
        }

        foreach (var root in decisions.Roots)
        {
            parts.Add("s:" + root.ToLowerInvariant());
        }

        foreach (var table in decisions.LogTables ?? new List<string>())
        {
            parts.Add("g:" + table.ToLowerInvariant());
        }

        if (decisions.Options is not null)
        {
            foreach (var option in OptionsThatCount(decisions.Options))
            {
                parts.Add("o:" + option.Key.ToLowerInvariant() + "=" + option.Value);
            }
        }

        parts.Sort(StringComparer.Ordinal);
        return string.Join(";", parts);
    }

    private static bool Matches(string filter, params string[] fields)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        foreach (var field in fields)
        {
            if (field.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    partial void OnShowOnlyUndecidedChanged(bool value)
    {
        RefreshVisibleTables();
    }

    private void MarkOptionTouched(string option)
    {
        if (_applyingStoredState)
        {
            return;
        }

        _touchedOptions.Add(option);
    }

    private void RefreshFilterProblem()
    {
        OnPropertyChanged(nameof(FilterProblem));
        OnPropertyChanged(nameof(CanBuildPlan));
        OnPropertyChanged(nameof(CanRunCleanup));
    }

    public bool CanApplySettingsProfile => IsIdle && PlanWasBuilt && SelectedSettingsProfile is not null;

    public IReadOnlyList<string> DateConditions => CleanupRowFilterText.Operators;


    partial void OnSectionFilterChanged(string value)
    {
        RefreshVisibleSections();
    }

    partial void OnTableFilterChanged(string value)
    {
        RefreshVisibleTables();
    }

    partial void OnKeepFilterChanged(string value)
    {
        RefreshVisibleKeeps();
    }

    [RelayCommand]
    private async Task BuildPlanAsync(CancellationToken cancellationToken)
    {
        if (IsBusy)
        {
            return;
        }

        bool showingStoredPlan = _storedRun is not null;
        string? filterProblem = FilterProblem;
        if (!showingStoredPlan && filterProblem is not null)
        {
            Report("the plan cannot be built: " + filterProblem);
            await _dialogs.ErrorAsync("The condition is not finished", filterProblem);
            return;
        }

        string? sitePath = _resolveSitePath();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            Report("pick a site first: the cleanup reads its connection string");
            await _dialogs.ErrorAsync("The cleanup cannot start", "No site is picked. Choose the site on the Deployment tab: the cleanup reads its connection string.");
            return;
        }

        if (!showingStoredPlan && KeepRows.Count > 0 && !KeepRows.Any(entry => string.Equals(entry.Table, AccountTable, StringComparison.OrdinalIgnoreCase)))
        {
            Report("the keep list holds no account: add one before building the plan, because references of surviving rows to deleted accounts are moved to it instead of being emptied");
            await _dialogs.ErrorAsync("No account is kept", "Add at least one account to the records to keep before building the plan. References of surviving rows to deleted accounts are moved to that account instead of being emptied.");
            return;
        }

        if (!await StopSiteAsync())
        {
            await _dialogs.ErrorAsync("The site is still running", "The cleanup did not build a plan: the site or its application pool did not reach the stopped state. A running site writes rows the plan cannot see. Stop it by hand and build the plan again.");
            return;
        }

        IsBusy = true;

        bool ownerHasChosen = _rootsChosenByOwner && SectionRows.Count > 0;
        if (ownerHasChosen)
        {
            foreach (var row in SectionRows)
            {
                if (row.Keep)
                {
                    _keptBySection.Add(row.Table);
                }
                else
                {
                    _keptBySection.Remove(row.Table);
                }
            }
        }

        var chosenRoots = ownerHasChosen
            ? SectionRows.Where(r => r.DeleteData).Select(r => r.Table).ToList()
            : _storedRoots.ToList();
        chosenRoots = chosenRoots
            .Where(table => !_keptBySection.Contains(table))
            .Where(table => !_savedOverrides.TryGetValue(table, out var decided) || decided != CleanupOverrideAction.Keep)
            .ToList();

        foreach (var row in KeepRows)
        {
            bool keepsData = row.Decision != CleanupKeepText.DropData;
            _keepDataChoice[KeepKey(row.Table, row.Id)] = keepsData;
            int index = _manualKeeps.FindIndex(entry => entry.Id == row.Id && string.Equals(entry.Table, row.Table, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                _manualKeeps[index] = _manualKeeps[index] with { KeepLinkedData = keepsData };
            }
        }

        CollectOverrides();
        await WaitForPendingWritesAsync();
        ClearKeepRows();
        foreach (var row in TableRows)
        {
            row.PropertyChanged -= OnTableRowChanged;
        }

        TableRows.Clear();
        ClearSectionRows();
        Warnings.Clear();
        RunReport.Clear();
        bool planBuilt = false;
        try
        {
            IsBuilding = true;
            BuildProgress = 0;
            string sitePathForRead = sitePath;
            var connection = await Task.Run(() => _connectionStrings.Read(sitePathForRead), cancellationToken);
            if (!connection.RawEntries.TryGetValue("db", out var connectionString) || string.IsNullOrWhiteSpace(connectionString))
            {
                Report("the site has no db connection string");
                return;
            }

            DatabaseName = connection.DbCatalog;
            string? unsupported = DescribeUnsupportedDatabase(connection.DbType, connectionString);
            if (unsupported is not null)
            {
                Report(unsupported);
                return;
            }

            BuildProgress = 3;
            var schemaProgress = new Progress<double>(value => BuildProgress = 3 + value * 0.67);
            _introspection = await Task.Run(() => _introspector.IntrospectAsync(connectionString, schemaProgress, cancellationToken), cancellationToken);
            BuildProgress = 70;
            var introspection = _introspection;
            _classes = await Task.Run(() => _classifier.Classify(introspection), cancellationToken);
            BuildProgress = 72;
            Report($"{connection.DbCatalog}: product {(_introspection.Product.Product.Length == 0 ? "not recognised" : _introspection.Product.Product)}, configuration {(_introspection.Product.ConfigurationVersion.Length == 0 ? "unknown" : _introspection.Product.ConfigurationVersion)}, culture {(_introspection.Product.PrimaryCulture.Length == 0 ? "unknown" : _introspection.Product.PrimaryCulture)}");
            var namedPairs = _introspection.PolymorphicPairs.Where(p => p.SchemaColumnHoldsName && p.Targets.Count > 0).ToList();
            var uidPairs = _introspection.PolymorphicPairs.Where(p => !p.SchemaColumnHoldsName && p.Targets.Count > 0).ToList();
            Report($"polymorphic references: {namedPairs.Count:N0} pair(s) addressed by schema name, {uidPairs.Count:N0} by schema identifier");
            foreach (var pair in namedPairs.Concat(uidPairs).OrderByDescending(p => p.Targets.Sum(t => t.Rows)).Take(10))
            {
                string targets = string.Join(", ", pair.Targets.OrderByDescending(t => t.Rows).Take(5).Select(t => t.SchemaName + " " + t.Rows.ToString("N0")));
                Report($"  {pair.Table}.{pair.IdColumn} by {pair.SchemaColumn}: {targets}");
            }
            await WaitForPendingWritesAsync();
            await LoadSavedDecisionsAsync(connectionString, cancellationToken);
            ApplyRememberedOptionsIfUntouched();
            if (!ownerHasChosen && _storedRoots.Count > 0)
            {
                chosenRoots = _storedRoots.ToList();
            }

            var classesForKeep = _classes;
            var resolved = await Task.Run(
                () => _keepResolver.ResolveAsync(connectionString, introspection, classesForKeep, cancellationToken),
                cancellationToken);
            BuildProgress = 76;
            var decided = _manualKeeps.ToDictionary(
                entry => entry.Table + "|" + entry.Id,
                entry => entry,
                StringComparer.OrdinalIgnoreCase);
            var candidates = resolved
                .Select(known => decided.TryGetValue(known.Table + "|" + known.Id, out var mine)
                    ? known with { KeepLinkedData = mine.KeepLinkedData }
                    : known)
                .Concat(_manualKeeps.Where(manual => !resolved.Any(known =>
                    known.Id == manual.Id && string.Equals(known.Table, manual.Table, StringComparison.OrdinalIgnoreCase))))
                .Select(entry => entry with
                {
                    RepointTarget = _repointTargets.TryGetValue(entry.Table, out var marked) && marked == entry.Id
                })
                .ToList();
            var keepEntries = CleanupKeepSurvival.Keep(candidates, _droppedKeeps)
                .Select(entry => _keepDataChoice.TryGetValue(KeepKey(entry.Table, entry.Id), out bool keepsData)
                    ? entry with { KeepLinkedData = keepsData }
                    : entry)
                .ToList();

            var classes = _classes;
            if (_storedRun is not null)
            {
                _plan = _storedRun.Plan;
                _profile = _storedRun.Profile;
                ApplyStoredProfile(_profile);
                Report(_storedRun.StillOpen
                    ? $"the plan of the unfinished run {_storedRun.RunId} is shown: {_plan.Steps.Count:N0} step(s), {_storedRun.FinishedSteps:N0} already done"
                    : $"the plan of run {_storedRun.RunId} is shown as the database kept it: {_plan.Steps.Count:N0} step(s)");
            }
            else
            {
                _profile = BuildProfile(keepEntries, chosenRoots, CollectOverrides());
                var runProfile = _profile;
                var planProgress = new Progress<double>(value => BuildProgress = 76 + value * 0.21);
                _plan = await Task.Run(() => _planner.BuildPlan(introspection, classes, runProfile, planProgress), cancellationToken);
            }

            if (_plan.AcceptedRoots.Count == 0)
            {
                Report("no section is accepted as a root: tick Delete data on the sections whose data must go");
            }

            BuildProgress = 97;

            foreach (var entry in keepEntries.GroupBy(e => e.Table + "|" + e.Id).Select(g => g.First()))
            {
                AddKeepRow(new CleanupKeepRow(entry.Table, entry.Id, entry.Name, entry.Reason, entry.Mandatory)
                {
                    Decision = CleanupKeepText.Write(!entry.KeepLinkedData),
                    IsRepointTarget = _repointTargets.TryGetValue(entry.Table, out var chosen) && chosen == entry.Id
                });
            }

            if (EmptyLogTables && !EmptyProcessState)
            {
                Report("journals are emptied while the state of process instances is kept: the journal of a process goes but its state stays, so unfinished processes are left without their journal and elements. Switch on empty process state as well, or leave both off");
            }

            PlanWasBuilt = true;
            await RefreshSettingsProfilesAsync();
            PlanHasSteps = _plan.Steps.Count > 0;
            if (!PlanHasSteps)
            {
                Report("the plan has no step: choose the sections whose data must go, or switch on journals, process state or orphan collection. The cleanup cannot run on an empty plan");
            }

            var withoutTarget = _plan.MissingRepointTargets ?? new List<string>();
            PlanWaitsForRepointTargets = withoutTarget.Count > 0;
            if (PlanWaitsForRepointTargets)
            {
                string tables = string.Join(", ", withoutTarget);
                Report($"no kept record is marked as the target of the repoint for: {tables}; references of surviving rows to deleted records of these tables would be emptied. Mark one kept record per table in this list as the target and build the plan again");
            }

            var planned = _plan.Steps
                .Where(s => s.Action is CleanupAction.DeleteAllRows or CleanupAction.DeleteLinkedRows or CleanupAction.DeleteOrphans
                    or CleanupAction.CollectUnusedBlobs or CleanupAction.ReverseGarbageCollect
                    or CleanupAction.CollectOwnedRows or CleanupAction.CollectOwnedHolderRows)
                .GroupBy(s => s.Table, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, DescribePlannedAction, StringComparer.OrdinalIgnoreCase);


            ClearLogTableRows();
            var logClasses = _classes
                .Where(entry => entry.Class == CleanupTableClass.Log)
                .ToDictionary(entry => entry.Table, entry => entry, StringComparer.OrdinalIgnoreCase);
            var sizeByTable = _introspection.Tables.ToDictionary(entry => entry.Name, entry => entry, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in logClasses.Values
                .OrderByDescending(entry => sizeByTable.TryGetValue(entry.Table, out var size) ? size.Rows : 0))
            {
                var info = sizeByTable.TryGetValue(entry.Table, out var found) ? found : null;
                AddLogTableRow(new CleanupLogTableRow(entry.Table, info?.Rows ?? 0, Math.Round(info?.SizeMb ?? 0, 1), entry.Rule, false));
            }

            foreach (var table in _declaredLogs.Where(table => !logClasses.ContainsKey(table))
                .OrderBy(table => table, StringComparer.OrdinalIgnoreCase))
            {
                var info = sizeByTable.TryGetValue(table, out var found) ? found : null;
                AddLogTableRow(new CleanupLogTableRow(table, info?.Rows ?? 0, Math.Round(info?.SizeMb ?? 0, 1), "added by the owner", true));
            }

            RefreshVisibleLogTables();

            var classByTable = _classes.ToDictionary(c => c.Table, c => c, StringComparer.OrdinalIgnoreCase);
            var emptiedWholesale = new HashSet<string>(
                _plan.Steps.Where(step => step.Action == CleanupAction.DeleteAllRows && step.UsesStaging).Select(step => step.Table),
                StringComparer.OrdinalIgnoreCase);
            var rowsSelected = new HashSet<string>(
                _plan.Steps.Where(step => step.UsesStaging
                    && step.Action is CleanupAction.DeleteAllRows or CleanupAction.DeleteLinkedRows or CleanupAction.DeleteOrphans)
                    .Select(step => step.Table),
                StringComparer.OrdinalIgnoreCase);
            foreach (var table in _introspection.Tables.Where(t => t.Rows > 0).OrderByDescending(t => t.Rows))
            {
                var cls = classByTable.TryGetValue(table.Name, out var found) ? found : null;
                string plannedAction = planned.TryGetValue(table.Name, out var what) ? what : CleanupTableRow.NotTouched;
                var savedFilter = FilterOf(table.Name);
                var tableRow = new CleanupTableRow(
                    table.Name,
                    table.Rows,
                    Math.Round(table.SizeMb, 1),
                    cls?.Class.ToString() ?? "Unknown",
                    cls?.Rule ?? string.Empty,
                    plannedAction)
                {
                    Decision = _savedOverrides.TryGetValue(table.Name, out var saved) ? WriteDecision(saved) : "auto",
                    HasCreatedOnColumn = table.HasCreatedOnColumn,
                    EmptiedWhole = emptiedWholesale.Contains(table.Name),
                    RowsDeleted = rowsSelected.Contains(table.Name),
                    FilterOperator = CleanupRowFilterText.WriteFilter(savedFilter),
                    FilterDate = savedFilter?.Date is null ? null : AsDay(savedFilter.Date.Value),
                    FilterMaxRows = savedFilter?.MaxRows is null ? string.Empty : savedFilter.MaxRows.Value.ToString(CultureInfo.InvariantCulture),
            FilterKeepNewest = savedFilter?.KeepNewest is null ? string.Empty : savedFilter.KeepNewest.Value.ToString(CultureInfo.InvariantCulture),
                    FilterLinkedData = CleanupKeepText.Write(savedFilter?.DropData == true)
                };
                tableRow.PropertyChanged += OnTableRowChanged;
                TableRows.Add(tableRow);
            }


            var emptiedBySection = _plan.Steps
                .Where(s => s.Action == CleanupAction.DeleteAllRows)
                .Select(s => s.Table)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rowsByTable = _introspection.Tables.ToDictionary(t => t.Name, t => t, StringComparer.OrdinalIgnoreCase);
            foreach (var section in _introspection.Sections
                .OrderByDescending(section => rowsByTable.TryGetValue(section.Table, out var info) ? info.Rows : 0))
            {
                var info = rowsByTable.TryGetValue(section.Table, out var found) ? found : null;
                string reach = _plan.AcceptedRoots.Contains(section.Table, StringComparer.OrdinalIgnoreCase)
                    ? "root of this plan"
                    : emptiedBySection.Contains(section.Table)
                        ? "emptied whole"
                        : planned.ContainsKey(section.Table)
                            ? "reached through links"
                            : string.Empty;
                var marks = new List<string>();
                if (info?.IsLookup == true)
                {
                    marks.Add("lookup");
                }
                if (section.IsSystemModule)
                {
                    marks.Add("system module");
                }
                if (section.WorkplaceEntries == 0)
                {
                    marks.Add("not in any workplace");
                }

                bool reached = _plan.AcceptedRoots.Contains(section.Table, StringComparer.OrdinalIgnoreCase)
                    || emptiedBySection.Contains(section.Table)
                    || planned.ContainsKey(section.Table);
                AddSectionRow(new CleanupSectionRow(
                    section.Table,
                    info?.Rows ?? 0,
                    string.Join("; ", section.Captions),
                    string.Join(", ", marks),
                    reach,
                    reached)
                {
                    DeleteData = chosenRoots.Contains(section.Table, StringComparer.OrdinalIgnoreCase),
                    Keep = _keptBySection.Contains(section.Table)
                        || (_savedOverrides.TryGetValue(section.Table, out var sectionDecision) && sectionDecision == CleanupOverrideAction.Keep),
                    Planned = reached
                });
            }

            foreach (var warning in _plan.Warnings)
            {
                Warnings.Add(warning);
            }

            RefreshVisibleTables();
            RefreshVisibleSections();
            RefreshVisibleKeeps();
            _rootsChosenByOwner = SectionRows.Count > 0;
            PlanMatchesDecisions = _storedRun is null || PlanAgreesWithDecisions(_profile, _plan);
            RefreshDecisionState();

            BuildProgress = 100;

            int undecided = TableRows.Count(r => r.NeedsDecision);
            EmptiedTables = TableRows.Count(r => r.PlannedAction == "emptied whole");
            ThinnedTables = TableRows.Count(r => r.PlannedAction == "rows linked to deleted records");
            UntouchedTables = TableRows.Count(r => !r.Planned);
            UntouchedSystemTables = TableRows.Count(r => !r.Planned && r.IsSystemTable);
            planBuilt = _plan is not null;
        }
        catch (Exception ex)
        {
            Report("the plan could not be built: " + ex.Message);
        }
        finally
        {
            IsBuilding = false;
        }

        bool planKept = false;
        try
        {
            if (!planBuilt)
            {
                return;
            }

            if (!string.Equals(_resolveSitePath(), sitePath, StringComparison.OrdinalIgnoreCase))
            {
                Report("the plan stays on screen only: the site changed while it was being built, and these decisions and this plan belong to the database they were built from, not to the one picked now. Build the plan again for this site");
                return;
            }

            await PersistDecisionsAsync();
            await StoreBuiltPlanAsync();
            planKept = true;
        }
        finally
        {
            IsBusy = false;
        }

        if (planKept)
        {
            await ShowStoredPlanAsync();
        }
    }

    [RelayCommand]
    private void RemoveFoundKeepRows()
    {
        var found = KeepRows.Where(row => !row.Mandatory && !row.IsRepointTarget && !HeldByConfiguration(row)).ToList();
        var targets = KeepRows.Where(row => !row.Mandatory && row.IsRepointTarget).ToList();
        var lastAccount = KeptAccount(found);
        if (lastAccount is not null)
        {
            found.Remove(lastAccount);
        }

        int held = KeepRows.Count - found.Count;
        foreach (var row in found)
        {
            int index = _manualKeeps.FindIndex(entry => entry.Id == row.Id && string.Equals(entry.Table, row.Table, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                _manualKeeps.RemoveAt(index);
            }

            _droppedKeeps.Add(row.Table + "|" + row.Id);
            DropKeepRow(row);
        }

        SelectedKeepRow = null;
        MarkDecisionsChanged();
        Report(held == 0
            ? $"{found.Count} record(s) removed from the keep list; build the plan again to let them go"
            : $"{found.Count} record(s) removed from the keep list, {held} stayed because the platform runs on them or a setting names them; build the plan again to let the rest go");
        if (lastAccount is not null)
        {
            Report($"Account {lastAccount.Name} stayed in the keep list: references of surviving rows to deleted accounts are moved to it instead of being emptied");
        }

        foreach (var target in targets)
        {
            Report($"{target.Table} {target.Name} stayed in the keep list: it is the target the references of surviving rows are moved to");
        }
    }

    [RelayCommand]
    private void RemoveKeepRow(CleanupKeepRow? row)
    {
        if (row is null)
        {
            return;
        }

        if (row.Mandatory)
        {
            Report($"{row.Table} {row.Name} cannot be released: the platform itself runs on this record");
            return;
        }

        if (row.IsRepointTarget)
        {
            Report($"{row.Table} {row.Name} cannot be released: references of surviving rows to deleted {row.Table} records are moved to it. Mark another kept record of this table as the target first");
            return;
        }

        if (IsLastAccount(row))
        {
            Report($"{row.Table} {row.Name} cannot be released: it is the last account in the keep list, and references of surviving rows to deleted accounts are moved to it instead of being emptied");
            return;
        }

        int index = _manualKeeps.FindIndex(entry => entry.Id == row.Id && string.Equals(entry.Table, row.Table, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            _manualKeeps.RemoveAt(index);
        }

        _droppedKeeps.Add(row.Table + "|" + row.Id);
        DropKeepRow(row);
        SelectedKeepRow = null;
        MarkDecisionsChanged();
    }

    private bool IsLastAccount(CleanupKeepRow row)
    {
        return string.Equals(row.Table, AccountTable, StringComparison.OrdinalIgnoreCase)
            && KeepRows.Count(entry => string.Equals(entry.Table, AccountTable, StringComparison.OrdinalIgnoreCase)) <= 1;
    }

    private CleanupKeepRow? KeptAccount(IReadOnlyCollection<CleanupKeepRow> leaving)
    {
        var accounts = KeepRows
            .Where(entry => string.Equals(entry.Table, AccountTable, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (accounts.Count == 0 || accounts.Any(entry => !leaving.Contains(entry)))
        {
            return null;
        }

        return accounts.FirstOrDefault(entry => entry.Reason is not null && entry.Reason.Contains("own company", StringComparison.OrdinalIgnoreCase))
            ?? accounts[0];
    }

    private async Task UpdateRunProgressAsync(string connectionString, int epoch)
    {
        try
        {
            var progress = await _executor.ReadProgressAsync(connectionString, _lastTracedStep, CancellationToken.None);
            if (epoch != _runEpoch)
            {
                return;
            }

            if (!progress.RunInProgress || progress.StepsTotal == 0)
            {
                if (HasLiveRunElsewhere)
                {
                    HasLiveRunElsewhere = false;
                    Report("the cleanup that was running on this database elsewhere has finished");
                }
                return;
            }

            if (IsRunning && progress.RunId != Guid.Empty)
            {
                _activeRunId = progress.RunId;
                _activeRunConnection = connectionString;
            }

            IsPreparing = progress.Phase.Length > 0;
            RunProgress = Math.Min(100, progress.StepsFinished * 100.0 / progress.StepsTotal);
            RunStateText = Describe(progress, IsRunning ? "running" : "stopped");
            ApplyRunState(progress, IsRunning ? "running" : "stopped", string.Empty);
            AppendExecutionLog(progress, connectionString);
        }
        catch (Exception ex)
        {
            Report("the progress could not be read: " + ex.Message);
        }
    }

    private static string Describe(CleanupRunProgress progress, string state)
    {
        if (progress.Phase.Length > 0)
        {
            return $"{state}: {progress.Phase}{DescribeBorrowed(progress)}";
        }

        string where = progress.CurrentTable.Length == 0
            ? string.Empty
            : progress.CurrentStepSeconds > 0
                ? $", now on step {progress.CurrentStepNumber:N0} {progress.CurrentTable} {progress.CurrentAction}, held there for {DescribeElapsed(progress.CurrentStepSeconds)}"
                : $", last step {progress.CurrentStepNumber:N0} {progress.CurrentTable} {progress.CurrentAction}";
        return $"{state}: {progress.StepsFinished:N0} of {progress.StepsTotal:N0} step(s) finished, {progress.RowsDeleted:N0} row(s) deleted so far{where}{DescribeBorrowed(progress)}";
    }

    private static string DescribeElapsed(double seconds)
    {
        if (seconds < 90)
        {
            return $"{seconds:N0} second(s)";
        }

        if (seconds < 5400)
        {
            return $"{seconds / 60:N0} minute(s)";
        }

        return $"{seconds / 3600:N1} hour(s)";
    }

    public bool HasRunNote => RunNoteText.Length > 0;

    private void ApplyRunState(CleanupRunProgress progress, string state, string note)
    {
        RunStateLabel = state;
        RunStepsText = progress.StepsTotal == 0
            ? "not known yet"
            : $"{progress.StepsFinished:N0} of {progress.StepsTotal:N0}";
        RunOperationsText = $"{progress.RowsDeleted:N0}";
        RunElapsedText = progress.CurrentStepSeconds > 0 ? DescribeElapsed(progress.CurrentStepSeconds) : "-";
        if (progress.Phase.Length > 0)
        {
            RunCurrentText = progress.Phase;
        }
        else if (progress.CurrentTable.Length > 0)
        {
            RunCurrentText = $"step {progress.CurrentStepNumber:N0}   {progress.CurrentTable} - {progress.CurrentAction}";
        }
        else
        {
            RunCurrentText = "-";
        }

        string borrowed = progress.BorrowedIndexes == 0
            ? string.Empty
            : $"{progress.BorrowedIndexes:N0} index(es) are still borrowed from the schema, so the site must stay stopped until this run finishes or is closed";
        if (note.Length > 0 && borrowed.Length > 0)
        {
            RunNoteText = note + "; " + borrowed;
            return;
        }

        RunNoteText = note + borrowed;
    }

    private void ClearRunState()
    {
        _lastRunStateReported = string.Empty;
        RunStateText = string.Empty;
        RunStateLabel = string.Empty;
        RunStepsText = string.Empty;
        RunOperationsText = string.Empty;
        RunElapsedText = string.Empty;
        RunCurrentText = string.Empty;
        RunNoteText = string.Empty;
    }

    private static string DescribeLastSeen(CleanupRunProgress progress)
    {
        if (progress.HeartbeatAgeSeconds < 0)
        {
            return ", and nothing has reported itself on it since it was opened";
        }

        return progress.HeartbeatAgeSeconds < 60
            ? $", last reported {progress.HeartbeatAgeSeconds:N0} second(s) ago"
            : $", last reported {progress.HeartbeatAgeSeconds / 60:N0} minute(s) ago";
    }

    private static string DescribeBorrowed(CleanupRunProgress progress)
    {
        if (progress.BorrowedIndexes == 0)
        {
            return string.Empty;
        }

        return $"; {progress.BorrowedIndexes:N0} index(es) are still borrowed from the schema, so the site must stay stopped until this run finishes or is closed";
    }

    private async Task FlushRunLogAsync(bool force)
    {
        if (!force && !await _runLogGate.WaitAsync(0))
        {
            return;
        }

        if (force)
        {
            await _runLogGate.WaitAsync();
        }

        try
        {
            while (true)
            {
                var runId = _activeRunId;
                if (runId == Guid.Empty)
                {
                    return;
                }

                string? connectionString = _activeRunConnection;
                if (string.IsNullOrWhiteSpace(connectionString))
                {
                    return;
                }

                List<string> pending;
                lock (_runLogBuffer)
                {
                    if (_runLogBuffer.Count == 0 || (!force && _runLogBuffer.Count < 25))
                    {
                        return;
                    }

                    pending = new List<string>(_runLogBuffer);
                    _runLogBuffer.Clear();
                }

                try
                {
                    await _executor.AppendRunLogAsync(connectionString, runId, pending, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    lock (_runLogBuffer)
                    {
                        _runLogBuffer.InsertRange(0, pending);
                    }

                    _output.WriteLine("[cleanup] the run log could not be written to the database and stays in memory: " + ex.Message);
                    return;
                }

                if (!force)
                {
                    return;
                }
            }
        }
        finally
        {
            _runLogGate.Release();
        }
    }

    private async Task RestoreRunLogAsync(Guid runId)
    {
        string? connectionString = TryGetConnectionString(quiet: true);
        if (connectionString is null)
        {
            return;
        }

        try
        {
            var lines = await _executor.ReadRunLogAsync(connectionString, runId, 3000, CancellationToken.None);
            if (lines.Count == 0)
            {
                return;
            }

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                ExecutionLog.Clear();
                foreach (var line in lines)
                {
                    ExecutionLog.Add(line);
                }
            });

            Report($"the log of run {runId} is restored from the database: {lines.Count:N0} line(s)");
        }
        catch (Exception ex)
        {
            Report("the log of the stored run could not be read: " + ex.Message);
        }
    }

    private void AppendExecutionLog(CleanupRunProgress progress, string connectionString)
    {
        if (progress.RunId != Guid.Empty)
        {
            _activeRunId = progress.RunId;
            _activeRunConnection = connectionString;
        }

        foreach (var step in progress.RecentSteps)
        {
            if (step.StepNumber <= _lastTracedStep)
            {
                continue;
            }

            _lastTracedStep = step.StepNumber;
            string line = $"{DateTime.Now:HH:mm:ss}  step {step.StepNumber,6}  {step.Table,-34} {step.Action,-22} {step.Status,-8} {step.AffectedRows,12:N0} row(s)  {step.Seconds,7:N1} s";
            AddExecutionLine(line);
        }
    }

    private void WriteExecutionLogLine(string line)
    {
        if (!SaveExecutionLogToFile)
        {
            return;
        }

        AppendToFile(ExecutionLogPath, line, () => SaveExecutionLogToFile = false);
    }

    private void AppendToFile(string path, string line, Action stopWriting)
    {
        try
        {
            System.IO.File.AppendAllText(path, line + Environment.NewLine);
        }
        catch (Exception ex)
        {
            stopWriting();
            Report($"the log could not be written to {path}: " + ex.Message);
        }
    }

    private void StartFile(string path, Action stopWriting)
    {
        try
        {
            System.IO.File.WriteAllText(path, string.Empty);
        }
        catch (Exception ex)
        {
            stopWriting();
            Report($"the log file {path} could not be started: " + ex.Message);
        }
    }

    private void WatchCollectionForFile(
        ObservableCollection<string> lines,
        string path,
        Func<bool> enabled,
        Action stopWriting)
    {
        lines.CollectionChanged += (_, args) =>
        {
            if (!enabled())
            {
                return;
            }

            if (args.Action == NotifyCollectionChangedAction.Reset)
            {
                StartFile(path, stopWriting);
                return;
            }

            if (args.Action != NotifyCollectionChangedAction.Add || args.NewItems is null)
            {
                return;
            }

            foreach (var item in args.NewItems)
            {
                AppendToFile(path, item?.ToString() ?? string.Empty, stopWriting);
            }
        };
    }

    [RelayCommand]
    private async Task ContinueCleanupAsync(CancellationToken cancellationToken)
    {
        if (IsBusy)
        {
            Report("the cleanup cannot start: another operation is running");
            return;
        }

        string? connectionString = TryGetConnectionString();
        if (connectionString is null)
        {
            return;
        }

        CleanupOpenRun? carried;
        IsBusy = true;
        try
        {
            Report("reading the plan and the decisions kept in the database");
            carried = await _executor.ReadLastPlanAsync(connectionString, cancellationToken);
            if (carried is null)
            {
                Report("the database holds no plan to load: build one");
                await _dialogs.ErrorAsync(
                    "No plan in the database",
                    "No run of this database carries a plan with its decisions, so there is nothing to load. Press Build plan.");
                return;
            }

            _storedRun = carried;
            IsContinuation = carried.StillOpen;
            _activeRunId = carried.RunId;
            _activeRunConnection = connectionString;
            ShowStoredOutcome(carried);
            await RestoreRunLogAsync(carried.RunId);
        }
        catch (OperationCanceledException)
        {
            Report("reading the open run was stopped");
            return;
        }
        catch (Exception ex)
        {
            Report("the open run could not be read: " + ex.Message);
            await _dialogs.ErrorAsync("The open run could not be read", ex.Message);
            return;
        }
        finally
        {
            IsBusy = false;
        }

        try
        {
            await BuildPlanAsync(cancellationToken);
        }
        finally
        {
            _storedRun = null;
        }

        if (_plan is not null)
        {
            _savedSignature = Signature(CurrentDecisions());
            RefreshDecisionState();
        }
        Report("tick the confirmation and press Run cleanup to use this plan");
    }

    private void ApplyStoredProfile(CleanupProfile profile)
    {
        _applyingStoredState = true;
        try
        {

            var options = _rememberedOptions;
            if (options is not null && options.ContainsKey("EmptyLogTables"))
            {
                EmptyLogTables = options.TryGetValue("EmptyLogTables", out var logs) && logs == "1";
                EmptyProcessState = options.TryGetValue("EmptyProcessState", out var state) && state == "1";
                CollectOrphans = options.TryGetValue("CollectOrphans", out var orphans) && orphans == "1";
            }
            else
            {
                EmptyLogTables = profile.EmptyLogTables;
                EmptyProcessState = profile.EmptyStateTables;
                CollectOrphans = profile.CollectOrphans;
            }

            _declaredLogs.Clear();
            foreach (var table in profile.DeclaredLogTables ?? new List<string>())
            {
                _declaredLogs.Add(table);
            }

        }
        finally
        {
            _applyingStoredState = false;
        }

        _ = RestoreProfileOfPlanAsync(profile.SettingsProfileId);
    }

    private async Task RestoreProfileOfPlanAsync(Guid? profileId)
    {
        int generation = _siteGeneration;
        if (profileId is null || profileId.Value == Guid.Empty)
        {
            _applyingStoredState = true;
            try
            {
                SelectedSettingsProfile = null;
            }
            finally
            {
                _applyingStoredState = false;
            }

            _appliedProfileId = Guid.Empty;
            return;
        }

        CleanupSettingsProfile? found;
        try
        {
            found = await _settingsProfiles.LoadByIdAsync(ProfileScope(), profileId.Value, CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (generation != _siteGeneration)
            {
                return;
            }

            Report("the profile this plan was built from could not be read: " + ex.Message);
            return;
        }

        if (generation != _siteGeneration)
        {
            return;
        }

        await RefreshSettingsProfilesAsync();
        if (generation != _siteGeneration)
        {
            return;
        }

        _applyingStoredState = true;
        try
        {
            SelectedSettingsProfile = found is null ? null : found.Name;
        }
        finally
        {
            _applyingStoredState = false;
        }

        _appliedProfileId = found?.Id ?? Guid.Empty;
        Report(found is null
            ? $"the profile this plan was built from is gone from this computer: its identifier is {profileId.Value}"
            : $"this plan was built from the profile {found.Name}");
    }

    private void ShowStoredOutcome(CleanupOpenRun stored)
    {
        var outcome = stored.Outcome;
        if (outcome is null)
        {
            return;
        }

        RunReport.Clear();
        string duration = outcome.FinishedOn is null
            ? "not finished"
            : $"{(outcome.FinishedOn.Value - outcome.StartedOn).TotalMinutes:N1} min";
        RunReport.Add($"run {stored.RunId} of {outcome.StartedOn.LocalDateTime:yyyy-MM-dd HH:mm}: {outcome.Status}, {duration}");
        RunReport.Add(string.Empty);
        if (outcome.RowsBefore > 0)
        {
            RunReport.Add($"rows before   {outcome.RowsBefore,14:N0}");
            RunReport.Add($"rows deleted  {outcome.RowsBefore - outcome.RowsAfter,14:N0}");
            RunReport.Add($"rows left     {outcome.RowsAfter,14:N0}");
        }
        else
        {
            RunReport.Add("rows before and after are not in the journal of this run: it was written by a version that did not keep them");
        }

        RunReport.Add(string.Empty);
        RunReport.Add($"listed to stay{outcome.RowsMaterialized,14:N0}");
        RunReport.Add($"row operations{outcome.RowsAffected,14:N0}");
        RunReport.Add(string.Empty);
        if (outcome.Invariants.Count > 0)
        {
            RunReport.Add($"checks        {outcome.Invariants.Count(entry => entry.Passed)} of {outcome.Invariants.Count} passed");
            foreach (var invariant in outcome.Invariants.Where(entry => !entry.Passed))
            {
                RunReport.Add($"  FAILED {invariant.Name}: observed {invariant.Observed}");
            }
        }
        else
        {
            RunReport.Add("checks        not in the journal of this run");
        }

        RunReport.Add($"steps         {outcome.StepsDone:N0} done, {outcome.StepsSkipped:N0} had nothing to do, {outcome.FailedSteps.Count:N0} failed");
        foreach (var failed in outcome.FailedSteps)
        {
            RunReport.Add("  " + failed);
        }

        Report($"the report of run {stored.RunId} is restored from the database");
    }

    [RelayCommand]
    private async Task ResetRunStateAsync()
    {
        if (IsBusy || IsRunning || IsPreparing)
        {
            return;
        }

        IsBusy = true;
        try
        {
            string? connectionString = TryGetConnectionString();
            if (connectionString is null)
            {
                return;
            }

            string question = HasLiveRunElsewhere
                ? "Another cleanup holds the application lock of this database. This window cannot close its run while that lock is held. Wait for it to finish, or stop the process that owns it before retrying. Check again?"
                : "Mark the run that the database still holds as cancelled, so a new run can start from the beginning? The rows already deleted stay deleted, and the next run rebuilds its working sets.";
            if (!await _dialogs.ConfirmAsync("Release the open run", question))
            {
                return;
            }

            string outcome = await _executor.CancelOpenRunAsync(connectionString, CancellationToken.None);
            Report(outcome);
        }
        catch (Exception ex)
        {
            Report("the open run could not be cancelled: " + ex.Message);
            await _dialogs.ErrorAsync("The open run could not be cancelled", ex.Message);
        }
        finally
        {
            IsBusy = false;
            await ShowOpenRunAsync();
        }
    }

    public async Task ShowStoredPlanAsync(bool quiet = false)
    {
        if (IsBusy || IsRunning || IsPreparing)
        {
            return;
        }

        int generation = _siteGeneration;
        string? connectionString = TryGetConnectionString(quiet: true);
        if (connectionString is null)
        {
            return;
        }

        try
        {
            var stored = await _executor.ReadLastPlanAsync(connectionString, CancellationToken.None);
            if (generation != _siteGeneration)
            {
                return;
            }

            HasStoredPlan = stored is not null;
            if (quiet)
            {
                return;
            }

            if (stored is null)
            {
                Report("no run of this database carries a plan with its decisions, so there is nothing to load: build a plan");
                return;
            }

            Report(stored.StillOpen
                ? $"the database holds run {stored.RunId} unfinished: {stored.Plan.Steps.Count:N0} step(s), {stored.FinishedSteps:N0} already done. Load plan continues it"
                : $"the database keeps the plan of run {stored.RunId}: {stored.Plan.Steps.Count:N0} step(s). Take it with Load plan instead of building a new one");
        }
        catch (Exception ex)
        {
            if (quiet || generation != _siteGeneration)
            {
                return;
            }

            Report("the stored plan could not be read: " + ex.Message);
        }
    }

    public async Task ShowOpenRunAsync()
    {
        if (IsBusy || IsRunning || IsPreparing)
        {
            return;
        }

        int generation = _siteGeneration;
        string? connectionString = TryGetConnectionString(quiet: true);
        if (connectionString is null)
        {
            return;
        }

        int ticket = ++_runWatchIssued;
        try
        {
            var progress = await _executor.ReadProgressAsync(connectionString, _lastTracedStep, CancellationToken.None);
            if (IsBusy || IsRunning || IsPreparing || generation != _siteGeneration || ticket <= _runWatchApplied)
            {
                return;
            }

            _runWatchApplied = ticket;

            if (!progress.RunInProgress || progress.StepsTotal == 0)
            {
                OpenRunIsStuck = null;
                HasOpenRun = false;
                StopLiveRunWatch();
                ClearRunState();
                if (HasLiveRunElsewhere)
                {
                    HasLiveRunElsewhere = false;
                    StopLiveRunWatch();
                    ClearRunState();
                    Report("the cleanup that was running on this database elsewhere has finished");
                }
                return;
            }

            IsRunning = false;
            HasOpenRun = true;
            IsPreparing = false;
            bool heldByAnother = progress.RunIsAlive;
            HasLiveRunElsewhere = heldByAnother;
            if (heldByAnother)
            {
                StartLiveRunWatch();
            }
            else
            {
                StopLiveRunWatch();
            }
            RunProgress = Math.Min(100, progress.StepsFinished * 100.0 / progress.StepsTotal);
            OpenRunIsStuck = progress.RunIsAlive
                ? null
                : await _executor.WhyRunCannotContinueAsync(connectionString, progress.RunId, CancellationToken.None);
            string lastSeen = DescribeLastSeen(progress);
            string tail = OpenRunIsStuck is { } stuck
                ? "; it cannot be continued because " + stuck + ". Close it with Cancel cleanup before building a new plan"
                : heldByAnother
                    ? "; wait for it to finish"
                    : "; Run cleanup continues it";
            RunStateText = heldByAnother
                ? Describe(progress, "a cleanup of this database is running elsewhere") + lastSeen + tail
                : Describe(progress, "an unfinished run waits here") + lastSeen + tail;
            ApplyRunState(
                progress,
                heldByAnother ? "running elsewhere" : "unfinished run",
                OpenRunIsStuck is { } blocked
                    ? "it cannot be continued because " + blocked + ". Close it with Cancel cleanup before building a new plan"
                    : heldByAnother ? "wait for it to finish" : "Run cleanup continues it");
            string stateToReport = $"{progress.RunId}: " + Describe(progress with { CurrentStepSeconds = 0 }, heldByAnother ? "running elsewhere" : "unfinished run") + tail;
            if (!string.Equals(stateToReport, _lastRunStateReported, StringComparison.Ordinal))
            {
                _lastRunStateReported = stateToReport;
                Report(RunStateText);
                if (!progress.RunIsAlive)
                {
                    string? borrowed = await _executor.DescribeBorrowedSchemaAsync(connectionString, progress.RunId, CancellationToken.None);
                    if (borrowed is not null)
                    {
                        Report("this run borrowed from the schema and did not give it back: " + borrowed
                            + ". Do not start the site until the run is continued or closed with Cancel cleanup, which puts them back");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (generation != _siteGeneration || ticket <= _runWatchApplied)
            {
                return;
            }

            Report("the open run could not be read: " + ex.Message);
        }
    }

    private void StartLiveRunWatch()
    {
        if (_liveRunWatch is not null)
        {
            return;
        }

        _liveRunWatch = new Avalonia.Threading.DispatcherTimer(
            TimeSpan.FromSeconds(15),
            Avalonia.Threading.DispatcherPriority.Background,
            async (_, _) => await ShowOpenRunAsync());
        _liveRunWatch.Start();
    }

    private void StopLiveRunWatch()
    {
        if (_liveRunWatch is null)
        {
            return;
        }

        _liveRunWatch.Stop();
        _liveRunWatch = null;
    }

    public async Task ShowStoredDecisionsAsync(bool quiet = false)
    {
        int generation = _siteGeneration;
        string? connectionString = TryGetConnectionString(quiet: true);
        if (connectionString is null)
        {
            return;
        }

        try
        {
            var stored = await _decisions.LoadAsync(connectionString, CancellationToken.None);
            if (generation != _siteGeneration)
            {
                return;
            }

            WarnAboutGeneralCondition(stored.Options, "This database");
            if (stored.Tables.Count + stored.KeptRecords.Count + stored.ReleasedRecords.Count + stored.Roots.Count == 0)
            {
                return;
            }

            _applyingStoredState = true;

            _savedOverrides.Clear();
            _savedFilters.Clear();
            foreach (var table in stored.Tables)
            {
                _savedOverrides[table.Table] = table.Action;
                if (table.RowFilter is not null && table.RowFilter.IsSet)
                {
                    _savedFilters[table.Table] = table.RowFilter;
                }
            }

            _manualKeeps.Clear();
            _manualKeeps.AddRange(stored.KeptRecords);
            LoadRepointTargets(stored.KeptRecords);
            _rememberedOptions = stored.Options;
            _declaredLogs.Clear();
            foreach (var table in stored.LogTables ?? new List<string>())
            {
                _declaredLogs.Add(table);
            }
            _keepDataChoice.Clear();
            foreach (var kept in stored.KeptRecords)
            {
                _keepDataChoice[KeepKey(kept.Table, kept.Id)] = kept.KeepLinkedData;
            }

            _droppedKeeps.Clear();
            foreach (var released in stored.ReleasedRecords)
            {
                _droppedKeeps.Add(released);
            }

            _storedRoots = stored.Roots.ToList();
            _savedSignature = Signature(stored);
            _persistedDecisions = stored;
            _persistFailureReported = false;

            _rootsChosenByOwner = stored.Roots.Count > 0;
            RefreshDecisionState();
            if (!quiet)
            {
                int conditions = stored.Tables.Count(table => table.RowFilter is not null && table.RowFilter.IsSet);
                Report($"decisions read from the database: {stored.Tables.Count} table(s), {conditions} of them with a row condition, {stored.KeptRecords.Count} record(s) kept, {stored.ReleasedRecords.Count} released, {stored.Roots.Count} root(s). The lists stay empty until a plan is there: press Load plan to take the one this database keeps, or Build plan to walk the schema again");
            }
        }
        catch (Exception ex)
        {
            if (generation != _siteGeneration)
            {
                return;
            }

            Report("the stored decisions could not be read: " + ex.Message);
        }
        finally
        {
            _applyingStoredState = false;
        }
    }

    public IReadOnlyList<KeepPickerSource> BuildPickerSources()
    {
        return SectionRows
            .Where(section => section.DeleteData && section.Rows > 0)
            .Select(section => new KeepPickerSource(section.Table, section.Captions, section.Rows))
            .ToList();
    }

    public IReadOnlyList<CleanupKeepEntry> CurrentKeepEntries()
    {
        return KeepRows
            .Select(row => new CleanupKeepEntry(row.Table, row.Id, row.Name, row.Reason, row.Decision != CleanupKeepText.DropData))
            .ToList();
    }

    public string? TryGetConnectionString(bool quiet = false)
    {
        string? sitePath = _resolveSitePath();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            if (!quiet)
            {
                Report("pick a site first: the cleanup reads its connection string");
            }
            return null;
        }

        var connection = _connectionStrings.Read(sitePath);
        if (!connection.RawEntries.TryGetValue("db", out var connectionString) || string.IsNullOrWhiteSpace(connectionString))
        {
            if (!quiet)
            {
                Report("the site has no db connection string");
            }
            return null;
        }

        string? unsupported = DescribeUnsupportedDatabase(connection.DbType, connectionString);
        if (unsupported is not null)
        {
            if (!quiet)
            {
                Report(unsupported);
            }
            return null;
        }

        return connectionString;
    }

    [RelayCommand]
    private async Task RemoveCleanupTablesAsync()
    {
        if (IsBusy || IsRunning)
        {
            Report("the cleanup tables cannot be removed while an operation is running");
            return;
        }

        string? connectionString = TryGetConnectionString();
        if (connectionString is null)
        {
            return;
        }

        bool confirmed = await _dialogs.ConfirmAsync(
            "Remove the cleanup tables",
            "Every table this tool keeps in the database goes: the journal of the runs with their plans and logs, the decisions, the records to keep, the chosen roots and the working sets. The data of Creatio is not touched. The plans kept in the database are lost and cannot be loaded again. Remove them?");
        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        await WaitForPendingWritesAsync();
        await _persistGate.WaitAsync();
        try
        {
            var removal = await _executor.RemoveOwnTablesAsync(connectionString, CancellationToken.None);
            Report(removal.Note);
            if (!removal.Removed)
            {
                await _dialogs.ErrorAsync("The cleanup tables stay", removal.Note);
                return;
            }

            ForgetSite(true);
            Report("the cleanup starts from nothing on this database: build a plan when you need one");
        }
        catch (Exception ex)
        {
            Report("the cleanup tables could not be removed: " + ex.Message);
            await _dialogs.ErrorAsync("The cleanup tables could not be removed", ex.Message);
        }
        finally
        {
            _persistGate.Release();
            IsBusy = false;
        }
    }

    public void ForgetSite()
    {
        if (IsBusy)
        {
            Report("the site stays as it is while the cleanup works on this database: what is on screen belongs to the run in progress");
            return;
        }

        ForgetSite(false);
    }

    private void ForgetSite(bool leavingNothingBehind)
    {
        _applyingStoredState = true;
        _leavingNothingBehind = leavingNothingBehind;
        try
        {
            ResetSiteState();
        }
        finally
        {
            _leavingNothingBehind = false;
            _applyingStoredState = false;
        }
    }

    private void ResetSiteState()
    {
        _siteGeneration++;
        _touchedOptions.Clear();
        _appliedProfileId = Guid.Empty;
        _appliedProfile = null;
        _introspection = null;
        _classes = Array.Empty<CleanupTableClassification>();
        _plan = null;
        _profile = null;
        _storedRun = null;
        _savedSignature = string.Empty;
        _rootsChosenByOwner = false;
        _storedRoots = new List<string>();
        _lastTracedStep = 0;
        _keptBySection.Clear();
        _manualKeeps.Clear();
        _repointTargets.Clear();
        _declaredLogs.Clear();
        _keepDataChoice.Clear();
        _droppedKeeps.Clear();
        _releasedNames.Clear();
        _savedOverrides.Clear();
        _savedFilters.Clear();
        _activeRunId = Guid.Empty;
        _activeRunConnection = null;
        lock (_runLogBuffer)
        {
            _runLogBuffer.Clear();
        }

        _persistedDecisions = null;
        _persistFailureReported = false;
        ClearKeepRows();
        ClearSectionRows();
        TableRows.Clear();
        LogTableRows.Clear();
        RefreshVisibleTables();
        RefreshVisibleLogTables();
        RefreshVisibleSections();
        RefreshVisibleKeeps();
        Warnings.Clear();
        RunReport.Clear();
        ExecutionLog.Clear();
        HasStoredPlan = false;
        HasOpenRun = false;
        OpenRunIsStuck = null;
        HasLiveRunElsewhere = false;
        StopLiveRunWatch();
        ClearRunState();
        ConfirmExecute = false;
        PlanHasSteps = false;
        PlanWasBuilt = false;
        IsContinuation = false;
        HasUnsavedDecisions = false;
        PlanMatchesDecisions = true;
        DatabaseName = string.Empty;
        _rememberedOptions = null;
        EmptyLogTables = false;
        EmptyProcessState = false;
        CollectOrphans = false;
        AfterRun = CleanupAfterRun.Nothing;
        Broker = CleanupBrokerChoice.Leave;
        GeneralConditionWarning = null;
        SelectedSettingsProfile = null;
        SettingsProfiles.Clear();
        if (!_leavingNothingBehind)
        {
            _ = RefreshSettingsProfilesAsync();
        }
    }

    public void AddPickedRecords(IReadOnlyList<CleanupKeepEntry> picked)
    {
        int added = 0;
        foreach (var entry in picked)
        {
            if (KeepRows.Any(row => row.Id == entry.Id && string.Equals(row.Table, entry.Table, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _manualKeeps.Add(entry);
            _keepDataChoice[KeepKey(entry.Table, entry.Id)] = entry.KeepLinkedData;
            AddKeepRow(new CleanupKeepRow(entry.Table, entry.Id, entry.Name, entry.Reason)
            {
                Decision = CleanupKeepText.Write(!entry.KeepLinkedData)
            });
            added++;
        }

        RefreshVisibleKeeps();
        MarkDecisionsChanged();
        Report(added == 0
            ? "nothing added: those records are already on the keep list"
            : $"{added} record(s) added to the keep list; build the plan again to hold them back");
    }

    public async Task<CleanupBrokerState?> ReadBrokerStateAsync()
    {
        string? connectionString = TryGetConnectionString(true);
        if (connectionString is null)
        {
            return null;
        }

        return await _executor.ReadBrokerStateAsync(connectionString, CancellationToken.None);
    }

    public void ApplyOptions(CleanupOptionsChoice choice)
    {
        EmptyLogTables = choice.EmptyJournals;
        EmptyProcessState = choice.EmptyProcessState;
        CollectOrphans = choice.CollectOrphans;
        AfterRun = choice.AfterRun;
        Broker = choice.Broker;
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task RunAfterCleanupStepsNowAsync(CancellationToken cancellationToken)
    {
        if (IsBusy || IsRunning || IsPreparing)
        {
            return;
        }

        string? connectionString = TryGetConnectionString();
        if (connectionString is null)
        {
            return;
        }

        if (AfterRun == CleanupAfterRun.Nothing)
        {
            Report("nothing is chosen to run after the cleanup: pick a step in Options first");
            return;
        }

        IsBusy = true;
        MaintenanceProgress = 0;
        IsMaintaining = true;
        RunReport.Clear();
        var started = DateTimeOffset.Now;
        try
        {
            var broker = CleanupMaintenanceChoices.EffectiveBroker(AfterRun, Broker);
            Report($"running the steps after the cleanup on {DatabaseName}: {CleanupMaintenanceChoices.NameOf(AfterRun)}, Service Broker: {CleanupMaintenanceChoices.NameOf(broker)}");
            var result = await _executor.MaintainAsync(connectionString, AfterRun, broker, Report, cancellationToken,
                value => Avalonia.Threading.Dispatcher.UIThread.Post(() => MaintenanceProgress = value));
            RunReport.Add($"steps after the cleanup on {DatabaseName}: {result.Status} in {(DateTimeOffset.Now - started).TotalMinutes:N1} min");
            RunReport.Add(string.Empty);
            foreach (string note in result.Notes)
            {
                RunReport.Add(note);
            }

            if (result.Status is CleanupRunStatus.LogNotSimple or CleanupRunStatus.DatabaseBusy or CleanupRunStatus.UnsupportedEngine)
            {
                string reason = string.Join("; ", result.Notes);
                Report($"the steps after the cleanup did not start ({result.Status}): {reason}");
                if (result.Status == CleanupRunStatus.LogNotSimple)
                {
                    await _dialogs.ErrorAsync("The database is not in SIMPLE recovery", reason + ".");
                }

                return;
            }

            Report($"the steps after the cleanup finished: {result.Status}");
        }
        catch (OperationCanceledException)
        {
            Report("the steps after the cleanup were stopped by the owner; what already ran stays done");
            RunReport.Add("the steps after the cleanup were stopped by the owner; what already ran stays done, the Execution log shows how far they got");
        }
        catch (Exception ex)
        {
            Report("the steps after the cleanup stopped: " + ex.Message);
            RunReport.Add("the steps after the cleanup stopped: " + ex.Message);
        }
        finally
        {
            IsMaintaining = false;
            IsBusy = false;
        }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task RunCleanupAsync(CancellationToken cancellationToken)
    {
        if (IsBusy || IsRunning || IsPreparing)
        {
            Report("the cleanup cannot start: another operation is running");
            await _dialogs.ErrorAsync("The cleanup cannot start", "Another operation of this window is still running. Wait for it to finish and press the button again.");
            return;
        }

        IsBusy = true;
        try
        {
            if (_plan is null || _introspection is null || _profile is null)
            {
                Report("build a plan first");
                await _dialogs.ErrorAsync("The cleanup cannot start", "No plan is loaded. Press Build plan first.");
                return;
            }

            if (!ConfirmExecute)
            {
                Report("tick the confirmation first: the cleanup deletes rows and cannot be undone");
                await _dialogs.ErrorAsync("The cleanup cannot start", "Tick the confirmation first: the cleanup deletes rows and cannot be undone.");
                return;
            }

            var tablesWithoutTarget = KeepRows
                .GroupBy(row => row.Table, StringComparer.OrdinalIgnoreCase)
                .Where(group => !group.Any(row => row.IsRepointTarget))
                .Select(group => group.Key)
                .OrderBy(table => table, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (tablesWithoutTarget.Count > 0)
            {
                string waiting = string.Join(", ", tablesWithoutTarget);
                Report($"the cleanup cannot start: no kept record is marked as the target of the repoint for {waiting}");
                await _dialogs.ErrorAsync(
                    "No target chosen for the repoint",
                    $"These tables keep records but none of them is marked as the target of the repoint: {waiting}. References of surviving rows to deleted records of these tables would be emptied. Tick the target of the repoint on one kept record of each table, then run the cleanup again.");
                return;
            }

            if (PlanWaitsForRepointTargets)
            {
                string missing = string.Join(", ", _plan.MissingRepointTargets ?? new List<string>());
                Report($"the cleanup cannot start: no kept record is marked as the target of the repoint for {missing}");
                await _dialogs.ErrorAsync(
                    "No target chosen for the repoint",
                    $"References of surviving rows to deleted records of these tables would be emptied: {missing}. Tick the target of the repoint on one kept record of each of these tables, then build the plan again.");
                return;
            }

            string? sitePath = _resolveSitePath();
            if (string.IsNullOrWhiteSpace(sitePath))
            {
                Report("pick a site first: the cleanup reads its connection string");
                return;
            }

            RunReport.Clear();
            var connection = _connectionStrings.Read(sitePath);
            if (!connection.RawEntries.TryGetValue("db", out var connectionString) || string.IsNullOrWhiteSpace(connectionString))
            {
                Report("the site has no db connection string");
                return;
            }

            string? unsupported = DescribeUnsupportedDatabase(connection.DbType, connectionString);
            if (unsupported is not null)
            {
                Report(unsupported);
                return;
            }

            string? logRisk = await _executor.DescribeTransactionLogRiskAsync(connectionString, cancellationToken);
            if (logRisk is not null)
            {
                Report($"cleanup did not start ({CleanupRunStatus.LogNotSimple}): {logRisk}");
                ConfirmExecute = false;
                await _dialogs.ErrorAsync("The database is not in SIMPLE recovery", logRisk + ".");
                return;
            }

            if (!await StopSiteAsync())
            {
                ConfirmExecute = false;
                await _dialogs.ErrorAsync("The site is still running", "The cleanup did not start: the site or its application pool did not reach the stopped state. A running site writes rows that break the plan this run was built from. Stop it by hand and run the cleanup again.");
                return;
            }

            var sessions = await _executor.ReadOtherSessionsAsync(connectionString, cancellationToken);
            if (sessions.Count > 0)
            {
                string connected = string.Join("; ", sessions);
                Report($"something else is connected to {connection.DbCatalog} and keeps writing while the cleanup runs, which breaks it: {connected}");
                bool close = await _dialogs.ConfirmAsync(
                    "The database has other connections",
                    $"{connection.DbCatalog} is open in {connected}. Rows written while the cleanup runs break the plan it was built from. Close these connections and start the cleanup? A site that is still running reconnects on its own, so stop it on every node of the farm first.");
                if (!close)
                {
                    Report("the cleanup did not start: close the other connections, or stop the site and its application pool, then run it again");
                    ConfirmExecute = false;
                    return;
                }

                string closed = await _executor.DisconnectOtherSessionsAsync(connectionString, cancellationToken);
                Report($"other connections closed: {closed}");
                var left = await _executor.ReadOtherSessionsAsync(connectionString, cancellationToken);
                if (left.Count > 0)
                {
                    Report("connections came back: " + string.Join("; ", left));
                    ConfirmExecute = false;
                    await _dialogs.ErrorAsync(
                        "The connections came back",
                        $"{closed}, but the database is open again in {string.Join("; ", left)}. A running site reconnects by itself: stop the site and its application pool on every node of the farm, then run the cleanup again.");
                    return;
                }
            }

            if (!IsContinuation)
            {
                await StoreDecisionsAsync(connectionString, cancellationToken);
            }

            var open = await _executor.ReadProgressAsync(connectionString, 0, cancellationToken);
            bool resume = open.RunInProgress;
            IsRunning = true;
            HasOpenRun = true;
            _lastTracedStep = resume ? _lastTracedStep : 0;
            if (!resume)
            {
                _activeRunId = Guid.Empty;
                _activeRunConnection = null;
                lock (_runLogBuffer)
                {
                    _runLogBuffer.Clear();
                }

                ExecutionLog.Clear();
                if (SaveExecutionLogToFile)
                {
                    try
                    {
                        System.IO.File.WriteAllText(ExecutionLogPath, string.Empty);
                    }
                    catch (Exception ex)
                    {
                        SaveExecutionLogToFile = false;
                        Report("the execution log file could not be started: " + ex.Message);
                    }
                }
            }

            Report(resume
                ? $"an unfinished run is open on {connection.DbCatalog}: continuing it from step {open.StepsFinished:N0} of {open.StepsTotal:N0}"
                : $"running the cleanup on {connection.DbCatalog}: {_plan.Steps.Count:N0} step(s), this takes tens of minutes");

            RunProgress = resume ? RunProgress : 0;
            int epoch = ++_runEpoch;
            var ticker = new Avalonia.Threading.DispatcherTimer(
                TimeSpan.FromSeconds(2),
                Avalonia.Threading.DispatcherPriority.Background,
                async (_, _) => await UpdateRunProgressAsync(connectionString, epoch));
            ticker.Start();
            CleanupRunResult result;
            try
            {
                var profile = _profile with { AfterRun = AfterRun, Broker = CleanupMaintenanceChoices.EffectiveBroker(AfterRun, Broker) };
                result = await _executor.ExecuteAsync(connectionString, _introspection, _plan, profile, false, false, resume, cancellationToken, Report);
            }
            finally
            {
                ticker.Stop();
                _runEpoch++;
                IsRunning = false;
                IsPreparing = false;
                ClearRunState();
            }

            if (result.RunId != Guid.Empty)
            {
                _activeRunId = result.RunId;
                _activeRunConnection = connectionString;
            }

            await FlushRunLogAsync(true);
            if (result.Status != CleanupRunStatus.LogNotSimple)
            {
                HasOpenRun = result.Status is not (CleanupRunStatus.Done or CleanupRunStatus.DryRun or CleanupRunStatus.Failed or CleanupRunStatus.KeepConflict or CleanupRunStatus.KeyBlocksDelete);
            }
            else if (result.RunId != Guid.Empty)
            {
                HasOpenRun = false;
            }
            ConfirmExecute = false;

            if (result.Status is CleanupRunStatus.RunInProgress or CleanupRunStatus.DatabaseBusy or CleanupRunStatus.LogNotSimple or CleanupRunStatus.KeyBlocksDelete)
            {
                string reason = result.Notes.Count > 0
                    ? string.Join("; ", result.Notes)
                    : "another cleanup holds the application lock of this database; wait for it to finish, or stop its process and retry Run cleanup";
                RunReport.Insert(0, $"cleanup did not start ({result.Status}): {reason}");
                Report($"cleanup did not start ({result.Status}): {reason}");
                return;
            }

            long deleted = result.RowsBefore - result.RowsAfter;
            int passed = result.Invariants.Count(invariant => invariant.Passed);
            RunReport.Add($"{result.Status} in {(result.FinishedAt - result.StartedAt).TotalMinutes:N1} min on {result.Database}");
            RunReport.Add(string.Empty);
            RunReport.Add($"rows before   {result.RowsBefore,14:N0}");
            RunReport.Add($"rows deleted  {deleted,14:N0}");
            RunReport.Add($"rows left     {result.RowsAfter,14:N0}");
            RunReport.Add(string.Empty);
            RunReport.Add($"checks        {passed} of {result.Invariants.Count} passed");
            foreach (var invariant in result.Invariants.Where(invariant => !invariant.Passed))
            {
                RunReport.Add($"  FAILED {invariant.Name}: observed {invariant.Observed}");
            }

            var failedSteps = result.Steps.Where(step => step.Status == "failed").ToList();
            RunReport.Add($"steps         {result.Steps.Count(step => step.Status == "done"):N0} done, {result.Steps.Count(step => step.Status == "skipped"):N0} had nothing to do, {failedSteps.Count:N0} failed");
            foreach (var failed in failedSteps)
            {
                RunReport.Add($"  step {failed.StepNumber} {failed.Table} {failed.Action}: {failed.Message}");
            }

            int failedInvariants = result.Invariants.Count(invariant => !invariant.Passed);
            Report(failedInvariants == 0 && result.Invariants.Count > 0
                ? $"cleanup {result.Status}: {result.RowsAffected:N0} row(s) affected, every invariant passed"
                : failedInvariants > 0
                    ? $"cleanup {result.Status}: {result.RowsAffected:N0} row(s) affected, {failedInvariants} invariant(s) FAILED, read the run report"
                    : $"cleanup {result.Status}: no invariants were checked; read the run report");
            ConfirmExecute = false;
        }
        catch (OperationCanceledException)
        {
            Report("the cleanup was stopped by the owner; the rows already deleted stay deleted, and the run stays open so Run cleanup continues it");
        }
        catch (Exception ex)
        {
            Report("the cleanup stopped: " + ex.Message);
            RunReport.Add(ex.ToString());
        }
        finally
        {
            await FlushRunLogAsync(true);
            IsBusy = false;
        }
    }

    private async Task<string> StoreDecisionsAsync(string connectionString, CancellationToken cancellationToken)
    {
        var decisions = CurrentDecisions();
        await _decisions.SaveAsync(connectionString, decisions, cancellationToken);
        _persistedDecisions = decisions;
        _persistFailureReported = false;
        _savedSignature = Signature(decisions);
        RefreshDecisionState();
        string summary = $"{decisions.Tables.Count} table decision(s), {decisions.KeptRecords.Count} record(s) kept, {decisions.ReleasedRecords.Count} released, {decisions.Roots.Count} section(s) chosen as roots";
        Report($"decisions stored in the database at {DateTime.Now:HH:mm:ss}: {summary}");
        return summary;
    }

    private async Task LoadSavedDecisionsAsync(string connectionString, CancellationToken cancellationToken)
    {
        if (_savedOverrides.Count > 0 || _manualKeeps.Count > 0 || _droppedKeeps.Count > 0)
        {
            return;
        }

        var stored = await _decisions.LoadAsync(connectionString, cancellationToken);
        if (GeneralConditionWarning is null)
        {
            WarnAboutGeneralCondition(stored.Options, "This database");
        }

        _applyingStoredState = true;
        try
        {
            foreach (var table in stored.Tables)
            {
                _savedOverrides[table.Table] = table.Action;
                if (table.RowFilter is not null && table.RowFilter.IsSet)
                {
                    _savedFilters[table.Table] = table.RowFilter;
                }
            }

            _manualKeeps.AddRange(stored.KeptRecords);
            LoadRepointTargets(stored.KeptRecords);
            _rememberedOptions = stored.Options;
            foreach (var kept in stored.KeptRecords)
            {
                _keepDataChoice[KeepKey(kept.Table, kept.Id)] = kept.KeepLinkedData;
            }

            foreach (var released in stored.ReleasedRecords)
            {
                _droppedKeeps.Add(released);
            }

            foreach (var root in stored.Roots)
            {
                _keptBySection.Remove(root);
            }

            _storedRoots = stored.Roots.ToList();
            _savedSignature = Signature(stored);
            _persistedDecisions = stored;
            if (stored.Tables.Count + stored.KeptRecords.Count + stored.ReleasedRecords.Count + stored.Roots.Count > 0)
            {
                int conditions = stored.Tables.Count(table => table.RowFilter is not null && table.RowFilter.IsSet);
                Report($"decisions read from the database: {stored.Tables.Count} table(s), {conditions} of them with a row condition, {stored.KeptRecords.Count} record(s) kept, {stored.ReleasedRecords.Count} released, {stored.Roots.Count} root(s)");
            }
        }
        finally
        {
            _applyingStoredState = false;
        }
    }

    private static DateTimeOffset AsDay(DateTime value)
    {
        return new DateTimeOffset(DateTime.SpecifyKind(value.Date, DateTimeKind.Unspecified), TimeSpan.Zero);
    }

    private static string? DescribeUnsupportedDatabase(string dbType, string connectionString)
    {
        string? known = CleanupDatabaseSupport.Describe(dbType, connectionString);
        if (known is not null)
        {
            return known;
        }

        try
        {
            _ = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(
                CreatioHelper.Infrastructure.Services.Database.MsSqlConnectionStrings.Normalize(connectionString));
        }
        catch (Exception ex)
        {
            return "the db connection string of this site is not one MS SQL accepts, so the cleanup leaves it alone: " + ex.Message;
        }

        return null;
    }

    private static bool TryReadDecision(string? decision, out CleanupOverrideAction action)
    {
        action = CleanupOverrideAction.Keep;
        if (string.Equals(decision, "keep", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(decision, "clean", StringComparison.OrdinalIgnoreCase))
        {
            action = CleanupOverrideAction.Clean;
            return true;
        }

        if (string.Equals(decision, "empty", StringComparison.OrdinalIgnoreCase))
        {
            action = CleanupOverrideAction.Empty;
            return true;
        }

        return false;
    }

    private static string WriteDecision(CleanupOverrideAction action)
    {
        return action switch
        {
            CleanupOverrideAction.Keep => "keep",
            CleanupOverrideAction.Clean => "clean",
            CleanupOverrideAction.Empty => "empty",
            _ => "auto"
        };
    }

    private Dictionary<string, CleanupTableOverride> CollectOverrides()
    {
        var overrides = new Dictionary<string, CleanupTableOverride>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in _savedOverrides)
        {
            overrides[pair.Key] = new CleanupTableOverride(pair.Key, null, pair.Value, FilterOf(pair.Key));
        }

        foreach (var row in TableRows)
        {
            if (!TryReadDecision(row.Decision, out var action))
            {
                _savedOverrides.Remove(row.Table);
                overrides.Remove(row.Table);
                continue;
            }

            _savedOverrides[row.Table] = action;
            overrides[row.Table] = new CleanupTableOverride(row.Table, null, action, FilterOf(row.Table));
        }

        foreach (var row in SectionRows.Where(entry => entry.Keep))
        {
            _keptBySection.Add(row.Table);
        }

        foreach (var table in _keptBySection)
        {
            overrides[table] = new CleanupTableOverride(table, null, CleanupOverrideAction.Keep, FilterOf(table));
        }

        foreach (var pair in _savedFilters)
        {
            if (!overrides.ContainsKey(pair.Key))
            {
                overrides[pair.Key] = new CleanupTableOverride(pair.Key, null, CleanupOverrideAction.Auto, pair.Value);
            }
        }

        return overrides;
    }

    private bool PlanAgreesWithDecisions(CleanupProfile profile, CleanupPlan plan)
    {
        var differing = new List<string>();
        var tables = new HashSet<string>(_savedFilters.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in profile.Overrides)
        {
            if (pair.Value.RowFilter is not null && pair.Value.RowFilter.IsSet)
            {
                tables.Add(pair.Key);
            }
        }

        foreach (var table in tables)
        {
            profile.Overrides.TryGetValue(table, out var planned);
            if (!SameFilter(FilterOf(table), planned?.RowFilter))
            {
                differing.Add(table);
            }
        }

        bool holdsTheGeneralCondition = plan.Steps.Any(step => step.RowFilter is not null && !(profile.Overrides.TryGetValue(step.Table, out var own) && own.RowFilter is { IsSet: true }));
        string? elsewhere = WhatElseDiffers(profile);
        if (differing.Count == 0 && !holdsTheGeneralCondition && elsewhere is null)
        {
            return true;
        }

        if (differing.Count == 0 && !holdsTheGeneralCondition)
        {
            Report("the plan kept in the database was built with other decisions: " + elsewhere + ". Build the plan again before running the cleanup");
            return false;
        }

        if (holdsTheGeneralCondition)
        {
            Report("the plan kept in the database was built with a condition for every table, and this version has no such condition: set it on the tables that need it, then build the plan again before running the cleanup");
            return false;
        }

        string what = "the condition of " + string.Join(", ", differing.Take(5));
        if (differing.Count > 5)
        {
            what += " and " + (differing.Count - 5).ToString(CultureInfo.InvariantCulture) + " more";
        }

        Report("the plan kept in the database was built without " + what + ": build the plan again before running the cleanup");
        return false;
    }

    private string? WhatElseDiffers(CleanupProfile profile)
    {
        var wanted = CurrentDecisions();
        var plannedActions = profile.Overrides.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Action,
            StringComparer.OrdinalIgnoreCase);
        var wantedActions = wanted.Tables.ToDictionary(
            table => table.Table,
            table => table.Action,
            StringComparer.OrdinalIgnoreCase);
        var tables = new SortedSet<string>(plannedActions.Keys, StringComparer.OrdinalIgnoreCase);
        tables.UnionWith(wantedActions.Keys);
        var differing = tables
            .Where(table => ActionOf(plannedActions, table) != ActionOf(wantedActions, table))
            .ToList();
        if (differing.Count > 0)
        {
            return "the decision of " + string.Join(", ", differing.Take(5))
                + (differing.Count > 5 ? $" and {differing.Count - 5:N0} more" : string.Empty);
        }

        if (!SameNames(profile.Roots, wanted.Roots))
        {
            return "the sections whose data goes";
        }

        if (!SameNames(profile.DeclaredLogTables ?? new List<string>(), wanted.LogTables ?? new List<string>()))
        {
            return "the journals declared by hand";
        }

        var plannedKeeps = new SortedSet<string>(
            profile.KeepIds.SelectMany(pair => pair.Value.Select(id => pair.Key + "|" + id)),
            StringComparer.OrdinalIgnoreCase);
        var wantedKeeps = new SortedSet<string>(
            wanted.KeptRecords.Select(entry => entry.Table + "|" + entry.Id),
            StringComparer.OrdinalIgnoreCase);
        if (!plannedKeeps.SetEquals(wantedKeeps))
        {
            return "the records kept";
        }

        var plannedWithoutData = new SortedSet<string>(
            profile.KeepRecordDropDataIds.SelectMany(pair => pair.Value.Select(id => pair.Key + "|" + id)),
            StringComparer.OrdinalIgnoreCase);
        var wantedWithoutData = new SortedSet<string>(
            wanted.KeptRecords.Where(entry => !entry.KeepLinkedData).Select(entry => entry.Table + "|" + entry.Id),
            StringComparer.OrdinalIgnoreCase);
        if (!plannedWithoutData.SetEquals(wantedWithoutData))
        {
            return "what happens to the data of the records kept";
        }

        var plannedTargets = new SortedSet<string>(
            (profile.RepointTargets ?? new Dictionary<string, string>()).Select(pair => pair.Key + "|" + pair.Value),
            StringComparer.OrdinalIgnoreCase);
        var wantedTargets = new SortedSet<string>(
            wanted.KeptRecords.Where(entry => entry.RepointTarget).Select(entry => entry.Table + "|" + entry.Id),
            StringComparer.OrdinalIgnoreCase);
        if (!plannedTargets.SetEquals(wantedTargets))
        {
            return "the records the references are moved to";
        }

        if (profile.EmptyLogTables != EmptyLogTables
            || profile.EmptyStateTables != EmptyProcessState
            || profile.CollectOrphans != CollectOrphans)
        {
            return "the switches of what the plan empties";
        }

        return null;
    }

    private static CleanupOverrideAction ActionOf(Dictionary<string, CleanupOverrideAction> actions, string table)
    {
        return actions.TryGetValue(table, out var action) ? action : CleanupOverrideAction.Auto;
    }

    private static bool SameNames(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        var first = new SortedSet<string>(left, StringComparer.OrdinalIgnoreCase);
        var second = new SortedSet<string>(right, StringComparer.OrdinalIgnoreCase);
        return first.SetEquals(second);
    }

    private static bool SameFilter(CleanupRowFilter? left, CleanupRowFilter? right)
    {
        var first = left is null || !left.IsSet ? null : left;
        var second = right is null || !right.IsSet ? null : right;
        if (first is null || second is null)
        {
            return first is null && second is null;
        }

        return first.DateOperator == second.DateOperator
            && first.Date == second.Date
            && first.MaxRows == second.MaxRows
            && first.KeepNewest == second.KeepNewest
            && first.DropData == second.DropData;
    }

    private CleanupRowFilter? FilterOf(string table)
    {
        return _savedFilters.TryGetValue(table, out var found) ? found : null;
    }

    private CleanupProfile BuildProfile(IReadOnlyList<CleanupKeepEntry> keepEntries, IReadOnlyList<string> roots, Dictionary<string, CleanupTableOverride> overrides)
    {
        var keepIds = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var dropData = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in keepEntries.GroupBy(e => e.Table, StringComparer.OrdinalIgnoreCase))
        {
            keepIds[group.Key] = group.Select(e => e.Id.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var withoutData = group.Where(e => !e.KeepLinkedData).Select(e => e.Id.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (withoutData.Count > 0)
            {
                dropData[group.Key] = withoutData;
            }
        }

        return new CleanupProfile(
            "clean-configuration",
            roots,
            keepIds,
            dropData,
            overrides,
            EmptyLogTables,
            EmptyProcessState,
            CollectOrphans,
            1_048_576,
            keepEntries
                .Where(entry => entry.RepointTarget)
                .GroupBy(entry => entry.Table, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Id.ToString(), StringComparer.OrdinalIgnoreCase),
            _declaredLogs.ToList(),
            _appliedProfileId == Guid.Empty ? null : _appliedProfileId,
            AfterRun,
            CleanupMaintenanceChoices.EffectiveBroker(AfterRun, Broker));
    }
}

public sealed partial class CleanupKeepRow : ObservableObject
{
    [ObservableProperty]
    private bool _canRemove;

    [ObservableProperty]
    private bool _isRepointTarget;

    [ObservableProperty]
    private string _decision = CleanupKeepText.WithData;

    private string _lastDecision = CleanupKeepText.WithData;

    partial void OnDecisionChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            Decision = _lastDecision;
            return;
        }

        _lastDecision = value;
    }

    public CleanupKeepRow(string table, Guid id, string name, string reason, bool mandatory = false)
    {
        Table = table;
        Id = id;
        Name = name;
        Reason = reason;
        Mandatory = mandatory;
        CanRemove = !mandatory;
    }

    public bool Mandatory { get; }

    public string Table { get; }

    public Guid Id { get; }

    public string Name { get; }

    public string Reason { get; }
}

public sealed partial class CleanupLogTableRow : ObservableObject
{
    [ObservableProperty]
    private bool _keep;

    public CleanupLogTableRow(string table, long rows, double sizeMb, string rule, bool addedByOwner)
    {
        Table = table;
        Rows = rows;
        SizeMb = sizeMb;
        Rule = rule;
        AddedByOwner = addedByOwner;
    }

    public string Table { get; }

    public long Rows { get; }

    public double SizeMb { get; }

    public string Rule { get; }

    public bool AddedByOwner { get; }
}

public sealed partial class CleanupTableRow : ObservableObject
{
    [ObservableProperty]
    private string _decision = "auto";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSetDateCondition))]
    [NotifyPropertyChangedFor(nameof(CanSetLinkedData))]
    private string _filterOperator = CleanupRowFilterText.None;

    private string _lastFilterOperator = CleanupRowFilterText.None;

    partial void OnFilterOperatorChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            FilterOperator = _lastFilterOperator;
            return;
        }

        _lastFilterOperator = value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSetLinkedData))]
    private DateTimeOffset? _filterDate;

    [ObservableProperty]
    private string _filterDateText = string.Empty;

    private bool _syncingDate;

    public string FilterDateCaption => FilterDate is null
        ? "pick a date"
        : FilterDate.Value.ToString("d", CultureInfo.CurrentCulture);

    public DateTime? FilterDateValue
    {
        get => FilterDate?.DateTime;
        set => FilterDate = value is null
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(value.Value.Date, DateTimeKind.Unspecified), TimeSpan.Zero);
    }

    partial void OnFilterDateChanged(DateTimeOffset? value)
    {
        OnPropertyChanged(nameof(FilterDateCaption));
        OnPropertyChanged(nameof(FilterDateValue));
        if (_syncingDate)
        {
            return;
        }

        _syncingDate = true;
        FilterDateText = value is null ? string.Empty : value.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        _syncingDate = false;
    }

    partial void OnFilterDateTextChanged(string value)
    {
        if (_syncingDate)
        {
            return;
        }

        _syncingDate = true;
        if (DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            FilterDate = new DateTimeOffset(DateTime.SpecifyKind(parsed.Date, DateTimeKind.Unspecified), TimeSpan.Zero);
        }
        else if (string.IsNullOrWhiteSpace(value))
        {
            FilterDate = null;
        }

        _syncingDate = false;
    }

    [ObservableProperty]
    private string _filterMaxRows = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSetLinkedData))]
    private string _filterKeepNewest = string.Empty;

    [ObservableProperty]
    private string _filterLinkedData = CleanupKeepText.WithData;

    private string _lastFilterLinkedData = CleanupKeepText.WithData;

    partial void OnFilterLinkedDataChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            FilterLinkedData = _lastFilterLinkedData;
            return;
        }

        _lastFilterLinkedData = value;
    }

    private string _lastDecision = "auto";

    partial void OnDecisionChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            Decision = _lastDecision;
            return;
        }

        _lastDecision = value;
    }

    public CleanupTableRow(string table, long rows, double sizeMb, string tableClass, string rule, string plannedAction)
    {
        Table = table;
        Rows = rows;
        SizeMb = sizeMb;
        TableClass = tableClass;
        Rule = rule;
        Planned = !string.Equals(plannedAction, NotTouched, StringComparison.OrdinalIgnoreCase);
        PlannedAction = Planned ? plannedAction : string.Empty;
    }

    public const string NotTouched = "not touched";

    public bool Planned { get; }

    public string Table { get; }

    public long Rows { get; }

    public double SizeMb { get; }

    public string TableClass { get; }

    public string Rule { get; }

    public string PlannedAction { get; }

    public bool IsSystemTable => Table.StartsWith("Sys", StringComparison.OrdinalIgnoreCase);

    public bool NeedsDecision => !Planned
        && (TableClass == "Unknown" || (IsSystemTable && Rows > 0 && TableClass is not ("Config" or "Platform")));

    public bool HasCreatedOnColumn { get; init; }

    public bool EmptiedWhole { get; init; }

    public bool RowsDeleted { get; init; }

    public bool CanSetDateCondition => HasCreatedOnColumn
        && !string.Equals(FilterOperator, CleanupRowFilterText.None, StringComparison.Ordinal);

    public bool CanSetRowLimit => RowsDeleted;

    public bool CanSetLinkedData => CleanupRowFilterText.Build(FilterOperator, FilterDate, null, FilterKeepNewest) is { HoldsRowsBack: true };

    public string DateConditionHint => !HasCreatedOnColumn
        ? "This table has no CreatedOn column, so a date condition cannot reach it"
        : RowsDeleted
            ? "Rows the condition selects are deleted; the rest are held back and keep their place even when the record they belong to goes, as do rows with no CreatedOn value"
            : "The plan deletes no row of this table. Rows the condition does not select, and rows with no CreatedOn value, act like records kept by hand: with \"keep with its data\" everything below them stays";

    public string RowLimitHint => !RowsDeleted
        ? "The plan deletes no row of this table, so a limit has nothing to act on"
        : !EmptiedWhole
        ? "Delete at most this many rows of this table, oldest first, among the rows whose record stays without its data (keep, drop its data). Rows that belong to a deleted record always go with it and are not counted"
        : HasCreatedOnColumn
            ? "Delete at most this many rows of this table, oldest first. Rows that belong to a deleted record always go with it and are not counted"
            : "Delete at most this many rows of this table. This table has no CreatedOn column, so which rows go is decided by Id, not by age. Rows that belong to a deleted record always go with it and are not counted";
}

public sealed partial class CleanupSectionRow : ObservableObject
{
    [ObservableProperty]
    private bool _deleteData;

    [ObservableProperty]
    private bool _keep;

    [ObservableProperty]
    private bool _planned;

    public CleanupSectionRow(string table, long rows, string captions, string marks, string reach, bool reachedByPlan)
    {
        Table = table;
        Rows = rows;
        Captions = captions;
        Marks = marks;
        Reach = reach;
        ReachedByPlan = reachedByPlan;
    }

    public bool ReachedByPlan { get; }

    public string Table { get; }

    public long Rows { get; }

    public string Captions { get; }

    public string Marks { get; }

    public string Reach { get; }
}
