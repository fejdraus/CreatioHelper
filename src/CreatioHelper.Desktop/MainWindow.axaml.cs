using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Input.Platform;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CreatioHelper.Domain.Entities;
using CreatioHelper.Domain.Entities.Cleanup;
using CreatioHelper.Shared.Utils;
using CreatioHelper.Converters;
using CreatioHelper.Services;
using CreatioHelper.Application.Interfaces;
using CreatioHelper.Application.Operations;
using CreatioHelper.Application.Services.Updates;
using CreatioHelper.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using CreatioHelper.Infrastructure.Services;
using CreatioHelper.Infrastructure.Services.Workspace;
using CreatioHelper.Shared.Interfaces;
using CreatioHelper.Shared.Logging;

namespace CreatioHelper
{
    public partial class MainWindow : Window
    {
        private readonly MainWindowViewModel? _viewModel;
        private readonly IUpdateService? _updateService;
        private readonly IAppSettingsManager? _appSettingsManager;
        private readonly IOperationsService? _operationsService;
        private const string LogFilePath = "log.txt";

        public MainWindow()
        {
            InitializeComponent();

            if (Design.IsDesignMode)
                return;

            GridSorting.Use<CleanupSectionRow>(SectionsGrid, CleanupSectionRow.Order,
                order => _viewModel?.CleanupVm.OrderSectionsBy(order));
            GridSorting.Use<CleanupKeepRow>(KeepsGrid, CleanupKeepRow.Order,
                order => _viewModel?.CleanupVm.OrderKeepsBy(order));
            GridSorting.Use<CleanupLogTableRow>(LogTablesGrid, CleanupLogTableRow.Order,
                order => _viewModel?.CleanupVm.OrderLogTablesBy(order));
            GridSorting.Use<CleanupTableRow>(AdvancedTablesGrid, CleanupTableRow.Order,
                order => _viewModel?.CleanupVm.OrderTablesBy(order));

            LogTextEditor.TextArea.TextView.LineTransformers.Add(
                new LogLineColorizer()
            );
            ExecutionLogEditor.TextArea.TextView.LineTransformers.Add(new LogLineColorizer());
            WarningsEditor.TextArea.TextView.LineTransformers.Add(new LogLineColorizer());
            RunReportEditor.TextArea.TextView.LineTransformers.Add(new LogLineColorizer());

            IisSitesComboBox.ItemFilter = MatchesIisSiteSearch;
            IisSitesComboBox.TextChanged += (_, _) => _browsingAllIisSites = false;
            IisSitesComboBox.Loaded += (_, _) => RefreshIisSiteDisplay();
            IisSitesComboBox.GotFocus += (_, _) => RefreshIisSiteDisplay();
            IisSitesComboBox.LostFocus += (_, _) => RefreshIisSiteDisplay();
            IisSitesComboBox.PropertyChanged += (_, args) =>
            {
                if (args.Property == AutoCompleteBox.SelectedItemProperty
                    || args.Property == InputElement.IsKeyboardFocusWithinProperty)
                {
                    RefreshIisSiteDisplay();
                }
            };

            var provider = App.Services ?? throw new InvalidOperationException("Service provider not initialized");
            var writer = provider.GetRequiredService<IOutputWriter>();
            var logDisplayHelper = new UpdateLogDisplay();
            OutputWriterHandlers.WriteAction = line =>
            {
                void Append()
                {
                    LogTextEditor.AppendText(line + Environment.NewLine);
                    logDisplayHelper.ScrollToBottom(_viewModel != null && _viewModel.IsAutoScrollEnabled, _viewModel != null && _viewModel.IsWrapTextEnabled, LogTextEditor);
                    FileLogService.AppendLine(line);
                }

                if (Dispatcher.UIThread.CheckAccess())
                {
                    Append();
                }
                else
                {
                    Dispatcher.UIThread.Post(Append);
                }
            };
            OutputWriterHandlers.ClearAction = () =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                {
                    LogTextEditor.Text = string.Empty;
                }
                else
                {
                    Dispatcher.UIThread.Post(() => { LogTextEditor.Text = string.Empty; });
                }

                FileLogService.Clear();
            };

            
            var settingsService = provider.GetRequiredService<ISettingsService>();
            var systemServiceManager = provider.GetRequiredService<ISystemServiceManager>();
            var iisManager = provider.GetRequiredService<IIisManager>();
            // remoteManager no longer needed - using iisManager directly
            var metricsService = provider.GetRequiredService<IMetricsService>();
            var statusService = provider.GetRequiredService<IServerStatusService>();
            
            var dialogService = new DialogService(StorageProvider, this);
            var configurationBackupService = provider.GetRequiredService<IConfigurationBackupService>();
            var workspacePreparer = new WorkspacePreparer(writer);
            var packageCleaner = new PackageCleaner(writer);
            var redisFactory = provider.GetRequiredService<IRedisManagerFactory>();
            var orchestrator = provider.GetRequiredService<IDeploymentOrchestrator>();
            var webConfigEditor = provider.GetRequiredService<IWebConfigEditor>();
            var connStringsEditor = provider.GetRequiredService<IConnectionStringsEditor>();
            var moduleCleanup = provider.GetRequiredService<IModuleCleanupService>();
            var windowsFeatures = provider.GetRequiredService<IWindowsFeaturesService>();
            var svnCleanup = provider.GetRequiredService<ITerrasoftSvnCleanupService>();
            var uiDispatcher = provider.GetRequiredService<IUIDispatcher>();

            // SyncthingMonitorService will be created dynamically when needed
            var operationsService = new OperationsService(writer, orchestrator, workspacePreparer);
            _operationsService = operationsService;
            var iisService = new IisService(provider.GetRequiredService<IIisConfigurationReader>());
            _viewModel = new MainWindowViewModel(writer, settingsService, operationsService, dialogService, configurationBackupService, statusService, iisManager, iisService, systemServiceManager, redisFactory, workspacePreparer, packageCleaner, metricsService, webConfigEditor, connStringsEditor, moduleCleanup, windowsFeatures, svnCleanup, uiDispatcher, provider.GetRequiredService<IAppSettingsManager>(),
                provider.GetRequiredService<IDbSchemaIntrospector>(),
                provider.GetRequiredService<ICleanupClassifier>(),
                provider.GetRequiredService<ICleanupPlanner>(),
                provider.GetRequiredService<ICleanupKeepResolver>(),
                provider.GetRequiredService<ICleanupKeepStore>(),
                provider.GetRequiredService<ICleanupOverrideStore>(),
                provider.GetRequiredService<ICleanupExecutor>(),
                provider.GetRequiredService<ICleanupDecisionStore>(),
                provider.GetRequiredService<ICleanupSettingsProfileStore>(),
                provider.GetRequiredService<ICreatioProductReader>());

            // Monitor for Syncthing configuration changes and create/update SyncthingMonitorService
            _viewModel.PropertyChanged += async (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.UseSyncthingForSync) ||
                    args.PropertyName == nameof(MainWindowViewModel.SyncthingApiUrl) ||
                    args.PropertyName == nameof(MainWindowViewModel.SyncthingApiKey))
                {
                    await UpdateSyncthingMonitor(operationsService, statusService, provider, writer);
                }
            };
            DataContext = _viewModel;
            BindCleanupEditor(_viewModel.CleanupVm.ExecutionLog, ExecutionLogEditor, () => _viewModel.CleanupVm.ExecutionLogAutoScroll);
            BindCleanupEditor(_viewModel.CleanupVm.Warnings, WarningsEditor, () => _viewModel.CleanupVm.WarningsAutoScroll);
            BindCleanupEditor(_viewModel.CleanupVm.RunReport, RunReportEditor, () => _viewModel.CleanupVm.RunReportAutoScroll);
            FileLogService.LogFilePath = LogFilePath;
            FileLogService.Enabled = _viewModel.IsLogToFileEnabled;
            _viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.IsLogToFileEnabled))
                {
                    FileLogService.Enabled = _viewModel.IsLogToFileEnabled;
                }
            };
            SitePathTextBox.TextChanged += SitePathTextBox_TextChanged;
            _viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(MainWindowViewModel.SitePath)
                    or nameof(MainWindowViewModel.SelectedIisSite)
                    or nameof(MainWindowViewModel.IsFolderMode)
                    or nameof(MainWindowViewModel.IsIisMode))
                {
                    _viewModel.ToolsVm.LoadConfigCommand.Execute(null);
                    _viewModel.ConnStrVm.LoadConfigCommand.Execute(null);
                }
            };
            _viewModel.ToolsVm.SaveFailed += async (_, msg) =>
            {
                var dialog = new SaveErrorWindow(msg);
                await dialog.ShowDialog(this);
            };
            _viewModel.ConnStrVm.SaveFailed += async (_, msg) =>
            {
                var dialog = new SaveErrorWindow(msg);
                await dialog.ShowDialog(this);
            };
            _viewModel.ScriptsVm.NavigateToLog += (_, _) =>
            {
                MainTabControl.SelectedIndex = 0;
            };
            Closing += OnMainWindowClosing;
            Closed += OnMainWindowClosed;

            _appSettingsManager = provider.GetService<IAppSettingsManager>();
            _updateService = provider.GetService<IUpdateService>();
            if (_updateService is not null)
            {
                _updateService.StateChanged += OnUpdateServiceStateChanged;
                _updateService.Start();
            }
        }

        private void OnUpdateServiceStateChanged(object? sender, UpdateState state)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_viewModel is null)
                {
                    return;
                }
                _viewModel.IsUpdateAvailable = state is UpdateState.Available or UpdateState.Ready;
            });
        }

        private async void Settings_Click(object? sender, RoutedEventArgs e)
        {
            if (_appSettingsManager is null || _updateService is null)
            {
                return;
            }

            var settings = _appSettingsManager.Load();
            var dialog = new SettingsWindow(
                settings.UpdateCheckEnabled,
                settings.UpdateChannel,
                settings.OrphanProbeLanes,
                settings.SuspendUpdateTriggersOnRepoint,
                settings.RestoreDisabledIndexes,
                settings.RebuildEmptyFilteredIndexes,
                _updateService,
                _operationsService);
            var result = await dialog.ShowDialog<SettingsResult?>(this);
            if (result is null)
            {
                return;
            }

            settings.UpdateCheckEnabled = result.UpdateCheckEnabled;
            settings.UpdateChannel = result.UpdateChannel;
            settings.OrphanProbeLanes = result.OrphanProbeLanes;
            settings.SuspendUpdateTriggersOnRepoint = result.SuspendUpdateTriggersOnRepoint;
            settings.RestoreDisabledIndexes = result.RestoreDisabledIndexes;
            settings.RebuildEmptyFilteredIndexes = result.RebuildEmptyFilteredIndexes;
            _appSettingsManager.Save(settings);

            try
            {
                await _updateService.CheckNowAsync(explicitly: true);
            }
            catch
            {
                // ignored — surfaced via state events
            }
        }

        private async void OnMainWindowClosed(object? sender, EventArgs e)
        {
            _viewModel?.StopLocalStatusTimer();

            // Flush all pending logs before exit
            try
            {
                await FileLogService.FlushAsync();
            }
            catch
            {
                // Ignore errors during cleanup
            }
        }

        private async void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
        {
            if (_viewModel is { IsBusy: false }) return;
            e.Cancel = true;
            var warningWindow = new CloseWarningWindow
            {
                Title = "Attention",
                Icon = Icon,
            };
            await warningWindow.ShowDialog(this);
        }

        private static void BindCleanupEditor(
            System.Collections.Specialized.INotifyCollectionChanged lines,
            AvaloniaEdit.TextEditor editor,
            Func<bool> followEnd)
        {
            void Refill()
            {
                var text = string.Join(Environment.NewLine, ((System.Collections.IEnumerable)lines).Cast<object>().Select(line => line?.ToString() ?? string.Empty));
                editor.Text = text;
                if (followEnd() && text.Length > 0)
                {
                    editor.CaretOffset = text.Length;
                    editor.TextArea.Caret.BringCaretToView();
                }
            }

            lines.CollectionChanged += (_, args) =>
            {
                void Apply()
                {
                    if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add && args.NewItems is not null && editor.Document.TextLength > 0)
                    {
                        foreach (var item in args.NewItems)
                        {
                            editor.AppendText(Environment.NewLine + (item?.ToString() ?? string.Empty));
                        }

                        if (followEnd())
                        {
                            editor.CaretOffset = editor.Document.TextLength;
                            editor.TextArea.Caret.BringCaretToView();
                        }

                        return;
                    }

                    Refill();
                }

                if (Dispatcher.UIThread.CheckAccess())
                {
                    Apply();
                }
                else
                {
                    Dispatcher.UIThread.Post(Apply);
                }
            };
        }

        private async void CopyLogSelection_Click(object? sender, RoutedEventArgs e)
        {
            await CopyEditorAsync(LogTextEditor, false);
        }

        private async void CopyLogAll_Click(object? sender, RoutedEventArgs e)
        {
            await CopyEditorAsync(LogTextEditor, true);
        }

        private void SelectAllLog_Click(object? sender, RoutedEventArgs e)
        {
            LogTextEditor.SelectAll();
            LogTextEditor.Focus();
        }

        private async void CopyEditorSelection_Click(object? sender, RoutedEventArgs e)
        {
            await CopyEditorAsync(EditorFromMenu(sender), false);
        }

        private async void CopyEditorAll_Click(object? sender, RoutedEventArgs e)
        {
            await CopyEditorAsync(EditorFromMenu(sender), true);
        }

        private void SelectAllEditor_Click(object? sender, RoutedEventArgs e)
        {
            var editor = EditorFromMenu(sender);
            if (editor is null)
            {
                return;
            }

            editor.SelectAll();
            editor.Focus();
        }

        private static AvaloniaEdit.TextEditor? EditorFromMenu(object? sender)
        {
            if (sender is not MenuItem menuItem)
            {
                return null;
            }

            var current = menuItem.Parent;
            while (current is not null)
            {
                if (current is ContextMenu menu)
                {
                    return menu.PlacementTarget as AvaloniaEdit.TextEditor
                        ?? (menu.PlacementTarget as Control)?.FindAncestorOfType<AvaloniaEdit.TextEditor>();
                }

                current = (current as Control)?.Parent;
            }

            return null;
        }

        private async Task CopyEditorAsync(AvaloniaEdit.TextEditor? editor, bool everything)
        {
            if (editor is null)
            {
                return;
            }

            string text = everything || string.IsNullOrEmpty(editor.SelectedText)
                ? editor.Text
                : editor.SelectedText;
            await PutOnClipboardAsync(text);
        }

        private async Task PutOnClipboardAsync(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                return;
            }

            await clipboard.SetTextAsync(text);
        }

        private async void TextList_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key != Key.C || !e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                return;
            }

            e.Handled = true;
            await CopyLinesAsync(sender as ListBox, false);
        }

        private async void CopyListSelection_Click(object? sender, RoutedEventArgs e)
        {
            await CopyLinesAsync(ListFromMenu(sender), false);
        }

        private async void CopyListAll_Click(object? sender, RoutedEventArgs e)
        {
            await CopyLinesAsync(ListFromMenu(sender), true);
        }

        private static ListBox? ListFromMenu(object? sender)
        {
            if (sender is not MenuItem menuItem)
            {
                return null;
            }

            var current = menuItem.Parent;
            while (current is not null)
            {
                if (current is ContextMenu menu)
                {
                    return menu.PlacementTarget as ListBox
                        ?? (menu.PlacementTarget as Control)?.FindAncestorOfType<ListBox>();
                }

                current = (current as Control)?.Parent;
            }

            return null;
        }

        private async Task CopyLinesAsync(ListBox? list, bool everything)
        {
            if (list is null)
            {
                return;
            }

            var all = list.ItemsSource?.OfType<object>().ToList() ?? new List<object>();
            List<object> wanted;
            if (everything || list.SelectedItems is null || list.SelectedItems.Count == 0)
            {
                wanted = all;
            }
            else
            {
                var picked = list.SelectedItems.OfType<object>().ToHashSet();
                wanted = all.Where(item => picked.Contains(item)).ToList();
            }

            if (wanted.Count == 0)
            {
                return;
            }

            await PutOnClipboardAsync(string.Join(System.Environment.NewLine, wanted.Select(item => item.ToString() ?? string.Empty)));
        }

        private async void PickLogTables_Click(object? sender, RoutedEventArgs e)
        {
            if (_viewModel is null)
            {
                return;
            }

            var cleanup = _viewModel.CleanupVm;
            var candidates = cleanup.TablesOutsideLogList();
            if (candidates.Count == 0)
            {
                return;
            }

            var picker = new LogTablePickerViewModel(candidates.Select(table => new LogTablePickerRow(
                table.Name,
                table.Rows,
                Math.Round(table.SizeMb, 1),
                cleanup.ClassOf(table.Name),
                cleanup.RuleOf(table.Name))));
            var window = new LogTablePickerWindow(picker);
            var picked = await window.ShowDialog<IReadOnlyList<string>?>(this);
            if (picked is not null && picked.Count > 0)
            {
                cleanup.DeclareLogTables(picked);
            }
        }

        private async void CleanupOptions_Click(object? sender, RoutedEventArgs e)
        {
            if (_viewModel is null)
            {
                return;
            }

            var cleanup = _viewModel.CleanupVm;
            var options = new CleanupOptionsViewModel(cleanup.EmptyLogTables, cleanup.EmptyProcessState, cleanup.CollectOrphans, cleanup.AfterRun, cleanup.Broker, cleanup.IsIdle);
            var window = new CleanupOptionsWindow(options);
            _ = options.LoadBrokerStateAsync(cleanup.ReadBrokerStateAsync);
            var choice = await window.ShowDialog<CleanupOptionsChoice?>(this);
            if (choice is null)
            {
                return;
            }

            cleanup.ApplyOptions(choice);
            if (choice.RunStepsNow)
            {
                await cleanup.RunAfterCleanupStepsNowCommand.ExecuteAsync(null);
            }
        }

        private async void PickKeepRecords_Click(object? sender, RoutedEventArgs e)
        {
            if (_viewModel is null)
            {
                return;
            }

            var cleanup = _viewModel.CleanupVm;
            string? connectionString = cleanup.TryGetConnectionString();
            if (connectionString is null)
            {
                return;
            }

            var sources = cleanup.BuildPickerSources();
            var picker = new KeepPickerViewModel(
                (App.Services ?? throw new InvalidOperationException("Service provider not initialized")).GetRequiredService<ICleanupKeepResolver>(),
                connectionString,
                sources,
                cleanup.CurrentKeepEntries());
            var window = new KeepPickerWindow(picker);
            var picked = await window.ShowDialog<IReadOnlyList<CleanupKeepEntry>?>(this);
            if (picked is not null)
            {
                cleanup.AddPickedRecords(picked);
            }
        }

        private async void AddServer_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm)
                return;

            var window = new AddServerWindow(null, vm.UseSyncthingForSync, vm.EnableFileCopySynchronization);
            var newServer = await window.ShowDialog<ServerInfo?>(this);

            if (newServer != null)
            {
                if (vm.ServerList.All(s => s.Name != newServer.Name))
                {
                    vm.ServerList.Add(newServer);
                }
                else
                {
                    // ...
                }
            }
        }

        private async void SyncthingSettings_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm)
                return;

            var settingsWindow = new SyncthingSettingsWindow(
                vm.EnableFileCopySynchronization,
                vm.UseSyncthingForSync,
                vm.SyncthingApiUrl,
                vm.SyncthingApiKey);

            var result = await settingsWindow.ShowDialog<SyncthingSettingsResult?>(this);

            if (result != null)
            {
                vm.EnableFileCopySynchronization = result.EnableFileCopySynchronization;
                vm.UseSyncthingForSync = result.UseSyncthingForSync;
                vm.SyncthingApiUrl = result.SyncthingApiUrl;
                vm.SyncthingApiKey = result.SyncthingApiKey;
            }
        }

        private void OpenSyncthingWeb_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm)
                return;

            if (string.IsNullOrEmpty(vm.SyncthingApiUrl))
            {
                return;
            }

            try
            {
                // Open URL in default browser
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = vm.SyncthingApiUrl,
                    UseShellExecute = true
                };
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception ex)
            {
                // If opening fails, show error in log
                var writer = App.Services?.GetService<IOutputWriter>();
                writer?.WriteLine($"[ERROR] Failed to open Syncthing Web UI: {ex.Message}");
            }
        }

        private async void SaveLicenseRequest_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm)
                return;

            var storedCustomerId = vm.ReadCustomerIdAsync();
            var dialog = new SaveLicenseRequestWindow(storedCustomerId);
            var result = await dialog.ShowDialog<SaveLicenseRequestResult?>(this);

            if (result != null)
            {
                await vm.ExecuteSaveLicenseRequest(result.CustomerId, result.FilePath, await storedCustomerId);
            }
        }

        private async void ServerName_DoubleClick(object? sender, PointerPressedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm || !vm.IsServerControlsEnabled)
                return;

            if (e.ClickCount == 2 && sender is TextBlock { DataContext: ServerInfo server })
            {
                var clone = new ServerInfo
                {
                    Name = server.Name,
                    NetworkPath = server.NetworkPath,
                    SiteName = server.SiteName,
                    PoolName = server.PoolName,
                    SyncthingDeviceId = server.SyncthingDeviceId,
                    SyncthingFolderIds = new List<string>(server.SyncthingFolderIds)
                };
                var editWindow = new AddServerWindow(clone, vm.UseSyncthingForSync, vm.EnableFileCopySynchronization);
                var updated = await editWindow.ShowDialog<ServerInfo?>(this);
                if (updated == null) return;
                server.Name = updated.Name;
                server.NetworkPath = updated.NetworkPath;
                server.SiteName = updated.SiteName;
                server.PoolName = updated.PoolName;
                server.SyncthingDeviceId = updated.SyncthingDeviceId;
                server.SyncthingFolderIds = new List<string>(updated.SyncthingFolderIds);
                // Clean up folder sync states that are no longer in the folder list
                server.PruneStaleFolderStates();
            }
        }

        private void SitePathTextBox_TextChanged(object? sender, TextChangedEventArgs e)
        {
            if (sender is TextBox textBox && !string.IsNullOrWhiteSpace(textBox.Text))
            {
                try
                {
                    var path = textBox.Text.Trim();
                    if (Directory.Exists(path))
                    {
                        var version = AppVersionHelper.GetAppVersion(path);
                        _viewModel?.SitePathWithVersion = version;
                    }
                }
                catch
                {
                    _viewModel?.SitePathWithVersion = new Version();
                }
            }
            else
            {
                _viewModel?.SitePathWithVersion = new Version();
            }
        }

        private System.Threading.Tasks.Task UpdateSyncthingMonitor(
            OperationsService operationsService,
            IServerStatusService statusService,
            IServiceProvider provider,
            IOutputWriter writer)
        {
            if (_viewModel is { UseSyncthingForSync: true } &&
                !string.IsNullOrEmpty(_viewModel.SyncthingApiUrl) &&
                !string.IsNullOrEmpty(_viewModel.SyncthingApiKey))
            {
                try
                {
                    var httpClientFactory = provider.GetRequiredService<System.Net.Http.IHttpClientFactory>();
                    var monitor = new SyncthingMonitorService(
                        httpClientFactory,
                        writer,
                        _viewModel.SyncthingApiUrl,
                        _viewModel.SyncthingApiKey);

                    // Use reflection to update the private field in OperationsService
                    var field = typeof(OperationsService).GetField("_syncthingMonitor",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    field?.SetValue(operationsService, monitor);

                    // Update ServerStatusService to use the monitor
                    if (statusService is ServerStatusService concreteStatusService)
                    {
                        concreteStatusService.SetSyncthingMonitor(monitor);
                    }
                }
                catch (Exception ex)
                {
                    writer.WriteLine($"[ERROR] Failed to configure Syncthing monitor: {ex.Message}");
                }
            }
            else
            {
                // Clear Syncthing monitor when disabled
                var field = typeof(OperationsService).GetField("_syncthingMonitor",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                field?.SetValue(operationsService, null);

                // Clear monitor from StatusService
                if (statusService is ServerStatusService concreteStatusService)
                {
                    concreteStatusService.SetSyncthingMonitor(null);
                }
            }

            return System.Threading.Tasks.Task.CompletedTask;
        }

        private bool _browsingAllIisSites;

        private void SiteUrlBadge_PointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
        {
            if (sender is not Visual visual || !e.GetCurrentPoint(visual).Properties.IsRightButtonPressed)
            {
                return;
            }

            e.Handled = true;

            if (DataContext is MainWindowViewModel vm)
            {
                vm.OpenSiteUrlCommand.Execute(null);
            }
        }

        private async void SiteVersionBadge_Tapped(object? sender, Avalonia.Input.TappedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm || string.IsNullOrWhiteSpace(vm.LocalVersionText))
            {
                return;
            }

            await CopyBadgeTextAsync(vm.LocalVersionText);
        }

        private async void SiteProductBadge_Tapped(object? sender, Avalonia.Input.TappedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm || string.IsNullOrWhiteSpace(vm.SiteProduct))
            {
                return;
            }

            var plain = vm.SiteProduct.Replace(" & ", " ").Replace("&", " ");
            while (plain.Contains("  "))
            {
                plain = plain.Replace("  ", " ");
            }

            await CopyBadgeTextAsync(plain.Trim());
        }

        private async Task CopyBadgeTextAsync(string text)
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                return;
            }

            var writer = App.Services?.GetService<IOutputWriter>();
            try
            {
                await clipboard.SetTextAsync(text);
                writer?.WriteLine($"[INFO] Copied to clipboard: {text}");
            }
            catch (Exception ex)
            {
                writer?.WriteLine($"[ERROR] Could not copy the product name: {ex.Message}");
            }
        }

        private async void SiteProductBadge_PointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
        {
            if (sender is not Visual visual || !e.GetCurrentPoint(visual).Properties.IsRightButtonPressed)
            {
                return;
            }

            e.Handled = true;

            if (DataContext is not MainWindowViewModel vm || string.IsNullOrWhiteSpace(vm.SiteProduct))
            {
                return;
            }

            await CopyBadgeTextAsync(vm.SiteProduct);
        }

        private async void SiteUrlBadge_Tapped(object? sender, Avalonia.Input.TappedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm || string.IsNullOrWhiteSpace(vm.SiteUrl))
            {
                return;
            }

            await CopyBadgeTextAsync(vm.SiteUrl);
        }

        private void IisSitesDropDown_Click(object? sender, RoutedEventArgs e)
        {
            if (IisSitesComboBox.IsDropDownOpen)
            {
                IisSitesComboBox.IsDropDownOpen = false;
                return;
            }

            _browsingAllIisSites = true;
            IisSitesComboBox.Focus();
            IisSitesComboBox.IsDropDownOpen = true;
        }

        private void RefreshIisSiteDisplay()
        {
            var editor = IisSitesComboBox.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
            bool show = editor is not null
                && IisSitesComboBox.SelectedItem is IisSiteInfo
                && !IisSitesComboBox.IsKeyboardFocusWithin;
            if (!show)
            {
                IisSiteDisplay.IsVisible = false;
                if (editor is not null)
                {
                    editor.ClearValue(TemplatedControl.ForegroundProperty);
                }

                return;
            }

            var site = (IisSiteInfo)IisSitesComboBox.SelectedItem!;
            IisSiteDisplayName.Text = site.ShortName;
            IisSiteDisplayPath.Text = site.PathSuffix;
            IisSiteDisplay.IsVisible = true;
            editor!.Foreground = Brushes.Transparent;
        }

        private bool MatchesIisSiteSearch(string? search, object? item)
        {
            if (_browsingAllIisSites || string.IsNullOrWhiteSpace(search))
            {
                return true;
            }

            if (item is not IisSiteInfo site)
            {
                return false;
            }

            var needle = search.Trim();
            return site.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)
                   || site.Path.Contains(needle, StringComparison.OrdinalIgnoreCase)
                   || site.PoolName.Contains(needle, StringComparison.OrdinalIgnoreCase);
        }
    }
}
