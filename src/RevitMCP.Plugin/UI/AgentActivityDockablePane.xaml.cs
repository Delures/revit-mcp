using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Shared;
using RevitMCP.Shared.Updates;

namespace RevitMCP.Plugin.UI
{
    public partial class AgentActivityDockablePane : UserControl, IDockablePaneProvider
    {
        public static readonly Guid PaneId = new Guid("D4A8E24E-721D-40EF-8A35-1317A3EE3691");
        public static readonly DockablePaneId DockablePaneId = new DockablePaneId(PaneId);

        private readonly ObservableCollection<ActivityItemViewModel> _items = new ObservableCollection<ActivityItemViewModel>();
        private UIApplication? _uiApp;
        private FileSystemWatcher? _updateStateWatcher;
        private DispatcherTimer? _updateDebounceTimer;
        private bool _isPopulatingUpdatesPanel;
        private bool _showFullHistory;
        private string _currentLanguage = UpdateLanguage.English;
        private string _lastUiState = "Ready";
        private string? _lastDocTitle;
        private string _lastPipeStatus = "Waiting for client";

        public AgentActivityDockablePane()
        {
            InitializeComponent();
            ActivityListBox.ItemsSource = _items;
            _items.CollectionChanged += (s, e) =>
            {
                ItemCountTextBlock.Text = _items.Count.ToString();
            };

            InitializeUpdateWatching();
        }

        public void Initialize(UIApplication uiApp)
        {
            _uiApp = uiApp;
        }

        public void SetupDockablePane(DockablePaneProviderData data)
        {
            data.FrameworkElement = this;
            data.InitialState = new DockablePaneState
            {
                DockPosition = DockPosition.Right
            };
        }

        public string BeginActivity(string agentName, string summary)
        {
            string id = Guid.NewGuid().ToString("N");
            Dispatcher.Invoke(() =>
            {
                var item = new ActivityItemViewModel(_currentLanguage)
                {
                    Id = id,
                    AgentName = string.IsNullOrWhiteSpace(agentName) ? "Agent" : agentName,
                    Summary = summary,
                    Status = "Running",
                    Timestamp = DateTime.Now
                };

                _items.Insert(0, item);
                if (_items.Count > 100)
                {
                    _items.RemoveAt(_items.Count - 1);
                }
            });
            return id;
        }

        public void CompleteActivity(
            string activityId,
            string status,
            double durationMs = 0,
            List<long>? affectedElementIds = null,
            string? errorMessage = null)
        {
            Dispatcher.Invoke(() =>
            {
                var item = _items.FirstOrDefault(x => x.Id == activityId);
                if (item != null)
                {
                    item.DurationMs = durationMs;
                    item.ErrorMessage = errorMessage;
                    if (affectedElementIds != null && affectedElementIds.Count > 0)
                    {
                        item.AffectedElementIds = affectedElementIds;
                    }
                    item.Status = status;
                }
                else
                {
                    AddActivity("Agent", "Action", status, affectedElementIds, durationMs, errorMessage);
                }
            });
        }

        public void AddActivity(
            string agentName,
            string summary,
            string status,
            List<long>? affectedElementIds = null,
            double durationMs = 0,
            string? errorMessage = null)
        {
            Dispatcher.Invoke(() =>
            {
                var item = new ActivityItemViewModel(_currentLanguage)
                {
                    Id = Guid.NewGuid().ToString("N"),
                    AgentName = string.IsNullOrWhiteSpace(agentName) ? "Agent" : agentName,
                    Summary = summary,
                    Status = status,
                    Timestamp = DateTime.Now,
                    DurationMs = durationMs,
                    AffectedElementIds = affectedElementIds ?? new List<long>(),
                    ErrorMessage = errorMessage
                };

                _items.Insert(0, item);
                if (_items.Count > 100)
                {
                    _items.RemoveAt(_items.Count - 1);
                }
            });
        }

        public void UpdateUiState(string state, string? docTitle = null)
        {
            Dispatcher.Invoke(() =>
            {
                _lastUiState = state;
                if (docTitle != null)
                {
                    _lastDocTitle = docTitle;
                }

                ApplyStatusBarLocalization();

                if (state == "Ready")
                {
                    StatusDot.Fill = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#4EC9B0"));
                }
                else if (state == "InSketchMode")
                {
                    StatusDot.Fill = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#CE9178"));
                }
                else
                {
                    StatusDot.Fill = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F44747"));
                }
            });
        }

        public void UpdatePipeStatus(string status)
        {
            Dispatcher.Invoke(() =>
            {
                _lastPipeStatus = status;
                ApplyStatusBarLocalization();
            });
        }

        private void ApplyActivityPaneLocalization(string lang)
        {
            _currentLanguage = lang;
            bool ru = lang == UpdateLanguage.Russian;

            HeaderTitleTextBlock.Text = ru ? "Активность агента Revit MCP" : "Revit MCP Agent Activity";
            ClearButton.Content = ru ? "Очистить" : "Clear";
            LanguageToggleButton.Content = ru ? "RU → EN" : "EN → RU";
            LanguageToggleButton.ToolTip = ru ? "Switch to English" : "Переключить на русский";

            ApplyStatusBarLocalization();

            foreach (var item in _items)
            {
                item.SetLanguage(lang);
            }
        }

        private void ApplyStatusBarLocalization()
        {
            bool ru = _currentLanguage == UpdateLanguage.Russian;

            UiStateTextBlock.Text = _lastUiState switch
            {
                "Ready" => ru ? "Готов" : "Ready",
                "InSketchMode" => ru ? "Режим эскиза" : "In Sketch Mode",
                "Busy" => ru ? "Занят" : "Busy",
                _ => _lastUiState
            };

            if (string.IsNullOrWhiteSpace(_lastDocTitle) ||
                string.Equals(_lastDocTitle, "No document open", StringComparison.OrdinalIgnoreCase))
            {
                DocNameTextBlock.Text = ru ? "Документ не открыт" : "No document open";
            }
            else
            {
                DocNameTextBlock.Text = _lastDocTitle;
            }

            PipeStatusTextBlock.Text = _lastPipeStatus switch
            {
                "Waiting for client" => ru ? "Ожидание клиента" : "Waiting for client",
                "Client connected" => ru ? "Клиент подключён" : "Client connected",
                "Connected" => ru ? "Подключено" : "Connected",
                "Disconnected" => ru ? "Отключено" : "Disconnected",
                _ => _lastPipeStatus
            };
        }

        private void OnClearClick(object sender, RoutedEventArgs e)
        {
            _items.Clear();
        }

        private void OnSelectElementsClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is ActivityItemViewModel item)
            {
                if (item.AffectedElementIds.Count > 0)
                {
                    SelectElementsInRevit(item.AffectedElementIds);
                }
            }
        }

        private void OnItemDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (ActivityListBox.SelectedItem is ActivityItemViewModel item && item.AffectedElementIds.Count > 0)
            {
                SelectElementsInRevit(item.AffectedElementIds);
            }
        }

        private void SelectElementsInRevit(List<long> elementIds)
        {
            if (_uiApp?.ActiveUIDocument == null) return;

            try
            {
                var doc = _uiApp.ActiveUIDocument.Document;
                var list = new List<ElementId>();
                foreach (long id in elementIds)
                {
#if REVIT_2019 || REVIT_2020 || REVIT_2021 || REVIT_2022 || REVIT_2023
                    list.Add(new ElementId((int)id));
#else
                    list.Add(new ElementId(id));
#endif
                }

                _uiApp.ActiveUIDocument.Selection.SetElementIds(list);
            }
            catch
            {
                // Ignore selection error if elements were deleted
            }
        }

        public void DisposeWatcher()
        {
            try
            {
                if (_updateDebounceTimer != null)
                {
                    _updateDebounceTimer.Stop();
                    _updateDebounceTimer = null;
                }

                if (_updateStateWatcher != null)
                {
                    _updateStateWatcher.EnableRaisingEvents = false;
                    _updateStateWatcher.Dispose();
                    _updateStateWatcher = null;
                }
            }
            catch
            {
                // Ignore disposal errors
            }
        }

        private void InitializeUpdateWatching()
        {
            try
            {
                _updateDebounceTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(300)
                };
                _updateDebounceTimer.Tick += (s, e) =>
                {
                    _updateDebounceTimer?.Stop();
                    RefreshUpdateUi();
                };

                string rootDir = McpStorageContext.RootDirectory;
                _updateStateWatcher = new FileSystemWatcher(rootDir, "update-state.json")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false
                };

                FileSystemEventHandler onFsEvent = (s, e) => ScheduleUpdateUiRefresh();
                RenamedEventHandler onRenamed = (s, e) => ScheduleUpdateUiRefresh();
                _updateStateWatcher.Changed += onFsEvent;
                _updateStateWatcher.Created += onFsEvent;
                _updateStateWatcher.Deleted += onFsEvent;
                _updateStateWatcher.Renamed += onRenamed;
                _updateStateWatcher.EnableRaisingEvents = true;
            }
            catch
            {
                // Safe no-op in design mode or restricted environments
            }

            RefreshUpdateUi();
        }

        private void ScheduleUpdateUiRefresh()
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_updateDebounceTimer != null)
                    {
                        _updateDebounceTimer.Stop();
                        _updateDebounceTimer.Start();
                    }
                }));
            }
            catch
            {
                // Ignore if dispatcher is shutting down
            }
        }

        private void RefreshUpdateUi()
        {
            try
            {
                string rootDir = McpStorageContext.RootDirectory;
                UpdateConfig? config = UpdateStateStore.LoadConfig(UpdateStateStore.GetUpdaterConfigPath(rootDir));
                UpdateState state = UpdateStateStore.LoadState(UpdateStateStore.GetStateFilePath(rootDir));
                string currentVersion = ResolveCurrentVersion(config);
                string lang = UpdateLanguage.ResolveLanguage(state.PreferredLanguage);
                bool ru = lang == UpdateLanguage.Russian;

                ApplyActivityPaneLocalization(lang);

                AvailableUpdateInfo? available = GetValidAvailableUpdate(state, currentVersion);
                if (available != null)
                {
                    UpdateBannerTextBlock.Text = ru
                        ? $"Доступно обновление v{available.Version}"
                        : $"Update available: v{available.Version}";
                    UpdateBannerActionText.Text = ru ? "Обновить →" : "Update →";
                    UpdateBannerButton.ToolTip = ru
                        ? "Нажмите, чтобы просмотреть изменения и установить обновление"
                        : "Click to view release notes and install the update";
                    UpdateBannerButton.Visibility = System.Windows.Visibility.Visible;
                }
                else
                {
                    UpdateBannerButton.Visibility = System.Windows.Visibility.Collapsed;
                }

                bool hasUnreadApplied = state.LastAppliedUpdate != null &&
                                        !state.LastAppliedUpdate.SeenInPane &&
                                        string.Equals(state.LastAppliedUpdate.ToVersion, currentVersion, StringComparison.OrdinalIgnoreCase);

                VersionButton.Content = hasUnreadApplied ? $"v{currentVersion} ★" : $"v{currentVersion}";
                VersionButton.ToolTip = ru ? "Обновления и список изменений" : "Updates and release notes";
                VersionButton.Foreground = hasUnreadApplied
                    ? new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#4EC9B0"))
                    : new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#858585"));

                if (UpdatesPanel.Visibility == System.Windows.Visibility.Visible)
                {
                    PopulateUpdatesPanel(rootDir, config, state, currentVersion, available, lang);
                }
            }
            catch
            {
                // Never break pane rendering on state read errors
            }
        }

        private void PopulateUpdatesPanel(
            string rootDir,
            UpdateConfig? config,
            UpdateState state,
            string currentVersion,
            AvailableUpdateInfo? available,
            string lang)
        {
            _isPopulatingUpdatesPanel = true;
            try
            {
                bool ru = lang == UpdateLanguage.Russian;

                UpdatesPanelHeaderText.Text = ru ? "Обновления и история" : "Updates & What's New";
                BackFromUpdatesButton.Content = ru ? "← Назад" : "← Back";
                LanguageToggleButton.Content = ru ? "RU → EN" : "EN → RU";
                LanguageToggleButton.ToolTip = ru ? "Switch to English" : "Переключить на русский";

                CurrentVersionLabel.Text = ru
                    ? $"Установлено: v{currentVersion}"
                    : $"Installed: v{currentVersion}";

                if (state.LastCheckedUtc.HasValue)
                {
                    DateTime local = state.LastCheckedUtc.Value.ToLocalTime();
                    LastCheckedLabel.Text = ru
                        ? $"Последняя проверка: {local.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)}"
                        : $"Last checked: {local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";
                }
                else
                {
                    LastCheckedLabel.Text = ru
                        ? "Последняя проверка: не выполнялась"
                        : "Last checked: never";
                }

                CheckUpdatesButton.Content = ru ? "Проверить обновления" : "Check for updates";
                AutoCheckCheckBox.Content = ru
                    ? "Проверять обновления при запуске Revit"
                    : "Check for updates when Revit starts";
                AutoCheckCheckBox.IsChecked = state.AutoCheckEnabled;

                bool updaterExists = File.Exists(UpdateStateStore.GetUpdaterExePath(rootDir));
                CheckUpdatesButton.IsEnabled = updaterExists;
                UpdaterMissingNoteText.Text = ru
                    ? "Автообновление доступно при установке через официальный инсталлятор."
                    : "Automatic updates are available when installed via the official setup package.";
                UpdaterMissingNoteText.Visibility = updaterExists
                    ? System.Windows.Visibility.Collapsed
                    : System.Windows.Visibility.Visible;

                if (available != null && updaterExists)
                {
                    InstallUpdateButton.Content = ru
                        ? $"Обновить до v{available.Version}"
                        : $"Update to v{available.Version}";
                    InstallUpdateButton.Visibility = System.Windows.Visibility.Visible;
                }
                else
                {
                    InstallUpdateButton.Visibility = System.Windows.Visibility.Collapsed;
                }

                List<ReleaseEntry> appliedReleases = new List<ReleaseEntry>();
                string subtitle = ru
                    ? $"Установленная версия v{currentVersion}"
                    : $"Installed version v{currentVersion}";

                if (state.LastAppliedUpdate != null && state.LastAppliedUpdate.Releases != null && state.LastAppliedUpdate.Releases.Count > 0)
                {
                    appliedReleases = state.LastAppliedUpdate.Releases;
                    if (!string.IsNullOrWhiteSpace(state.LastAppliedUpdate.FromVersion) &&
                        !string.IsNullOrWhiteSpace(state.LastAppliedUpdate.ToVersion))
                    {
                        if (ru)
                        {
                            subtitle = appliedReleases.Count > 1
                                ? $"Последнее обновление: v{state.LastAppliedUpdate.FromVersion} → v{state.LastAppliedUpdate.ToVersion} ({appliedReleases.Count} верс.)"
                                : $"Последнее обновление: v{state.LastAppliedUpdate.FromVersion} → v{state.LastAppliedUpdate.ToVersion}";
                        }
                        else
                        {
                            subtitle = appliedReleases.Count > 1
                                ? $"Last update: v{state.LastAppliedUpdate.FromVersion} → v{state.LastAppliedUpdate.ToVersion} ({appliedReleases.Count} releases)"
                                : $"Last update: v{state.LastAppliedUpdate.FromVersion} → v{state.LastAppliedUpdate.ToVersion}";
                        }
                    }
                }
                else if (config?.RecentReleases != null && config.RecentReleases.Count > 0)
                {
                    appliedReleases = ReleaseNotesSelector.SelectRange(config.RecentReleases, null, currentVersion);
                }

                List<ReleaseEntry> fullHistory = config?.RecentReleases ?? new List<ReleaseEntry>();
                bool hasMoreHistory = fullHistory.Count > appliedReleases.Count;

                ShowAllHistoryButton.Visibility = hasMoreHistory
                    ? System.Windows.Visibility.Visible
                    : System.Windows.Visibility.Collapsed;
                if (ru)
                {
                    ShowAllHistoryButton.Content = _showFullHistory ? "Скрыть старые версии" : "Показать всю историю";
                }
                else
                {
                    ShowAllHistoryButton.Content = _showFullHistory ? "Hide older versions" : "Show full history";
                }

                List<ReleaseEntry> displayedRaw = (_showFullHistory && fullHistory.Count > 0) ? fullHistory : appliedReleases;
                WhatsNewSubtitleText.Text = (_showFullHistory && fullHistory.Count > 0)
                    ? (ru ? $"История версий ({fullHistory.Count})" : $"Release history ({fullHistory.Count})")
                    : subtitle;

                NoChangelogText.Text = ru
                    ? "Информация об изменениях появится после следующего обновления."
                    : "Release notes will appear here after the next update.";

                var localizedItems = UpdateLanguage.ToLocalizedItems(displayedRaw, lang);
                WhatsNewItemsControl.ItemsSource = localizedItems;
                NoChangelogText.Visibility = localizedItems.Count == 0
                    ? System.Windows.Visibility.Visible
                    : System.Windows.Visibility.Collapsed;
            }
            finally
            {
                _isPopulatingUpdatesPanel = false;
            }
        }

        private static AvailableUpdateInfo? GetValidAvailableUpdate(UpdateState state, string currentVersion)
        {
            var avail = state.AvailableUpdate;
            if (avail == null) return null;

            if (!SemVersion.TryParse(avail.Version, out var availVer) || availVer == null)
                return null;

            if (!SemVersion.TryParse(currentVersion, out var curVer) || curVer == null)
                return null;

            if (availVer <= curVer)
                return null;

            if (!string.IsNullOrWhiteSpace(state.SkippedVersion) &&
                SemVersion.TryParse(state.SkippedVersion, out var skipVer) &&
                skipVer != null &&
                availVer == skipVer)
            {
                return null;
            }

            return avail;
        }

        private static string ResolveCurrentVersion(UpdateConfig? config)
        {
            if (config != null && !string.IsNullOrWhiteSpace(config.Version))
                return config.Version.Trim();

            var asm = typeof(AgentActivityDockablePane).Assembly;
            var infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (infoAttr != null && !string.IsNullOrWhiteSpace(infoAttr.InformationalVersion))
            {
                string v = infoAttr.InformationalVersion;
                int plus = v.IndexOf('+');
                return plus > 0 ? v.Substring(0, plus) : v;
            }

            return asm.GetName().Version?.ToString(3) ?? "1.0.0";
        }

        private void OnUpdateBannerClick(object sender, RoutedEventArgs e)
        {
            LaunchUpdater("--install");
        }

        private void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
        {
            LaunchUpdater("--manual");
        }

        private static void LaunchUpdater(string arguments)
        {
            try
            {
                string updaterExe = UpdateStateStore.GetUpdaterExePath(McpStorageContext.RootDirectory);
                if (!File.Exists(updaterExe))
                    return;

                Process.Start(new ProcessStartInfo
                {
                    FileName = updaterExe,
                    Arguments = arguments,
                    UseShellExecute = false
                });
            }
            catch
            {
                // Ignore updater launch failures
            }
        }

        private void OnVersionButtonClick(object sender, RoutedEventArgs e)
        {
            bool opening = UpdatesPanel.Visibility != System.Windows.Visibility.Visible;
            if (opening)
            {
                _showFullHistory = false;
                ActivityListBox.Visibility = System.Windows.Visibility.Collapsed;
                UpdatesPanel.Visibility = System.Windows.Visibility.Visible;

                try
                {
                    string rootDir = McpStorageContext.RootDirectory;
                    string statePath = UpdateStateStore.GetStateFilePath(rootDir);
                    UpdateState state = UpdateStateStore.LoadState(statePath);
                    if (state.LastAppliedUpdate != null && !state.LastAppliedUpdate.SeenInPane)
                    {
                        state.LastAppliedUpdate.SeenInPane = true;
                        UpdateStateStore.SaveState(statePath, state);
                    }
                }
                catch
                {
                    // Ignore state save failure
                }

                RefreshUpdateUi();
            }
            else
            {
                UpdatesPanel.Visibility = System.Windows.Visibility.Collapsed;
                ActivityListBox.Visibility = System.Windows.Visibility.Visible;
            }
        }

        private void OnBackFromUpdatesClick(object sender, RoutedEventArgs e)
        {
            UpdatesPanel.Visibility = System.Windows.Visibility.Collapsed;
            ActivityListBox.Visibility = System.Windows.Visibility.Visible;
        }

        private void OnAutoCheckChanged(object sender, RoutedEventArgs e)
        {
            if (_isPopulatingUpdatesPanel) return;

            try
            {
                string statePath = UpdateStateStore.GetStateFilePath(McpStorageContext.RootDirectory);
                UpdateState state = UpdateStateStore.LoadState(statePath);
                state.AutoCheckEnabled = AutoCheckCheckBox.IsChecked == true;
                UpdateStateStore.SaveState(statePath, state);
            }
            catch
            {
                // Ignore save errors
            }
        }

        private void OnToggleFullHistoryClick(object sender, RoutedEventArgs e)
        {
            _showFullHistory = !_showFullHistory;
            RefreshUpdateUi();
        }

        private void OnLanguageToggleClick(object sender, RoutedEventArgs e)
        {
            try
            {
                string statePath = UpdateStateStore.GetStateFilePath(McpStorageContext.RootDirectory);
                UpdateState state = UpdateStateStore.LoadState(statePath);
                string current = UpdateLanguage.ResolveLanguage(state.PreferredLanguage);
                state.PreferredLanguage = UpdateLanguage.Toggle(current);
                UpdateStateStore.SaveState(statePath, state);
            }
            catch
            {
                // Ignore save errors
            }

            RefreshUpdateUi();
        }
    }

    public class ActivityItemViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        private string _status = "Running";
        private double _durationMs;
        private List<long> _affectedElementIds = new List<long>();
        private string? _errorMessage;
        private string _summary = string.Empty;
        private string _agentName = "Agent";
        private bool _isRussian;

        public ActivityItemViewModel(string language = UpdateLanguage.English)
        {
            _isRussian = UpdateLanguage.Normalize(language) == UpdateLanguage.Russian;
        }

        public void SetLanguage(string language)
        {
            bool next = UpdateLanguage.Normalize(language) == UpdateLanguage.Russian;
            if (_isRussian == next) return;
            _isRussian = next;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(DurationText));
            OnPropertyChanged(nameof(ElementCountText));
            OnPropertyChanged(nameof(ButtonSelectText));
            OnPropertyChanged(nameof(ButtonSelectToolTip));
        }

        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public string AgentName
        {
            get => _agentName;
            set { _agentName = value; OnPropertyChanged(); }
        }

        public string Summary
        {
            get => _summary;
            set { _summary = value; OnPropertyChanged(); }
        }

        public string Status
        {
            get => _status;
            set
            {
                if (_status != value)
                {
                    _status = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(StatusText));
                    OnPropertyChanged(nameof(StatusColor));
                    OnPropertyChanged(nameof(IsRunning));
                }
            }
        }

        public DateTime Timestamp { get; set; } = DateTime.Now;

        public double DurationMs
        {
            get => _durationMs;
            set
            {
                _durationMs = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DurationText));
                OnPropertyChanged(nameof(HasDurationVisibility));
            }
        }

        public List<long> AffectedElementIds
        {
            get => _affectedElementIds;
            set
            {
                _affectedElementIds = value ?? new List<long>();
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasElementsVisibility));
                OnPropertyChanged(nameof(ElementCountText));
                OnPropertyChanged(nameof(ButtonSelectText));
            }
        }

        public string? ErrorMessage
        {
            get => _errorMessage;
            set
            {
                _errorMessage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasErrorVisibility));
            }
        }

        public string TimestampText => Timestamp.ToString("HH:mm:ss");

        public string DurationText => DurationMs > 0
            ? (_isRussian ? $"⚡ {DurationMs:N0} мс" : $"⚡ {DurationMs:N0} ms")
            : string.Empty;
        public System.Windows.Visibility HasDurationVisibility => DurationMs > 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public bool IsRunning => Status == "Running";

        public string StatusText => Status switch
        {
            "Success" => _isRussian ? "✅ Готово" : "✅ Done",
            "Error" => _isRussian ? "❌ Ошибка" : "❌ Error",
            "Running" => _isRussian ? "⏳ Выполняется..." : "⏳ Running...",
            _ => Status
        };

        public Brush StatusColor => Status switch
        {
            "Success" => new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#4EC9B0")),
            "Error" => new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F44747")),
            "Running" => new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#CE9178")),
            _ => Brushes.Gray
        };

        public System.Windows.Visibility HasElementsVisibility => AffectedElementIds.Count > 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        public string ElementCountText => _isRussian
            ? $"{AffectedElementIds.Count} элем."
            : $"{AffectedElementIds.Count} items";
        public string ButtonSelectText => _isRussian
            ? $"🎯 Выбрать ({AffectedElementIds.Count})"
            : $"🎯 Select ({AffectedElementIds.Count})";
        public string ButtonSelectToolTip => _isRussian
            ? "Нажмите, чтобы выделить элементы в Revit"
            : "Click to select these elements";

        public System.Windows.Visibility HasErrorVisibility => !string.IsNullOrEmpty(ErrorMessage) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

}
