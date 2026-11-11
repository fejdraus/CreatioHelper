using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Domain.Enums;
using CreatioHelper.Shared.Interfaces;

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
    private readonly IConnectionStringsEditor _connectionStrings;
    private readonly IOutputWriter _output;
    private readonly Func<string?> _resolveSitePath;

    private SchemaIntrospectionResult? _introspection;
    private IReadOnlyList<CleanupTableClassification> _classes = Array.Empty<CleanupTableClassification>();
    private CleanupPlan? _plan;
    private CleanupProfile? _profile;
    private string _savedSignature = string.Empty;
    private bool _rootsChosenByOwner;
    private readonly HashSet<string> _keptBySection = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CleanupKeepEntry> _manualKeeps = new();
    private List<string> _storedRoots = new();
    private int _lastTracedStep;
    public static string ExecutionLogPath { get; } = "cleanup-log.txt";

    public static string WarningsLogPath { get; } = "cleanup-warnings.txt";

    public static string RunReportLogPath { get; } = "cleanup-report.txt";
    private List<CleanupTableRow> _visibleTables = new();
    private bool _tablesStale;
    private bool _sectionsStale;
    private bool _keepsStale;
    private List<CleanupSectionRow> _visibleSections = new();
    private readonly ObservableCollection<CleanupKeepRow> _visibleKeeps = new();
    private readonly HashSet<string> _droppedKeeps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CleanupOverrideAction> _savedOverrides = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] DefaultRoots = { "Contact", "Account" };
    private static readonly string[] ForeignConnectionKeys = { "Port", "Host", "Username", "Database", "SSL Mode", "Pooling Mode" };

    [ObservableProperty]
    private string _databaseName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    [NotifyPropertyChangedFor(nameof(CanSaveDecisions))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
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
    private bool _isRunning;

    [ObservableProperty]
    private bool _hasOpenRun;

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
    private bool _isBuilding;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveDecisions))]
    private bool _isSaving;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    [NotifyPropertyChangedFor(nameof(CanSaveDecisions))]
    private bool _hasUnsavedDecisions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    private bool _planMatchesDecisions;

    [ObservableProperty]
    private string _runStateText = string.Empty;

    [ObservableProperty]
    private double _buildProgress;


    [ObservableProperty]
    private double _runProgress;


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup))]
    private bool _confirmExecute;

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
        IConnectionStringsEditor connectionStrings,
        IOutputWriter output,
        Func<string?> resolveSitePath)
    {
        _introspector = introspector;
        _classifier = classifier;
        _planner = planner;
        _keepResolver = keepResolver;
        _keepStore = keepStore;
        _overrideStore = overrideStore;
        _executor = executor;
        _decisions = decisions;
        _connectionStrings = connectionStrings;
        _output = output;
        _resolveSitePath = resolveSitePath;
        WatchCollectionForFile(Warnings, WarningsLogPath, () => SaveWarningsToFile, () => SaveWarningsToFile = false);
        WatchCollectionForFile(RunReport, RunReportLogPath, () => SaveRunReportToFile, () => SaveRunReportToFile = false);
    }

    private void Report(string message)
    {
        _output.WriteLine("[cleanup] " + message);
    }

    public IReadOnlyList<CleanupTableRow> VisibleTableRows => _visibleTables;

    public bool IsIdle => !IsBusy;

    public bool CanRunCleanup => ConfirmExecute && !IsBusy && !HasUnsavedDecisions && PlanMatchesDecisions;

    public bool CanSaveDecisions => !IsSaving && !IsBusy && HasUnsavedDecisions;

    public IReadOnlyList<CleanupSectionRow> VisibleSectionRows => _visibleSections;

    public ObservableCollection<CleanupKeepRow> VisibleKeepRows => _visibleKeeps;

    private const int SectionsTab = 0;
    private const int KeepTab = 1;
    private const int TablesTab = 2;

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
                ? TableRows.Where(r => r.NeedsDecision || r.Decision != "auto")
                : TableRows)
            .Where(r => Matches(TableFilter, r.Table, r.TableClass, r.Rule, r.PlannedAction))
            .ToList();
        if (_visibleTables.SequenceEqual(wanted))
        {
            return;
        }

        _visibleTables = wanted;
        OnPropertyChanged(nameof(VisibleTableRows));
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

        _visibleSections = wanted;
        OnPropertyChanged(nameof(VisibleSectionRows));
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

        MarkDecisionsChanged();
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => OnPropertyChanged(nameof(VisibleTableRows)),
            Avalonia.Threading.DispatcherPriority.Background);
    }

    private void AddKeepRow(CleanupKeepRow row)
    {
        row.PropertyChanged += OnKeepRowChanged;
        KeepRows.Add(row);
    }

    private void DropKeepRow(CleanupKeepRow row)
    {
        row.PropertyChanged -= OnKeepRowChanged;
        KeepRows.Remove(row);
        _visibleKeeps.Remove(row);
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
        if (args.PropertyName != nameof(CleanupKeepRow.Decision))
        {
            return;
        }

        MarkDecisionsChanged();
    }

    private void OnSectionRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(CleanupSectionRow.DeleteData))
        {
            return;
        }

        MarkDecisionsChanged();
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
            .Select(r => new CleanupKeepEntry(r.Table, r.Id, r.Name, r.Reason, r.Decision != "keep, drop its data", r.Mandatory))
            .ToList();
        var overrides = CollectOverrides();
        var roots = SectionRows.Where(r => r.DeleteData).Select(r => r.Table).ToList();
        if (roots.Count == 0)
        {
            roots = _storedRoots.ToList();
        }

        return new CleanupDecisions(overrides.Values.ToList(), entries, _droppedKeeps.ToList(), roots);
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

        string? sitePath = _resolveSitePath();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            Report("pick a site first: the cleanup reads its connection string");
            return;
        }

        IsBusy = true;
        bool ownerHasChosen = _rootsChosenByOwner && SectionRows.Count > 0;
        if (ownerHasChosen)
        {
            foreach (var row in SectionRows)
            {
                if (!row.DeleteData && row.ReachedByPlan)
                {
                    _keptBySection.Add(row.Table);
                }
                else if (row.DeleteData)
                {
                    _keptBySection.Remove(row.Table);
                }
            }
        }

        var chosenRoots = ownerHasChosen
            ? SectionRows.Where(r => r.DeleteData).Select(r => r.Table).ToList()
            : _storedRoots.Count > 0
                ? _storedRoots.ToList()
                : DefaultRoots.ToList();
        foreach (var row in KeepRows)
        {
            int index = _manualKeeps.FindIndex(entry => entry.Id == row.Id && string.Equals(entry.Table, row.Table, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                _manualKeeps[index] = _manualKeeps[index] with { KeepLinkedData = row.Decision != "keep, drop its data" };
            }
        }

        ClearKeepRows();
        foreach (var row in TableRows)
        {
            row.PropertyChanged -= OnTableRowChanged;
        }

        TableRows.Clear();
        ClearSectionRows();
        Warnings.Clear();
        RunReport.Clear();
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
                .ToList();

            _profile = BuildProfile(keepEntries, chosenRoots, CollectOverrides());
            var classes = _classes;
            var runProfile = _profile;
            var planProgress = new Progress<double>(value => BuildProgress = 76 + value * 0.21);
            _plan = await Task.Run(() => _planner.BuildPlan(introspection, classes, runProfile, planProgress), cancellationToken);
            BuildProgress = 97;

            foreach (var entry in keepEntries.GroupBy(e => e.Table + "|" + e.Id).Select(g => g.First()))
            {
                AddKeepRow(new CleanupKeepRow(entry.Table, entry.Id, entry.Name, entry.Reason, entry.Mandatory)
                {
                    Decision = entry.KeepLinkedData ? "keep with its data" : "keep, drop its data"
                });
            }

            var planned = _plan.Steps
                .Where(s => s.Action is CleanupAction.DeleteAllRows or CleanupAction.DeleteLinkedRows or CleanupAction.DeleteOrphans)
                .GroupBy(s => s.Table, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Any(s => s.Action == CleanupAction.DeleteAllRows) ? "emptied whole" : "rows linked to deleted records", StringComparer.OrdinalIgnoreCase);

            var classByTable = _classes.ToDictionary(c => c.Table, c => c, StringComparer.OrdinalIgnoreCase);
            foreach (var table in _introspection.Tables.Where(t => t.Rows > 0).OrderByDescending(t => t.Rows))
            {
                var cls = classByTable.TryGetValue(table.Name, out var found) ? found : null;
                string plannedAction = planned.TryGetValue(table.Name, out var what) ? what : "not touched";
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
                            : "not reached: pick it as a root to open its chain";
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
                    DeleteData = reached && !_keptBySection.Contains(section.Table)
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
            BuildProgress = 100;

            int undecided = TableRows.Count(r => r.NeedsDecision);
            EmptiedTables = TableRows.Count(r => r.PlannedAction == "emptied whole");
            ThinnedTables = TableRows.Count(r => r.PlannedAction == "rows linked to deleted records");
            UntouchedTables = TableRows.Count(r => r.PlannedAction == "not touched");
            UntouchedSystemTables = TableRows.Count(r => r.PlannedAction == "not touched" && r.IsSystemTable);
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
        var found = _visibleKeeps.Where(row => !row.Mandatory).ToList();
        int held = _visibleKeeps.Count - found.Count;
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
            : $"{found.Count} record(s) removed from the keep list, {held} stayed because the platform runs on them; build the plan again to let the rest go");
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

    private async Task UpdateRunProgressAsync(string connectionString)
    {
        try
        {
            var progress = await _executor.ReadProgressAsync(connectionString, _lastTracedStep, CancellationToken.None);
            if (!progress.RunInProgress || progress.StepsTotal == 0)
            {
                return;
            }

            RunProgress = Math.Min(100, progress.StepsFinished * 100.0 / progress.StepsTotal);
            RunStateText = Describe(progress, IsRunning ? "running" : "stopped");
            AppendExecutionLog(progress);
        }
        catch (Exception ex)
        {
            Report("the progress could not be read: " + ex.Message);
        }
    }

    private static string Describe(CleanupRunProgress progress, string state)
    {
        string where = progress.CurrentTable.Length == 0
            ? string.Empty
            : $", now on {progress.CurrentTable} {progress.CurrentAction}";
        return $"{state}: step {progress.StepsFinished:N0} of {progress.StepsTotal:N0}, {progress.RowsAffected:N0} row operation(s) so far{where}";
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
            ExecutionLog.Add(line);
            WriteExecutionLogLine(line);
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

    public async Task ShowOpenRunAsync()
    {
        string? connectionString = TryGetConnectionString();
        if (connectionString is null)
        {
            return;
        }

        try
        {
            var progress = await _executor.ReadProgressAsync(connectionString, _lastTracedStep, CancellationToken.None);
            if (!progress.RunInProgress || progress.StepsTotal == 0)
            {
                return;
            }

            IsRunning = false;
            HasOpenRun = true;
            RunProgress = Math.Min(100, progress.StepsFinished * 100.0 / progress.StepsTotal);
            RunStateText = Describe(progress, "an unfinished run waits here") + "; Run cleanup continues it";
            Report(RunStateText);
        }
        catch (Exception ex)
        {
            Report("the open run could not be read: " + ex.Message);
        }
    }

    public async Task ShowStoredDecisionsAsync()
    {
        string? connectionString = TryGetConnectionString();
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
                    DeleteData = true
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

    public string? TryGetConnectionString()
    {
        string? sitePath = _resolveSitePath();
        if (string.IsNullOrWhiteSpace(sitePath))
        {
            Report("pick a site first: the cleanup reads its connection string");
            return null;
        }

        var connection = _connectionStrings.Read(sitePath);
        if (!connection.RawEntries.TryGetValue("db", out var connectionString) || string.IsNullOrWhiteSpace(connectionString))
        {
            Report("the site has no db connection string");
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
            return;
        }

        if (_plan is null || _introspection is null || _profile is null)
        {
            Report("build a plan first");
            return;
        }

        if (!ConfirmExecute)
        {
            Report("tick the confirmation first: the cleanup deletes rows and cannot be undone");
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

            var sessions = await _executor.ReadOtherSessionsAsync(connectionString, cancellationToken);
            if (sessions.Count > 0)
            {
                Report($"something else is connected to {connection.DbCatalog} and keeps writing while the cleanup runs, which breaks it: " + string.Join("; ", sessions));
                Report("stop the site and its application pool, then run the cleanup again");
                ConfirmExecute = false;
                return;
            }

            await StoreDecisionsAsync(connectionString, cancellationToken);
            var open = await _executor.ReadProgressAsync(connectionString, 0, cancellationToken);
            bool resume = open.RunInProgress;
            Report(resume
                ? $"an unfinished run is open on {connection.DbCatalog}: continuing it from step {open.StepsFinished:N0} of {open.StepsTotal:N0}"
                : $"running the cleanup on {connection.DbCatalog}: {_plan.Steps.Count:N0} step(s), this takes tens of minutes");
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

            RunProgress = resume ? RunProgress : 0;
            var ticker = new Avalonia.Threading.DispatcherTimer(
                TimeSpan.FromSeconds(2),
                Avalonia.Threading.DispatcherPriority.Background,
                async (_, _) => await UpdateRunProgressAsync(connectionString));
            ticker.Start();
            CleanupRunResult result;
            try
            {
                result = await _executor.ExecuteAsync(connectionString, _introspection, _plan, _profile, false, false, resume, cancellationToken);
            }
            finally
            {
                ticker.Stop();
                IsRunning = false;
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

    [RelayCommand]
    private async Task SaveDecisionsAsync(CancellationToken cancellationToken)
    {
        if (_plan is null || _introspection is null)
        {
            Report("build a plan first");
            return;
        }

        string? connectionString = TryGetConnectionString();
        if (connectionString is null)
        {
            return;
        }

        IsSaving = true;
        try
        {
            string summary = await StoreDecisionsAsync(connectionString, cancellationToken);
            await ShowMessageAsync("Decisions stored", summary, MsBox.Avalonia.Enums.Icon.Success);
        }
        catch (Exception ex)
        {
            Report("the decisions could not be stored: " + ex.Message);
            await ShowMessageAsync("The decisions could not be stored", ex.Message, MsBox.Avalonia.Enums.Icon.Error);
        }
        finally
        {
            IsSaving = false;
        }
    }

    private static async Task ShowMessageAsync(string title, string message, MsBox.Avalonia.Enums.Icon icon)
    {
        var box = MsBox.Avalonia.MessageBoxManager.GetMessageBoxStandard(title, message, MsBox.Avalonia.Enums.ButtonEnum.Ok, icon);
        await box.ShowAsync();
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
        if (!string.IsNullOrWhiteSpace(dbType) && !dbType.Contains("MS SQL", StringComparison.OrdinalIgnoreCase))
        {
            return $"this site runs on {dbType}, and the cleanup is written for MS SQL Server only";
        }

        var keys = connectionString
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split('=', 2)[0].Trim())
            .Where(key => key.Length > 0)
            .ToList();
        var foreign = keys
            .Where(key => ForeignConnectionKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (foreign.Count > 0)
        {
            return $"the db connection string of this site carries {string.Join(", ", foreign)}, which MS SQL does not accept: it reads as a PostgreSQL string, and the cleanup is written for MS SQL Server only";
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
            true,
            true,
            true,
            100_000,
            0.01,
            1_048_576);
    }
}

public sealed partial class CleanupKeepRow : ObservableObject
{
    [ObservableProperty]
    private string _decision = "keep with its data";

    partial void OnDecisionChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            Decision = "keep with its data";
        }
    }

    public CleanupKeepRow(string table, Guid id, string name, string reason, bool mandatory = false)
    {
        Table = table;
        Id = id;
        Name = name;
        Reason = reason;
        Mandatory = mandatory;
    }

    public bool Mandatory { get; }

    public bool CanRemove => !Mandatory;

    public string Table { get; }

    public Guid Id { get; }

    public string Name { get; }

    public string Reason { get; }
}

public sealed partial class CleanupTableRow : ObservableObject
{
    [ObservableProperty]
    private string _decision = "auto";

    partial void OnDecisionChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            Decision = "auto";
        }
    }

    public CleanupTableRow(string table, long rows, double sizeMb, string tableClass, string rule, string plannedAction)
    {
        Table = table;
        Rows = rows;
        SizeMb = sizeMb;
        TableClass = tableClass;
        Rule = rule;
        PlannedAction = plannedAction;
    }

    public string Table { get; }

    public long Rows { get; }

    public double SizeMb { get; }

    public string TableClass { get; }

    public string Rule { get; }

    public string PlannedAction { get; }

    public bool IsSystemTable => Table.StartsWith("Sys", StringComparison.OrdinalIgnoreCase);

    public bool NeedsDecision => PlannedAction == "not touched"
        && (TableClass == "Unknown" || (IsSystemTable && Rows > 0 && TableClass is not ("Config" or "Platform")));
}

public sealed partial class CleanupSectionRow : ObservableObject
{
    [ObservableProperty]
    private bool _deleteData;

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
