using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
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

    [ObservableProperty]
    private string _databaseName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    [NotifyPropertyChangedFor(nameof(CanBuildPlan))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyPropertyChangedFor(nameof(CanResetRun))]
    [NotifyPropertyChangedFor(nameof(CanContinueCleanup))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _showOnlyUndecided = true;

    [ObservableProperty]
    private int _emptiedTables;

    [ObservableProperty]
    private int _thinnedTables;

    [ObservableProperty]
    private int _untouchedTables;

    [ObservableProperty]
    private int _untouchedSystemTables;

    [ObservableProperty]
    private bool _showOnlySectionsWithRows = true;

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
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResetRun))]
    [NotifyPropertyChangedFor(nameof(CanContinueCleanup))]
    private bool _hasOpenRun;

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
    private bool _isSaving;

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
    private bool _isPreparing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressValue))]
    private double _buildProgress;


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressValue))]
    private double _runProgress;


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
    private bool _planWasBuilt;

    [ObservableProperty]
    private bool _emptyLogTables;

    [ObservableProperty]
    private bool _emptyProcessState;

    partial void OnEmptyLogTablesChanged(bool value)
    {
        MarkDecisionsChanged();
        Report(value
            ? "journals are emptied whole by the plan"
            : "journals are left alone: no step empties them, they can still lose rows linked to deleted records");
    }

    partial void OnEmptyProcessStateChanged(bool value)
    {
        MarkDecisionsChanged();
        Report(value
            ? "the state of process instances is emptied whole by the plan"
            : "the state of process instances is left alone: no step empties it, unfinished processes stay as they are");
    }

    [ObservableProperty]
    private bool _collectOrphans;

    partial void OnCollectOrphansChanged(bool value)
    {
        MarkDecisionsChanged();
        Report(value
            ? "orphan rows are collected: rows whose parent no longer exists are deleted, their dangling references cleared and their author moved to the chosen target"
            : "orphan rows are left alone: references that were already broken before this cleanup stay as they are");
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

    public bool ShowProgressBar => IsBuilding || IsRunning || HasLiveRunElsewhere;

    public double ProgressValue => IsBuilding ? BuildProgress : RunProgress;

    public IReadOnlyList<string> KeepChoices { get; } = new[] { "keep with its data", "keep, drop its data" };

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

    public bool CanBuildPlan => !IsBusy && !HasLiveRunElsewhere;

    public bool CanResetRun => HasOpenRun && !IsRunning && !IsBusy && !HasLiveRunElsewhere;

    public bool CanContinueCleanup => HasStoredPlan && !IsRunning && !IsBusy && !IsContinuation && !HasLiveRunElsewhere;

    public bool CanRunCleanup => ConfirmExecute && !IsBusy && !HasUnsavedDecisions && PlanMatchesDecisions && PlanHasSteps && !HasLiveRunElsewhere;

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
            .Where(r => Matches(TableFilter, r.Table, r.TableClass, r.Rule, r.PlannedAction))
            .ToList();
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
        var wanted = (ShowOnlySectionsWithRows && string.IsNullOrWhiteSpace(SectionFilter)
                ? SectionRows.Where(r => r.Rows > 0)
                : SectionRows)
            .Where(r => Matches(SectionFilter, r.Table, r.Captions, r.Marks, r.Reach))
            .ToList();
        if (_visibleSections.SequenceEqual(wanted))
        {
            return;
        }

        _visibleSections.Clear();
        foreach (var row in wanted)
        {
            _visibleSections.Add(row);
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
        var wanted = KeepRows.Where(r => Matches(KeepFilter, r.Table, r.Name, r.Reason)).ToList();
        if (_visibleKeeps.SequenceEqual(wanted))
        {
            return;
        }

        _visibleKeeps.Clear();
        foreach (var row in wanted)
        {
            _visibleKeeps.Add(row);
        }
    }

    private void OnTableRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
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
        return row.Reason.Contains("system setting", StringComparison.OrdinalIgnoreCase)
            || row.Reason.Contains("configuration table", StringComparison.OrdinalIgnoreCase);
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
            _keepDataChoice[KeepKey(row.Table, row.Id)] = row.Decision != "keep, drop its data";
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
    private string? _selectedSettingsProfile;

    private string ProfileScope()
    {
        return _resolveSitePath() ?? string.Empty;
    }

    public async Task RefreshSettingsProfilesAsync()
    {
        IReadOnlyList<string> names;
        try
        {
            names = await _settingsProfiles.ListAsync(ProfileScope(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            Report("the saved profiles could not be listed: " + ex.Message);
            return;
        }

        string? chosen = SelectedSettingsProfile;
        SettingsProfiles.Clear();
        foreach (var name in names)
        {
            SettingsProfiles.Add(name);
        }

        SelectedSettingsProfile = chosen is not null && SettingsProfiles.Contains(chosen) ? chosen : null;
    }

    [RelayCommand]
    private async Task SaveSettingsProfileAsync()
    {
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

        ApplySettingsProfile(profile);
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
            await _settingsProfiles.SaveAsync(ProfileScope(), profile with { Name = name }, CancellationToken.None);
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
                .Where(row => !string.Equals(row.Decision, "auto", StringComparison.OrdinalIgnoreCase))
                .Select(row => new CleanupSettingsTableDecision(row.Table, row.Decision))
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

        var decisions = profile.TableDecisions.ToDictionary(entry => entry.Table, entry => entry.Decision, StringComparer.OrdinalIgnoreCase);
        _savedOverrides.Clear();
        foreach (var row in TableRows)
        {
            row.Decision = decisions.TryGetValue(row.Table, out var decided) ? decided : "auto";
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
        PlanMatchesDecisions = false;
        RefreshDecisionState();
    }

    private void RefreshDecisionState()
    {
        HasUnsavedDecisions = _plan is not null && Signature(CurrentDecisions()) != _savedSignature;
    }

    private CleanupDecisions CurrentDecisions()
    {
        var entries = KeepRows
            .Select(r => new CleanupKeepEntry(r.Table, r.Id, r.Name, r.Reason, r.Decision != "keep, drop its data", r.Mandatory, r.IsRepointTarget))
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
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["EmptyLogTables"] = EmptyLogTables ? "1" : "0",
            ["EmptyProcessState"] = EmptyProcessState ? "1" : "0",
            ["CollectOrphans"] = CollectOrphans ? "1" : "0"
        };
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

        if (options.TryGetValue("CollectOrphans", out var orphans))
        {
            CollectOrphans = orphans == "1";
        }
    }

    private static string Signature(CleanupDecisions decisions)
    {
        var parts = new List<string>();
        foreach (var table in decisions.Tables)
        {
            parts.Add("t:" + table.Table.ToLowerInvariant() + "=" + table.Action);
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
            foreach (var option in decisions.Options)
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

    partial void OnShowOnlySectionsWithRowsChanged(bool value)
    {
        RefreshVisibleSections();
    }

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
        if (HasUnsavedDecisions)
        {
            string? pending = TryGetConnectionString();
            if (pending is not null)
            {
                IsSaving = true;
                try
                {
                    await StoreDecisionsAsync(pending, cancellationToken);
                }
                catch (Exception ex)
                {
                    Report("the decisions could not be stored before the build: " + ex.Message);
                }
                finally
                {
                    IsSaving = false;
                }
            }
        }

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
        if (chosenRoots.Count == 0)
        {
            Report("no section is chosen as a root: tick Delete data on the sections whose data must go. The plan still empties logs and process state, nothing else is deleted");
        }

        foreach (var row in KeepRows)
        {
            bool keepsData = row.Decision != "keep, drop its data";
            _keepDataChoice[KeepKey(row.Table, row.Id)] = keepsData;
            int index = _manualKeeps.FindIndex(entry => entry.Id == row.Id && string.Equals(entry.Table, row.Table, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                _manualKeeps[index] = _manualKeeps[index] with { KeepLinkedData = keepsData };
            }
        }

        CollectOverrides();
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
            await LoadSavedDecisionsAsync(connectionString, cancellationToken);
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
            var keepEntries = resolved
                .Select(known => decided.TryGetValue(known.Table + "|" + known.Id, out var mine)
                    ? known with { KeepLinkedData = mine.KeepLinkedData }
                    : known)
                .Concat(_manualKeeps.Where(manual => !resolved.Any(known =>
                    known.Id == manual.Id && string.Equals(known.Table, manual.Table, StringComparison.OrdinalIgnoreCase))))
                .Where(entry => !_droppedKeeps.Contains(entry.Table + "|" + entry.Id))
                .Select(entry => _keepDataChoice.TryGetValue(KeepKey(entry.Table, entry.Id), out bool keepsData)
                    ? entry with { KeepLinkedData = keepsData }
                    : entry)
                .Select(entry => entry with
                {
                    RepointTarget = _repointTargets.TryGetValue(entry.Table, out var marked) && marked == entry.Id
                })
                .ToList();

            var classes = _classes;
            if (_storedRun is not null)
            {
                _plan = _storedRun.Plan;
                _profile = _storedRun.Profile;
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

            BuildProgress = 97;

            foreach (var entry in keepEntries.GroupBy(e => e.Table + "|" + e.Id).Select(g => g.First()))
            {
                AddKeepRow(new CleanupKeepRow(entry.Table, entry.Id, entry.Name, entry.Reason, entry.Mandatory)
                {
                    Decision = entry.KeepLinkedData ? "keep with its data" : "keep, drop its data",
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
            foreach (var table in _introspection.Tables.Where(t => t.Rows > 0).OrderByDescending(t => t.Rows))
            {
                var cls = classByTable.TryGetValue(table.Name, out var found) ? found : null;
                string plannedAction = planned.TryGetValue(table.Name, out var what) ? what : CleanupTableRow.NotTouched;
                var tableRow = new CleanupTableRow(
                    table.Name,
                    table.Rows,
                    Math.Round(table.SizeMb, 1),
                    cls?.Class.ToString() ?? "Unknown",
                    cls?.Rule ?? string.Empty,
                    plannedAction)
                {
                    Decision = _savedOverrides.TryGetValue(table.Name, out var saved) ? WriteDecision(saved) : "auto"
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
            PlanMatchesDecisions = true;
            RefreshDecisionState();
            if (HasUnsavedDecisions && !showingStoredPlan)
            {
                IsSaving = true;
                try
                {
                    await StoreDecisionsAsync(connectionString, cancellationToken);
                }
                catch (Exception ex)
                {
                    Report("the plan was built but its decisions could not be stored: " + ex.Message);
                }
                finally
                {
                    IsSaving = false;
                }
            }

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
            IsBusy = false;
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
                    StopLiveRunWatch();
                    ClearRunState();
                    Report("the cleanup that was running on this database elsewhere has finished");
                }
                return;
            }

            IsPreparing = progress.Phase.Length > 0;
            RunProgress = Math.Min(100, progress.StepsFinished * 100.0 / progress.StepsTotal);
            RunStateText = Describe(progress, IsRunning ? "running" : "stopped");
            ApplyRunState(progress, IsRunning ? "running" : "stopped", string.Empty);
            AppendExecutionLog(progress);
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
        RunStateText = string.Empty;
        RunStateLabel = string.Empty;
        RunStepsText = string.Empty;
        RunOperationsText = string.Empty;
        RunElapsedText = string.Empty;
        RunCurrentText = string.Empty;
        RunNoteText = string.Empty;
    }

    private static string DescribeBorrowed(CleanupRunProgress progress)
    {
        if (progress.BorrowedIndexes == 0)
        {
            return string.Empty;
        }

        return $"; {progress.BorrowedIndexes:N0} index(es) are still borrowed from the schema, so the site must stay stopped until this run finishes or is closed";
    }

    private void AppendExecutionLog(CleanupRunProgress progress)
    {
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
            ShowStoredOutcome(carried);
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

        await BuildPlanAsync(cancellationToken);
        _storedRun = null;
        if (_plan is not null)
        {
            _savedSignature = Signature(CurrentDecisions());
            RefreshDecisionState();
        }
        Report("tick the confirmation and press Run cleanup to use this plan");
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
        RunReport.Add($"rows marked   {outcome.RowsMaterialized,14:N0}");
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
        string? connectionString = TryGetConnectionString();
        if (connectionString is null)
        {
            return;
        }

        if (!await _dialogs.ConfirmAsync(
            "Release the open run",
            "Mark the run that the database still holds as cancelled, so a new run can start from the beginning? The rows already deleted stay deleted, and the next run rebuilds its working sets."))
        {
            return;
        }

        IsBusy = true;
        try
        {
            string outcome = await _executor.CancelOpenRunAsync(connectionString, CancellationToken.None);
            Report(outcome);
            HasOpenRun = false;
            IsPreparing = false;
            RunProgress = 0;
            ClearRunState();
            _lastTracedStep = 0;
        }
        catch (Exception ex)
        {
            Report("the open run could not be cancelled: " + ex.Message);
            await _dialogs.ErrorAsync("The open run could not be cancelled", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ShowStoredPlanAsync()
    {
        if (IsBusy || IsRunning || IsPreparing)
        {
            return;
        }

        string? connectionString = TryGetConnectionString(quiet: true);
        if (connectionString is null)
        {
            return;
        }

        try
        {
            var stored = await _executor.ReadLastPlanAsync(connectionString, CancellationToken.None);
            HasStoredPlan = stored is not null;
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
            Report("the stored plan could not be read: " + ex.Message);
        }
    }

    public async Task ShowOpenRunAsync()
    {
        if (IsBusy || IsRunning || IsPreparing)
        {
            return;
        }

        string? connectionString = TryGetConnectionString(quiet: true);
        if (connectionString is null)
        {
            return;
        }

        try
        {
            var progress = await _executor.ReadProgressAsync(connectionString, _lastTracedStep, CancellationToken.None);
            if (IsBusy || IsRunning || IsPreparing)
            {
                return;
            }

            if (!progress.RunInProgress || progress.StepsTotal == 0)
            {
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
            HasLiveRunElsewhere = progress.RunIsAlive;
            if (progress.RunIsAlive)
            {
                StartLiveRunWatch();
            }
            else
            {
                StopLiveRunWatch();
            }
            RunProgress = Math.Min(100, progress.StepsFinished * 100.0 / progress.StepsTotal);
            RunStateText = progress.RunIsAlive
                ? Describe(progress, "a cleanup of this database is running elsewhere") + "; wait for it to finish"
                : Describe(progress, "an unfinished run waits here") + "; Run cleanup continues it";
            ApplyRunState(
                progress,
                progress.RunIsAlive ? "running elsewhere" : "unfinished run",
                progress.RunIsAlive ? "wait for it to finish" : "Run cleanup continues it");
            Report(RunStateText);
        }
        catch (Exception ex)
        {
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

    public async Task ShowStoredDecisionsAsync()
    {
        string? connectionString = TryGetConnectionString(quiet: true);
        if (connectionString is null)
        {
            return;
        }

        try
        {
            var stored = await _decisions.LoadAsync(connectionString, CancellationToken.None);
            if (stored.Tables.Count + stored.KeptRecords.Count + stored.ReleasedRecords.Count + stored.Roots.Count == 0)
            {
                return;
            }

            _savedOverrides.Clear();
            foreach (var table in stored.Tables)
            {
                _savedOverrides[table.Table] = table.Action;
            }

            _manualKeeps.Clear();
            _manualKeeps.AddRange(stored.KeptRecords);
            LoadRepointTargets(stored.KeptRecords);
            ApplyStoredOptions(stored.Options);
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

            ClearKeepRows();
            foreach (var entry in stored.KeptRecords)
            {
                AddKeepRow(new CleanupKeepRow(entry.Table, entry.Id, entry.Name, entry.Reason, entry.Mandatory)
                {
                    Decision = entry.KeepLinkedData ? "keep with its data" : "keep, drop its data"
                });
            }

            TableRows.Clear();
            foreach (var table in stored.Tables.OrderBy(t => t.Table, StringComparer.OrdinalIgnoreCase))
            {
                var row = new CleanupTableRow(table.Table, 0, 0, "stored decision", string.Empty, "build the plan to see what it does")
                {
                    Decision = WriteDecision(table.Action)
                };
                row.PropertyChanged += OnTableRowChanged;
                TableRows.Add(row);
            }

            ClearSectionRows();
            foreach (var root in stored.Roots.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
            {
                AddSectionRow(new CleanupSectionRow(root, 0, string.Empty, string.Empty, "chosen as a root earlier", true)
                {
                    DeleteData = true,
                    Planned = true
                });
            }

            _rootsChosenByOwner = stored.Roots.Count > 0;
            RefreshDecisionState();
            RefreshVisibleTables();
            RefreshVisibleSections();
            RefreshVisibleKeeps();
            Report($"decisions read from the database: {stored.Tables.Count} table(s), {stored.KeptRecords.Count} record(s) kept, {stored.ReleasedRecords.Count} released, {stored.Roots.Count} root(s)");
        }
        catch (Exception ex)
        {
            Report("the stored decisions could not be read: " + ex.Message);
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
            .Select(row => new CleanupKeepEntry(row.Table, row.Id, row.Name, row.Reason, row.Decision != "keep, drop its data"))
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

        return connectionString;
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
                Decision = entry.KeepLinkedData ? "keep with its data" : "keep, drop its data"
            });
            added++;
        }

        RefreshVisibleKeeps();
        MarkDecisionsChanged();
        Report(added == 0
            ? "nothing added: those records are already on the keep list"
            : $"{added} record(s) added to the keep list; build the plan again to hold them back");
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task RunCleanupAsync(CancellationToken cancellationToken)
    {
        if (IsBusy)
        {
            Report("the cleanup cannot start: another operation is running");
            await _dialogs.ErrorAsync("The cleanup cannot start", "Another operation of this window is still running. Wait for it to finish and press the button again.");
            return;
        }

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

        IsBusy = true;
        RunReport.Clear();
        try
        {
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
                result = await _executor.ExecuteAsync(connectionString, _introspection, _plan, _profile, false, false, resume, cancellationToken);
            }
            finally
            {
                ticker.Stop();
                _runEpoch++;
                IsRunning = false;
                IsPreparing = false;
                ClearRunState();
            }

            HasOpenRun = result.Status is not ("done" or "dry-run" or "failed");
            ConfirmExecute = false;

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
            Report(failedInvariants == 0
                ? $"cleanup {result.Status}: {result.RowsAffected:N0} row(s) affected, every invariant passed"
                : $"cleanup {result.Status}: {result.RowsAffected:N0} row(s) affected, {failedInvariants} invariant(s) FAILED, read the run report");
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
            IsBusy = false;
        }
    }

    private async Task<string> StoreDecisionsAsync(string connectionString, CancellationToken cancellationToken)
    {
        var decisions = CurrentDecisions();
        await _decisions.SaveAsync(connectionString, decisions, cancellationToken);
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
        foreach (var table in stored.Tables)
        {
            _savedOverrides[table.Table] = table.Action;
        }

        _manualKeeps.AddRange(stored.KeptRecords);
        LoadRepointTargets(stored.KeptRecords);
        ApplyStoredOptions(stored.Options);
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
        if (stored.Tables.Count + stored.KeptRecords.Count + stored.ReleasedRecords.Count + stored.Roots.Count > 0)
        {
            Report($"decisions read from the database: {stored.Tables.Count} table(s), {stored.KeptRecords.Count} record(s) kept, {stored.ReleasedRecords.Count} released, {stored.Roots.Count} root(s)");
        }
    }

    private static string? DescribeUnsupportedDatabase(string dbType, string connectionString)
    {
        return CleanupDatabaseSupport.Describe(dbType, connectionString);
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
            overrides[pair.Key] = new CleanupTableOverride(pair.Key, null, pair.Value);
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
            overrides[row.Table] = new CleanupTableOverride(row.Table, null, action);
        }

        foreach (var row in SectionRows.Where(entry => entry.Keep))
        {
            _keptBySection.Add(row.Table);
        }

        foreach (var table in _keptBySection)
        {
            overrides[table] = new CleanupTableOverride(table, null, CleanupOverrideAction.Keep);
        }

        return overrides;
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
            100_000,
            0.01,
            1_048_576,
            keepEntries
                .Where(entry => entry.RepointTarget)
                .GroupBy(entry => entry.Table, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Id.ToString(), StringComparer.OrdinalIgnoreCase),
            _declaredLogs.ToList());
    }
}

public sealed partial class CleanupKeepRow : ObservableObject
{
    [ObservableProperty]
    private bool _canRemove;

    [ObservableProperty]
    private bool _isRepointTarget;

    [ObservableProperty]
    private string _decision = "keep with its data";

    private string _lastDecision = "keep with its data";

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
