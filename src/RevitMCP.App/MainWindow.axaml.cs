using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Win32;
using RevitMCP.App.Services;
using RevitMCP.App.Updates;
using RevitMCP.Shared;
using RevitMCP.Shared.Activity;
using ActivityEvent = RevitMCP.Shared.Activity.ActivityEvent;
using RevitMCP.Shared.Session;
using RevitMCP.Shared.Setup;
using RevitMCP.Shared.Updates;

namespace RevitMCP.App
{
    public partial class MainWindow : Window
    {
        private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

        private readonly App _app;
        private readonly ActivityFeedStore _activityStore = new();
        private readonly List<ActivityEvent> _activities = new();
        private readonly Dictionary<string, (ProgressBar Bar, TextBlock BadgeText, TextBlock ProgressLabel)> _liveCardHandles = new(StringComparer.Ordinal);
        private ComboBox? _projectCombo;
        private string _lastProjectSelectorSignature = string.Empty;
        private readonly DispatcherTimer _sessionPollTimer;
        private readonly DispatcherTimer _snackbarTimer;
        private readonly DispatcherTimer _periodicUpdateTimer;

        private string _lang = "ru";
        private string _activeTab = "activity";
        private string _activityFilter = "all";
        private string? _selectedProjectKey;
        private bool _minimizeToTray = true;
        private bool _suppressSwitchEvents;
        private bool _isUpdateBusy;
        private bool _showFullChangelog;
        private bool _showNotInstalledClients;
        private string? _readyAutoInstallPath;
        private string? _readyAutoInstallVersion;
        private bool _autoInstallTriggered;
        private DateTime? _noRevitSinceUtc;
        private List<RevitSessionInfo> _sessions = new();
        private string _lastActiveProjectsSignature = string.Empty;

        public string CurrentLanguage => _lang;

        public MainWindow() : this((App)Application.Current!)
        {
        }

        public MainWindow(App app)
        {
            _app = app;
            InitializeComponent();
            InitializeVirtualizedLists();

            LoadInitialPreferences();
            ApplyLocalization();
            LoadActivityHistory();
            RefreshSessions();
            RefreshClientsGrid();
            RefreshUpdatesPage();
            RefreshSettingsPage();

            _sessionPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _sessionPollTimer.Tick += (_, _) => RefreshSessions();
            _sessionPollTimer.Start();

            _snackbarTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
            _snackbarTimer.Tick += (_, _) =>
            {
                _snackbarTimer.Stop();
                SnackbarBorder.IsVisible = false;
            };

            _periodicUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(12) };
            _periodicUpdateTimer.Tick += (_, _) => _ = RunScheduledUpdateCheckIfDueAsync();
            _periodicUpdateTimer.Start();

            if (Program.LaunchOptions.PostInstallNotify)
            {
                string ver = ResolveAppVersion();
                UpdateNotifier.ShowToast(
                    AppStrings.Format("Updates.ToastUpdatedTitle", _lang, ver),
                    AppStrings.Get("Updates.ToastUpdatedBody", _lang));
            }
            else if (!Program.LaunchOptions.AutoCheckUpdates && !Program.LaunchOptions.AutoInstallUpdate)
            {
                _ = Task.Delay(TimeSpan.FromSeconds(15))
                    .ContinueWith(_ => Dispatcher.UIThread.Post(() => _ = RunScheduledUpdateCheckIfDueAsync()));
            }

            Closing += OnWindowClosing;
            PropertyChanged += OnWindowPropertyChanged;
        }

        private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == WindowStateProperty)
            {
                bool isMax = WindowState == WindowState.Maximized;
                Padding = isMax ? OffScreenMargin : new Thickness(0);
                MaximizeIconPath.Data = Geometry.Parse(isMax
                    ? "M 2.5,0.5 L 9.5,0.5 L 9.5,7.5 M 0.5,2.5 L 7.5,2.5 L 7.5,9.5 L 0.5,9.5 Z"
                    : "M 0.5,0.5 L 9.5,0.5 L 9.5,9.5 L 0.5,9.5 Z");
            }
        }

        private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                BeginMoveDrag(e);
            }
        }

        private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
        {
            ToggleMaximize();
        }

        private void OnMinimizeWindowClick(object? sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void OnMaximizeWindowClick(object? sender, RoutedEventArgs e)
        {
            ToggleMaximize();
        }

        private void ToggleMaximize()
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        private void OnCloseWindowClick(object? sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
        {
            // Only minimize to tray when the user clicks the window close button;
            // allow installer / OS shutdown / Restart Manager to terminate cleanly.
            if (!_app.IsExplicitExit &&
                _minimizeToTray &&
                e.CloseReason == WindowCloseReason.WindowClosing)
            {
                e.Cancel = true;
                Hide();
            }
        }

        public void SwitchTab(string tab)
        {
            _activeTab = tab.ToLowerInvariant() switch
            {
                "clients" => "clients",
                "updates" => "updates",
                "settings" => "settings",
                _ => "activity"
            };

            PageActivity.IsVisible = _activeTab == "activity";
            PageClients.IsVisible = _activeTab == "clients";
            PageUpdates.IsVisible = _activeTab == "updates";
            PageSettings.IsVisible = _activeTab == "settings";

            SetNavActive(NavActivityBtn, _activeTab == "activity");
            SetNavActive(NavClientsBtn, _activeTab == "clients");
            SetNavActive(NavUpdatesBtn, _activeTab == "updates");
            SetNavActive(NavSettingsBtn, _activeTab == "settings");

            if (_activeTab == "clients") RefreshClientsGrid();
            else if (_activeTab == "updates") RefreshUpdatesPage();
            else if (_activeTab == "settings") RefreshSettingsPage();
            else RenderActivityList();
        }

        public void SetSessionFilter(int pid)
        {
            RefreshSessions();
            RevitSessionInfo? match = _sessions.FirstOrDefault(s => s.ProcessId == pid);
            string? key = ResolveProjectKey(match?.ActiveDocumentKey, match?.ActiveDocumentTitle);
            if (!string.IsNullOrEmpty(key))
            {
                _selectedProjectKey = key;
                RefreshProjectChips();
            TryTriggerDeferredAutoInstall();
                RenderActivityList();
            }
        }

        public void PushLiveActivity(ActivityEvent ev)
        {
            int existingIdx = _activities.FindIndex(a => string.Equals(a.Id, ev.Id, StringComparison.Ordinal));
            bool wasRunning = existingIdx >= 0 &&
                string.Equals(_activities[existingIdx].Status, ActivityStatuses.Running, StringComparison.OrdinalIgnoreCase);

            if (existingIdx >= 0)
            {
                _activities[existingIdx] = ev;
            }
            else
            {
                _activities.Insert(0, ev);
                if (_activities.Count > 250)
                {
                    _activities.RemoveAt(_activities.Count - 1);
                }
            }

            if (_activeTab == "activity")
            {
                // In-place update for running progress ticks so indeterminate animations and scroll don't flicker.
                if (wasRunning &&
                    string.Equals(ev.Status, ActivityStatuses.Running, StringComparison.OrdinalIgnoreCase) &&
                    _liveCardHandles.TryGetValue(ev.Id, out var handle))
                {
                    UpdateLiveCardProgress(handle.Bar, handle.BadgeText, handle.ProgressLabel, ev);
                    return;
                }

                RefreshProjectChips();
                TryTriggerDeferredAutoInstall();
                RenderActivityList();
            }
        }

        private void LoadInitialPreferences()
        {
            try
            {
                string statePath = UpdateStateStore.GetStateFilePath(McpStorageContext.RootDirectory);
                UpdateState state = UpdateStateStore.LoadState(statePath);
                _lang = UpdateLanguage.ResolveLanguage(state.PreferredLanguage);
            }
            catch
            {
                _lang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase)
                    ? "ru"
                    : "en";
            }

            string version = ResolveAppVersion();
            SidebarVersionText.Text = $"v{version}";
        }

        private void ApplyLocalization()
        {
            NavActivityText.Text = AppStrings.Get("Nav.Activity", _lang);
            NavClientsText.Text = AppStrings.Get("Nav.Clients", _lang);
            NavUpdatesText.Text = AppStrings.Get("Nav.Updates", _lang);
            NavSettingsText.Text = AppStrings.Get("Nav.Settings", _lang);

            ActivityTitleText.Text = AppStrings.Get("Activity.Title", _lang);
            ActivitySubtitleText.Text = AppStrings.Get("Activity.Subtitle", _lang);
            UpdateClearButtonLabel();
            FilterAllBtn.Content = AppStrings.Get("Activity.FilterAll", _lang);
            FilterRunningBtn.Content = AppStrings.Get("Activity.FilterRunning", _lang);
            FilterErrorsBtn.Content = AppStrings.Get("Activity.FilterErrors", _lang);

            ClientsTitleText.Text = AppStrings.Get("Clients.Title", _lang);
            ClientsSubtitleText.Text = AppStrings.Get("Clients.Subtitle", _lang);
            RefreshClientsBtn.Content = AppStrings.Get("Clients.Refresh", _lang);
            ConnectDetectedBtn.Content = AppStrings.Get("Clients.ConnectFound", _lang);

            UpdatesTitleText.Text = AppStrings.Get("Updates.Title", _lang);
            UpdatesSubtitleText.Text = AppStrings.Get("Updates.Subtitle", _lang);
            CheckUpdatesBtn.Content = AppStrings.Get("Updates.CheckBtn", _lang);
            SkipUpdateBtn.Content = AppStrings.Get("Updates.SkipBtn", _lang);
            OpenReleasesBtn.Content = AppStrings.Get("Updates.OpenReleases", _lang);

            SettingsTitleText.Text = AppStrings.Get("Settings.Title", _lang);
            SettingsSubtitleText.Text = AppStrings.Get("Settings.Subtitle", _lang);
            SettingsLangLabel.Text = AppStrings.Get("Settings.Language", _lang);
            SettingsProfileLabel.Text = AppStrings.Get("Settings.Profile", _lang);
            SettingsMinimizeTrayLabel.Text = AppStrings.Get("Settings.MinimizeToTray", _lang);
            SettingsAutostartLabel.Text = AppStrings.Get("Settings.StartWithWindows", _lang);
            SettingsAutoCheckLabel.Text = AppStrings.Get("Settings.AutoCheckUpdates", _lang);
            SettingsAutoInstallLabel.Text = AppStrings.Get("Settings.AutoInstallUpdates", _lang);
            SettingsCacheTitle.Text = AppStrings.Get("Settings.CacheTitle", _lang);
            ClearCacheBtn.Content = AppStrings.Get("Settings.CacheClear", _lang);

            _app.UpdateTrayLocalization(_lang);
        }

        public void RemoveProjectActivity(string projectKey)
        {
            if (string.IsNullOrWhiteSpace(projectKey)) return;

            int removed = _activities.RemoveAll(a => string.Equals(
                ResolveProjectKey(a.DocumentKey, a.DocumentTitle),
                projectKey,
                StringComparison.OrdinalIgnoreCase));
            _activityStore.RemoveByProject(projectKey);

            if (string.Equals(_selectedProjectKey, projectKey, StringComparison.OrdinalIgnoreCase))
            {
                _selectedProjectKey = null;
            }

            if (removed > 0 || _activeTab == "activity")
            {
                RefreshProjectChips();
            TryTriggerDeferredAutoInstall();
                RenderActivityList();
            }
        }

        private void LoadActivityHistory()
        {
            _activities.Clear();
            List<RevitSessionInfo> liveSessions = SessionRegistry.GetActiveSessions();
            var alivePids = new HashSet<int>(liveSessions.Select(s => s.ProcessId));
            _activityStore.PruneToProcesses(alivePids);

            if (alivePids.Count == 0)
            {
                RenderActivityList();
                return;
            }

            List<ActivityEvent> loaded = _activityStore.ReadRecent(200);
            loaded.Reverse(); // newest first
            _activities.AddRange(loaded.Where(e => e.ProcessId.HasValue && alivePids.Contains(e.ProcessId.Value)));
            RenderActivityList();
        }

        private void RefreshSessions()
        {
            _sessions = SessionRegistry.GetActiveSessions();
            var alivePids = new HashSet<int>(_sessions.Select(s => s.ProcessId));

            int pruned = _activities.RemoveAll(a => !a.ProcessId.HasValue || !alivePids.Contains(a.ProcessId.Value));
            if (pruned > 0)
            {
                _activityStore.PruneToProcesses(alivePids);
                if (_activeTab == "activity")
                {
                    RenderActivityList();
                }
            }

            int count = _sessions.Count;
            if (count == 0)
            {
                SidebarRevitDot.Fill = Brush("MdOnSurfaceMuted");
                SidebarRevitStatusText.Text = AppStrings.Get("Status.NoRevit", _lang);
                ToolTip.SetTip(SidebarRevitStatusBorder, AppStrings.Get("Activity.NoRevitHint", _lang));
                _app.UpdateTrayTooltip("Revit MCP — " + AppStrings.Get("Status.NoRevit", _lang));
            }
            else
            {
                SidebarRevitDot.Fill = Brush("MdSuccess");
                string txt = count == 1
                    ? AppStrings.Get("Status.OneRevit", _lang)
                    : AppStrings.Format("Status.ManyRevit", _lang, count);
                SidebarRevitStatusText.Text = txt;
                string detailTip = string.Join("\n", _sessions.Select(s =>
                {
                    string doc = string.IsNullOrWhiteSpace(s.ActiveDocumentTitle) ? "No document" : s.ActiveDocumentTitle!;
                    return $"Revit {s.RevitVersion} · {doc} ({s.UiState}, PID {s.ProcessId})";
                }));
                ToolTip.SetTip(SidebarRevitStatusBorder, detailTip);
                _app.UpdateTrayTooltip($"Revit MCP — {txt}");
            }

            RefreshProjectChips();
            TryTriggerDeferredAutoInstall();

            string sig = string.Join("|", _sessions
                .Select(s => $"{s.ProcessId}:{ResolveProjectKey(s.ActiveDocumentKey, s.ActiveDocumentTitle)}")
                .OrderBy(x => x, StringComparer.Ordinal));
            if (!string.Equals(sig, _lastActiveProjectsSignature, StringComparison.Ordinal))
            {
                _lastActiveProjectsSignature = sig;
                if (_activeTab == "activity")
                {
                    RenderActivityList();
                }
            }
        }

        private void RefreshProjectChips()
        {
            if (_projectCombo != null && _projectCombo.IsDropDownOpen)
            {
                return;
            }

            // Build lookup of currently active Revit sessions by DocumentKey for live status dots.
            var activeByKey = new Dictionary<string, RevitSessionInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (RevitSessionInfo s in _sessions)
            {
                string? key = ResolveProjectKey(s.ActiveDocumentKey, s.ActiveDocumentTitle);
                if (!string.IsNullOrEmpty(key) && !activeByKey.ContainsKey(key!))
                {
                    activeByKey[key!] = s;
                }
            }

            // Show chips ONLY for projects that actually have activity records.
            var projects = new Dictionary<string, (string Title, string? Version, string? UiState, bool IsActive)>(StringComparer.OrdinalIgnoreCase);
            foreach (ActivityEvent ev in _activities)
            {
                foreach (var docRef in GetEventDocuments(ev))
                {
                    string? key = ResolveProjectKey(docRef.DocumentKey, docRef.DocumentTitle);
                    if (string.IsNullOrEmpty(key) || projects.ContainsKey(key!)) continue;

                    string title = string.IsNullOrWhiteSpace(docRef.DocumentTitle) ? key! : docRef.DocumentTitle!;
                    if (activeByKey.TryGetValue(key!, out RevitSessionInfo? activeSession))
                    {
                        projects[key!] = (title, activeSession.RevitVersion ?? ev.RevitVersion, activeSession.UiState, true);
                    }
                    else
                    {
                        projects[key!] = (title, ev.RevitVersion, null, false);
                    }
                }
            }

            if (projects.Count == 0)
            {
                _selectedProjectKey = null;
                _projectCombo = null;
                _lastProjectSelectorSignature = string.Empty;
                SessionsChipsPanel.Children.Clear();
                SessionsChipsPanel.IsVisible = false;
                UpdateClearButtonLabel();
                return;
            }

            SessionsChipsPanel.IsVisible = true;
            if (_selectedProjectKey != null && !projects.ContainsKey(_selectedProjectKey))
            {
                _selectedProjectKey = null;
            }
            UpdateClearButtonLabel();

            var orderedProjects = projects
                .OrderByDescending(kv => kv.Value.IsActive)
                .ThenBy(kv => kv.Value.Title, NaturalStringComparer.Instance)
                .ToList();

            string BuildSignature(string? selectedKey) =>
                $"{_lang}|{selectedKey ?? ""}|" + string.Join(";", orderedProjects.Select(kv =>
                    $"{kv.Key}|{kv.Value.Title}|{kv.Value.Version}|{kv.Value.UiState}|{kv.Value.IsActive}"));

            string signature = BuildSignature(_selectedProjectKey);
            if (string.Equals(signature, _lastProjectSelectorSignature, StringComparison.Ordinal))
            {
                return;
            }

            _lastProjectSelectorSignature = signature;
            SessionsChipsPanel.Children.Clear();
            _projectCombo = null;

            if (orderedProjects.Count > 3)
            {
                var combo = new ComboBox
                {
                    MinWidth = 260,
                    MaxDropDownHeight = 320,
                    Margin = new Thickness(0, 0, 0, 4)
                };
                combo.Classes.Add("md-select");

                var allItem = new ComboBoxItem
                {
                    Tag = null,
                    Content = new TextBlock
                    {
                        Text = $"{AppStrings.Get("Activity.AllProjects", _lang)} ({orderedProjects.Count})",
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                combo.Items.Add(allItem);

                int selectedIdx = 0;
                for (int i = 0; i < orderedProjects.Count; i++)
                {
                    string projectKey = orderedProjects[i].Key;
                    var info = orderedProjects[i].Value;

                    var row = BuildProjectLabelContent(info.Title, info.Version, info.UiState, info.IsActive);
                    var item = new ComboBoxItem
                    {
                        Tag = projectKey,
                        Content = row
                    };
                    combo.Items.Add(item);

                    if (string.Equals(_selectedProjectKey, projectKey, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i + 1;
                    }
                }

                combo.SelectedIndex = selectedIdx;
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedItem is ComboBoxItem sel)
                    {
                        string? nextKey = sel.Tag as string;
                        if (!string.Equals(_selectedProjectKey, nextKey, StringComparison.OrdinalIgnoreCase))
                        {
                            _selectedProjectKey = nextKey;
                            _lastProjectSelectorSignature = BuildSignature(_selectedProjectKey);
                            UpdateClearButtonLabel();
                            RenderActivityList();
                        }
                    }
                };

                _projectCombo = combo;
                SessionsChipsPanel.Children.Add(combo);
                return;
            }

            var allBtn = new Button
            {
                Content = AppStrings.Get("Activity.AllProjects", _lang),
                Margin = new Thickness(0, 0, 8, 6)
            };
            allBtn.Classes.Add("md-chip");
            if (_selectedProjectKey == null) allBtn.Classes.Add("selected");
            allBtn.Click += (_, _) =>
            {
                _selectedProjectKey = null;
                RefreshProjectChips();
                TryTriggerDeferredAutoInstall();
                RenderActivityList();
            };
            SessionsChipsPanel.Children.Add(allBtn);

            foreach (var kv in orderedProjects)
            {
                string projectKey = kv.Key;
                var info = kv.Value;

                var chipContent = BuildProjectLabelContent(info.Title, info.Version, info.UiState, info.IsActive);

                var chipBtn = new Button
                {
                    Content = chipContent,
                    Margin = new Thickness(0, 0, 8, 6)
                };
                chipBtn.Classes.Add("md-chip");
                if (string.Equals(_selectedProjectKey, projectKey, StringComparison.OrdinalIgnoreCase))
                {
                    chipBtn.Classes.Add("selected");
                }
                chipBtn.Click += (_, _) =>
                {
                    _selectedProjectKey = string.Equals(_selectedProjectKey, projectKey, StringComparison.OrdinalIgnoreCase)
                        ? null
                        : projectKey;
                    RefreshProjectChips();
                    TryTriggerDeferredAutoInstall();
                    RenderActivityList();
                };
                SessionsChipsPanel.Children.Add(chipBtn);
            }
        }

        private StackPanel BuildProjectLabelContent(string title, string? version, string? uiState, bool isActive)
        {
            IBrush dotColor;
            if (!isActive)
            {
                dotColor = Brush("MdOnSurfaceMuted");
            }
            else
            {
                dotColor = uiState switch
                {
                    RevitUiStates.Ready => Brush("MdSuccess"),
                    RevitUiStates.InSketchMode or RevitUiStates.Processing => Brush("MdWarning"),
                    _ => Brush("MdError")
                };
            }

            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            content.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = dotColor, VerticalAlignment = VerticalAlignment.Center });
            string label = string.IsNullOrWhiteSpace(version) ? title : $"{title} · R{version}";
            content.Children.Add(new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12
            });
            return content;
        }

        private sealed class NaturalStringComparer : IComparer<string>
        {
            public static readonly NaturalStringComparer Instance = new();

            public int Compare(string? x, string? y)
            {
                if (ReferenceEquals(x, y)) return 0;
                if (x == null) return -1;
                if (y == null) return 1;

                int ix = 0, iy = 0;
                while (ix < x.Length && iy < y.Length)
                {
                    if (char.IsDigit(x[ix]) && char.IsDigit(y[iy]))
                    {
                        int sx = ix;
                        while (ix < x.Length && char.IsDigit(x[ix])) ix++;
                        int sy = iy;
                        while (iy < y.Length && char.IsDigit(y[iy])) iy++;

                        string nx = x.Substring(sx, ix - sx).TrimStart('0');
                        string ny = y.Substring(sy, iy - sy).TrimStart('0');
                        int cmp = nx.Length.CompareTo(ny.Length);
                        if (cmp == 0) cmp = string.CompareOrdinal(nx, ny);
                        if (cmp != 0) return cmp;
                    }
                    else
                    {
                        char cx = char.ToUpperInvariant(x[ix]);
                        char cy = char.ToUpperInvariant(y[iy]);
                        int cmp = cx.CompareTo(cy);
                        if (cmp != 0) return cmp;
                        ix++;
                        iy++;
                    }
                }

                return x.Length.CompareTo(y.Length);
            }
        }

        private static string? ResolveProjectKey(string? docKey, string? docTitle)
        {
            if (!string.IsNullOrWhiteSpace(docKey)) return docKey!.Trim();
            if (!string.IsNullOrWhiteSpace(docTitle)) return "title:" + docTitle!.Trim();
            return null;
        }

        private static List<ActivityDocumentRef> GetEventDocuments(ActivityEvent ev)
        {
            if (ev.AffectedDocuments != null && ev.AffectedDocuments.Count > 0)
            {
                return ev.AffectedDocuments;
            }

            if (!string.IsNullOrWhiteSpace(ev.DocumentKey) || !string.IsNullOrWhiteSpace(ev.DocumentTitle))
            {
                return new List<ActivityDocumentRef>
                {
                    new ActivityDocumentRef
                    {
                        DocumentKey = ev.DocumentKey,
                        DocumentTitle = ev.DocumentTitle
                    }
                };
            }

            return new List<ActivityDocumentRef>();
        }

        private static bool EventMatchesProject(ActivityEvent ev, string projectKey)
        {
            foreach (var docRef in GetEventDocuments(ev))
            {
                if (string.Equals(ResolveProjectKey(docRef.DocumentKey, docRef.DocumentTitle), projectKey, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private void UpdateLiveCardProgress(ProgressBar bar, TextBlock badgeText, TextBlock progressLabel, ActivityEvent ev)
        {
            if (ev.Progress.HasValue)
            {
                double pct = Math.Clamp(ev.Progress.Value * 100.0, 0.0, 100.0);
                bar.IsIndeterminate = false;
                bar.Value = pct;
                badgeText.Text = $"{AppStrings.Get("Activity.StatusRunning", _lang)} · {(int)Math.Round(pct)}%";
            }
            else
            {
                bar.IsIndeterminate = true;
                badgeText.Text = AppStrings.Get("Activity.StatusRunning", _lang);
            }

            bool hasText = !string.IsNullOrWhiteSpace(ev.ProgressText);
            progressLabel.IsVisible = hasText;
            if (hasText)
            {
                progressLabel.Text = ev.ProgressText!;
            }
        }

        private void InitializeVirtualizedLists()
        {
            ActivityListBox.ItemTemplate = new FuncDataTemplate<ActivityEvent>(
                (ev, _) => ev == null ? new Border() : BuildActivityCard(ev),
                supportsRecycling: false);

            ClientsListBox.ItemTemplate = new FuncDataTemplate<object>(
                (row, _) => BuildClientListRow(row),
                supportsRecycling: false);

            ReleaseNotesListBox.ItemTemplate = new FuncDataTemplate<object>(
                (row, _) => BuildChangelogRow(row),
                supportsRecycling: false);
        }

        private void RenderActivityList()
        {
            _liveCardHandles.Clear();

            IEnumerable<ActivityEvent> filtered = _activities;
            if (!string.IsNullOrEmpty(_selectedProjectKey))
            {
                string selectedKey = _selectedProjectKey!;
                filtered = filtered.Where(a => EventMatchesProject(a, selectedKey));
            }

            if (_activityFilter == "running")
            {
                filtered = filtered.Where(a => string.Equals(a.Status, ActivityStatuses.Running, StringComparison.OrdinalIgnoreCase));
            }
            else if (_activityFilter == "errors")
            {
                filtered = filtered.Where(a => string.Equals(a.Status, ActivityStatuses.Error, StringComparison.OrdinalIgnoreCase));
            }

            List<ActivityEvent> list = filtered.ToList();
            ActivityEmptyCard.IsVisible = list.Count == 0;
            ActivityEmptyText.Text = AppStrings.Get("Activity.Empty", _lang);
            ActivityListBox.IsVisible = list.Count > 0;
            ActivityListBox.ItemsSource = list;
        }

        private Control BuildActivityCard(ActivityEvent ev)
        {
            bool isRunning = string.Equals(ev.Status, ActivityStatuses.Running, StringComparison.OrdinalIgnoreCase);
            var (statusText, statusFg, statusBg) = ev.Status switch
            {
                ActivityStatuses.Running => (AppStrings.Get("Activity.StatusRunning", _lang), Brush("MdWarning"), Brush("MdWarningBg")),
                ActivityStatuses.Error => (AppStrings.Get("Activity.StatusError", _lang), Brush("MdError"), Brush("MdErrorBg")),
                _ => (AppStrings.Get("Activity.StatusDone", _lang), Brush("MdSuccess"), Brush("MdSuccessBg"))
            };

            if (isRunning && ev.Progress.HasValue)
            {
                int pct = (int)Math.Round(Math.Clamp(ev.Progress.Value * 100.0, 0.0, 100.0));
                statusText = $"{statusText} · {pct}%";
            }

            var root = new StackPanel { Spacing = 8 };

            // Top meta row
            var topGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            meta.Children.Add(new TextBlock { Text = ev.AgentName, FontWeight = FontWeight.SemiBold, Foreground = Brush("MdPrimary"), FontSize = 12 });
            meta.Children.Add(new TextBlock { Text = ev.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"), Foreground = Brush("MdOnSurfaceMuted"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
            if (ev.DurationMs.HasValue && ev.DurationMs.Value > 0)
            {
                meta.Children.Add(new TextBlock { Text = $"{ev.DurationMs.Value} ms", Foreground = Brush("MdOnSurfaceMuted"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
            }

            var eventDocs = GetEventDocuments(ev);
            string revitPart = !string.IsNullOrWhiteSpace(ev.RevitVersion) ? $"Revit {ev.RevitVersion}" : string.Empty;
            if (eventDocs.Count > 1)
            {
                if (!string.IsNullOrEmpty(revitPart))
                {
                    meta.Children.Add(new TextBlock
                    {
                        Text = revitPart,
                        Foreground = Brush("MdOnSurfaceMuted"),
                        FontSize = 11,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }

                string multiDocsTooltip = string.Join("\n", eventDocs
                    .Select(d => !string.IsNullOrWhiteSpace(d.DocumentTitle) ? d.DocumentTitle! : (d.DocumentKey ?? "?"))
                    .OrderBy(t => t, NaturalStringComparer.Instance)
                    .Select(t => $"• {t}"));

                var multiBadge = new Border
                {
                    Background = Brush("MdMutedBg"),
                    BorderBrush = Brush("MdOutline"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(7, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = AppStrings.Format("Activity.MultiProjects", _lang, eventDocs.Count),
                        Foreground = Brush("MdOnSurface"),
                        FontSize = 11,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                ToolTip.SetTip(multiBadge, multiDocsTooltip);
                ToolTip.SetShowDelay(multiBadge, 120);
                meta.Children.Add(multiBadge);
            }
            else
            {
                string docPart = (eventDocs.Count == 1 && !string.IsNullOrWhiteSpace(eventDocs[0].DocumentTitle))
                    ? eventDocs[0].DocumentTitle!
                    : string.Empty;

                if (!string.IsNullOrEmpty(revitPart) || !string.IsNullOrEmpty(docPart))
                {
                    string combined = string.IsNullOrEmpty(revitPart)
                        ? docPart
                        : (string.IsNullOrEmpty(docPart) ? revitPart : $"{revitPart} · {docPart}");
                    meta.Children.Add(new TextBlock
                    {
                        Text = combined,
                        Foreground = Brush("MdOnSurfaceMuted"),
                        FontSize = 11,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
            }

            var badgeText = new TextBlock { Text = statusText, Foreground = statusFg, FontSize = 11, FontWeight = FontWeight.SemiBold };
            var badge = new Border
            {
                Background = statusBg,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9, 3),
                Child = badgeText
            };
            Grid.SetColumn(badge, 1);

            topGrid.Children.Add(meta);
            topGrid.Children.Add(badge);
            root.Children.Add(topGrid);

            // Summary (+ optional live progress detail)
            var summaryRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            summaryRow.Children.Add(new TextBlock
            {
                Text = ev.Summary,
                FontSize = 13,
                Foreground = Brush("MdOnSurface"),
                TextWrapping = TextWrapping.Wrap
            });
            var progressLabel = new TextBlock
            {
                Text = ev.ProgressText ?? string.Empty,
                FontSize = 11,
                Foreground = Brush("MdOnSurfaceMuted"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
                IsVisible = isRunning && !string.IsNullOrWhiteSpace(ev.ProgressText)
            };
            Grid.SetColumn(progressLabel, 1);
            summaryRow.Children.Add(progressLabel);
            root.Children.Add(summaryRow);

            // Error block if present
            if (!string.IsNullOrWhiteSpace(ev.ErrorMessage))
            {
                root.Children.Add(new Border
                {
                    Background = Brush("MdErrorBg"),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 7),
                    Child = new TextBlock
                    {
                        Text = ev.ErrorMessage,
                        Foreground = Brush("MdError"),
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap
                    }
                });
            }

            // Select in Revit button — enabled only when this event's project is currently active in a running Revit
            if (ev.AffectedElementIds != null && ev.AffectedElementIds.Count > 0)
            {
                var ids = ev.AffectedElementIds;
                string? evProjectKey = ResolveProjectKey(ev.DocumentKey, ev.DocumentTitle);
                RevitSessionInfo? matchingSession = !string.IsNullOrEmpty(evProjectKey)
                    ? _sessions.FirstOrDefault(s => string.Equals(
                        ResolveProjectKey(s.ActiveDocumentKey, s.ActiveDocumentTitle),
                        evProjectKey,
                        StringComparison.OrdinalIgnoreCase))
                    : null;

                bool canSelect = matchingSession != null;
                int? targetPid = matchingSession?.ProcessId;

                var selectBtn = new Button
                {
                    Content = AppStrings.Format("Activity.SelectInRevit", _lang, ids.Count),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    IsEnabled = canSelect,
                    Opacity = canSelect ? 1.0 : 0.45
                };
                selectBtn.Classes.Add("md-tonal");

                if (!canSelect)
                {
                    string tipTarget = string.IsNullOrWhiteSpace(ev.DocumentTitle) ? "..." : ev.DocumentTitle!;
                    ToolTip.SetTip(selectBtn, AppStrings.Format("Activity.SelectProjectInactiveTip", _lang, tipTarget));
                    ToolTip.SetShowOnDisabled(selectBtn, true);
                }

                selectBtn.Click += async (_, _) =>
                {
                    if (!targetPid.HasValue) return;
                    var (ok, err) = await RevitSelectionClient.SelectElementsAsync(targetPid.Value, ids);
                    ShowSnackbar(ok
                        ? AppStrings.Format("Activity.SelectSent", _lang, ids.Count, targetPid.Value)
                        : AppStrings.Format("Activity.SelectFailed", _lang, err ?? "Error"));
                };
                root.Children.Add(selectBtn);
            }

            if (isRunning)
            {
                var contentHost = new Border
                {
                    Padding = new Thickness(16),
                    Child = root
                };

                var progressBar = new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 100,
                    Height = 3,
                    MinHeight = 3,
                    CornerRadius = new CornerRadius(0),
                    Background = Brush("MdSurfaceHigh"),
                    Foreground = Brush("MdPrimary"),
                    IsIndeterminate = !ev.Progress.HasValue,
                    Value = ev.Progress.HasValue ? Math.Clamp(ev.Progress.Value * 100.0, 0.0, 100.0) : 0
                };

                var cardGrid = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
                Grid.SetRow(contentHost, 0);
                Grid.SetRow(progressBar, 1);
                cardGrid.Children.Add(contentHost);
                cardGrid.Children.Add(progressBar);

                _liveCardHandles[ev.Id] = (progressBar, badgeText, progressLabel);

                var runningCard = new Border
                {
                    Padding = new Thickness(0),
                    ClipToBounds = true,
                    Child = cardGrid
                };
                runningCard.Classes.Add("md-card");
                return runningCard;
            }

            var card = new Border { Child = root };
            card.Classes.Add("md-card");
            return card;
        }

        private sealed record ClientPairRow(AiClientDetectionResult Left, AiClientDetectionResult? Right);
        private sealed record ClientsHintRow(string Text);
        private sealed record NotInstalledToggleRow(int Count, bool IsExpanded);

        private void RefreshClientsGrid()
        {
            var registrar = new AiClientConfigRegistrar();
            var all = registrar.DetectAll();

            var installed = all
                .Where(d => d.Status != AiClientStatus.NotInstalled)
                .OrderBy(d => d.Status == AiClientStatus.Connected ? 0 : 1)
                .ThenBy(d => d.Client.DisplayName, NaturalStringComparer.Instance)
                .ToList();

            var notInstalled = all
                .Where(d => d.Status == AiClientStatus.NotInstalled)
                .OrderBy(d => d.Client.DisplayName, NaturalStringComparer.Instance)
                .ToList();

            var rows = new List<object>();

            if (installed.Count == 0)
            {
                rows.Add(new ClientsHintRow(AppStrings.Get("Clients.NoneInstalledHint", _lang)));
            }
            else
            {
                for (int i = 0; i < installed.Count; i += 2)
                {
                    rows.Add(new ClientPairRow(installed[i], i + 1 < installed.Count ? installed[i + 1] : null));
                }
            }

            if (notInstalled.Count > 0)
            {
                rows.Add(new NotInstalledToggleRow(notInstalled.Count, _showNotInstalledClients));
                if (_showNotInstalledClients)
                {
                    for (int i = 0; i < notInstalled.Count; i += 2)
                    {
                        rows.Add(new ClientPairRow(notInstalled[i], i + 1 < notInstalled.Count ? notInstalled[i + 1] : null));
                    }
                }
            }

            ClientsListBox.ItemsSource = rows;
        }

        private Control BuildClientListRow(object? row)
        {
            if (row is ClientPairRow pair)
            {
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*") };
                Control leftCard = BuildClientCard(pair.Left);
                Grid.SetColumn(leftCard, 0);
                grid.Children.Add(leftCard);

                if (pair.Right != null)
                {
                    Control rightCard = BuildClientCard(pair.Right);
                    Grid.SetColumn(rightCard, 2);
                    grid.Children.Add(rightCard);
                }

                return grid;
            }

            if (row is ClientsHintRow hint)
            {
                var card = new Border
                {
                    Child = new TextBlock
                    {
                        Text = hint.Text,
                        Foreground = Brush("MdOnSurfaceMuted"),
                        FontSize = 13,
                        TextWrapping = TextWrapping.Wrap
                    }
                };
                card.Classes.Add("md-card");
                return card;
            }

            if (row is NotInstalledToggleRow toggle)
            {
                string arrow = toggle.IsExpanded ? "▾" : "▸";
                var btn = new Button
                {
                    Content = $"{arrow}  {AppStrings.Format("Clients.NotInstalledGroup", _lang, toggle.Count)}",
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 6, 0, 2)
                };
                btn.Classes.Add("md-chip");
                btn.Click += (_, _) =>
                {
                    _showNotInstalledClients = !_showNotInstalledClients;
                    RefreshClientsGrid();
                };
                return btn;
            }

            return new Border();
        }

        private Control BuildClientCard(AiClientDetectionResult item)
        {
            var (statusText, statusFg, statusBg, btnText, btnClass, opacity) = item.Status switch
            {
                AiClientStatus.Connected => (
                    AppStrings.Get("Clients.Connected", _lang),
                    Brush("MdSuccess"),
                    Brush("MdSuccessBg"),
                    AppStrings.Get("Clients.DisconnectBtn", _lang),
                    "md-outlined",
                    1.0),
                AiClientStatus.NotConnected => (
                    AppStrings.Get("Clients.NotConnected", _lang),
                    Brush("MdWarning"),
                    Brush("MdWarningBg"),
                    AppStrings.Get("Clients.ConnectBtn", _lang),
                    "md-tonal",
                    1.0),
                _ => (
                    AppStrings.Get("Clients.NotInstalled", _lang),
                    Brush("MdOnSurfaceMuted"),
                    Brush("MdMutedBg"),
                    AppStrings.Get("Clients.ConnectBtn", _lang),
                    "md-outlined",
                    0.62)
            };

            var content = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto") };

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var nameBlock = new TextBlock
            {
                Text = item.Client.DisplayName,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 8, 0)
            };
            ToolTip.SetTip(nameBlock, item.Client.DisplayName);
            header.Children.Add(nameBlock);
            var badge = new Border
            {
                Background = statusBg,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = statusText, Foreground = statusFg, FontSize = 11, FontWeight = FontWeight.SemiBold }
            };
            Grid.SetColumn(badge, 1);
            header.Children.Add(badge);
            content.Children.Add(header);

            var pathText = new TextBlock
            {
                Text = item.Client.ConfigPath,
                FontSize = 11,
                Foreground = Brush("MdOnSurfaceMuted"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 6, 0, 12)
            };
            ToolTip.SetTip(pathText, item.Client.ConfigPath);
            Grid.SetRow(pathText, 1);
            content.Children.Add(pathText);

            var actionBtn = new Button
            {
                Content = btnText,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            actionBtn.Classes.Add(btnClass);
            actionBtn.Click += (_, _) =>
            {
                var registrar = new AiClientConfigRegistrar();
                bool disconnecting = item.Status == AiClientStatus.Connected;
                AiClientOperationResult res = disconnecting
                    ? registrar.Disconnect(item.Client)
                    : registrar.Connect(item.Client, AiClientConfigRegistrar.ResolveCliExecutablePath());

                if (res.Success)
                {
                    string key = disconnecting ? "Clients.DisconnectedMsg" : "Clients.ConnectedMsg";
                    ShowSnackbar(AppStrings.Format(key, _lang, item.Client.DisplayName));
                }
                else
                {
                    ShowSnackbar(AppStrings.Format("Clients.ErrorMsg", _lang, item.Client.DisplayName, res.ErrorMessage ?? "Error"));
                }

                RefreshClientsGrid();
            };
            Grid.SetRow(actionBtn, 2);
            content.Children.Add(actionBtn);

            var card = new Border
            {
                Child = content,
                Opacity = opacity
            };
            card.Classes.Add("md-card");
            return card;
        }

        private void RefreshUpdatesPage()
        {
            string currentVer = ResolveAppVersion();
            UpdatesVersionLabel.Text = AppStrings.Format("Updates.CurrentVersion", _lang, currentVer);

            UpdateState state = UpdateStateStore.LoadState(UpdateStateStore.GetStateFilePath(McpStorageContext.RootDirectory));
            AvailableUpdateInfo? validAvail = GetValidAvailableUpdate(state, currentVer);
            if (validAvail != null)
            {
                bool waitingForRevit = !string.IsNullOrEmpty(_readyAutoInstallPath) &&
                                       string.Equals(_readyAutoInstallVersion, validAvail.Version, StringComparison.OrdinalIgnoreCase);
                UpdatesStatusLabel.Text = waitingForRevit
                    ? AppStrings.Format("Updates.ReadyWaitingRevit", _lang, validAvail.Version)
                    : AppStrings.Format("Updates.Available", _lang, validAvail.Version);
                InstallUpdateBtn.Content = AppStrings.Format("Updates.InstallBtn", _lang, validAvail.Version);
                InstallUpdateBtn.IsVisible = true;
                SkipUpdateBtn.IsVisible = true;
                UpdateDot.IsVisible = true;
                SidebarUpdateBannerBtn.Content = AppStrings.Format("Updates.SidebarBadge", _lang, validAvail.Version);
                SidebarUpdateBannerBtn.IsVisible = true;
                _app.UpdateTrayAvailableVersion(validAvail.Version, _lang);
            }
            else
            {
                UpdatesStatusLabel.Text = AppStrings.Get("Updates.UpToDate", _lang);
                InstallUpdateBtn.IsVisible = false;
                SkipUpdateBtn.IsVisible = false;
                UpdateDot.IsVisible = false;
                SidebarUpdateBannerBtn.IsVisible = false;
                _app.UpdateTrayAvailableVersion(null, _lang);
            }

            List<(string Version, string Date, string Notes)> allReleases = CollectChangelogEntries(state, _lang);
            var releaseRows = new List<object>();
            if (allReleases.Count > 0)
            {
                releaseRows.Add(new ChangelogHeaderRow(AppStrings.Get("Updates.ChangelogHeader", _lang)));

                int visibleCount = _showFullChangelog ? allReleases.Count : Math.Min(3, allReleases.Count);
                for (int i = 0; i < visibleCount; i++)
                {
                    var item = allReleases[i];
                    releaseRows.Add(new ChangelogReleaseRow(item.Version, item.Date, item.Notes));
                }

                if (allReleases.Count > 3)
                {
                    releaseRows.Add(new ChangelogToggleRow(allReleases.Count, _showFullChangelog));
                }
            }

            ReleaseNotesListBox.ItemsSource = releaseRows;
        }

        private sealed record ChangelogHeaderRow(string Title);
        private sealed record ChangelogReleaseRow(string Version, string Date, string Notes);
        private sealed record ChangelogToggleRow(int TotalCount, bool IsExpanded);

        private Control BuildChangelogRow(object? row)
        {
            if (row is ChangelogHeaderRow header)
            {
                return new TextBlock
                {
                    Text = header.Title,
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brush("MdOnSurface"),
                    Margin = new Thickness(2, 2, 0, 0)
                };
            }

            if (row is ChangelogReleaseRow item)
            {
                var sp = new StackPanel { Spacing = 8 };
                var topRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                topRow.Children.Add(new Border
                {
                    Background = Brush("MdPrimaryContainer"),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(8, 2),
                    Child = new TextBlock { Text = $"v{item.Version}", Foreground = Brush("MdOnPrimaryContainer"), FontSize = 11, FontWeight = FontWeight.SemiBold }
                });
                if (!string.IsNullOrWhiteSpace(item.Date))
                {
                    topRow.Children.Add(new TextBlock { Text = item.Date, Foreground = Brush("MdOnSurfaceMuted"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
                }
                sp.Children.Add(topRow);
                sp.Children.Add(new TextBlock
                {
                    Text = item.Notes,
                    Foreground = Brush("MdOnSurface"),
                    FontSize = 12,
                    LineHeight = 19,
                    TextWrapping = TextWrapping.Wrap
                });

                var card = new Border { Child = sp };
                card.Classes.Add("md-card");
                return card;
            }

            if (row is ChangelogToggleRow toggle)
            {
                var toggleBtn = new Button
                {
                    Content = toggle.IsExpanded
                        ? AppStrings.Get("Updates.HideOlderHistory", _lang)
                        : AppStrings.Format("Updates.ShowAllHistory", _lang, toggle.TotalCount),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 4, 0, 0)
                };
                toggleBtn.Classes.Add("md-outlined");
                toggleBtn.Click += (_, _) =>
                {
                    _showFullChangelog = !_showFullChangelog;
                    RefreshUpdatesPage();
                };
                return toggleBtn;
            }

            return new Border();
        }

        private static List<(string Version, string Date, string Notes)> CollectChangelogEntries(UpdateState state, string lang)
        {
            var result = new List<(string Version, string Date, string Notes)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddFromReleaseItems(List<ReleaseEntry>? items)
            {
                if (items == null || items.Count == 0) return;
                foreach (var loc in UpdateLanguage.ToLocalizedItems(items, lang))
                {
                    if (!string.IsNullOrWhiteSpace(loc.Version) && seen.Add(loc.Version))
                    {
                        result.Add((loc.Version, loc.Date ?? string.Empty, CleanMarkdownForPlainText(loc.Notes)));
                    }
                }
            }

            AddFromReleaseItems(state.AvailableUpdate?.Releases);
            AddFromReleaseItems(state.LastAppliedUpdate?.Releases);

            try
            {
                string assetName = string.Equals(lang, "ru", StringComparison.OrdinalIgnoreCase)
                    ? "avares://RevitMCP.App/Assets/whats-new-ru.md"
                    : "avares://RevitMCP.App/Assets/whats-new-en.md";
                using Stream stream = AssetLoader.Open(new Uri(assetName));
                using var reader = new StreamReader(stream);
                string markdown = reader.ReadToEnd();
                foreach (var parsed in ParseWhatsNewMarkdown(markdown))
                {
                    if (seen.Add(parsed.Version))
                    {
                        result.Add(parsed);
                    }
                }
            }
            catch
            {
                // Embedded changelog is best-effort
            }

            result.Sort((a, b) =>
            {
                bool okA = SemVersion.TryParse(a.Version, out var va) && va != null;
                bool okB = SemVersion.TryParse(b.Version, out var vb) && vb != null;
                if (okA && okB) return vb!.CompareTo(va!);
                return string.Compare(b.Version, a.Version, StringComparison.OrdinalIgnoreCase);
            });

            return result;
        }

        private static List<(string Version, string Date, string Notes)> ParseWhatsNewMarkdown(string markdown)
        {
            var list = new List<(string Version, string Date, string Notes)>();
            if (string.IsNullOrWhiteSpace(markdown)) return list;

            string? curVer = null;
            string curDate = string.Empty;
            var curLines = new List<string>();

            void Flush()
            {
                if (curVer == null) return;
                string body = string.Join("\n", curLines).Trim();
                if (!string.IsNullOrWhiteSpace(body))
                {
                    list.Add((curVer, curDate, CleanMarkdownForPlainText(body)));
                }
                curVer = null;
                curDate = string.Empty;
                curLines.Clear();
            }

            foreach (string rawLine in markdown.Replace("\r\n", "\n").Split('\n'))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.StartsWith("## [", StringComparison.Ordinal))
                {
                    Flush();
                    int closeBracket = trimmed.IndexOf(']');
                    if (closeBracket > 4)
                    {
                        curVer = trimmed.Substring(4, closeBracket - 4).Trim();
                        int dash = trimmed.IndexOf('-', closeBracket);
                        curDate = dash > 0 ? trimmed.Substring(dash + 1).Trim() : string.Empty;
                    }
                    continue;
                }

                if (curVer != null)
                {
                    curLines.Add(rawLine);
                }
            }

            Flush();
            return list;
        }

        private static string CleanMarkdownForPlainText(string? md)
        {
            if (string.IsNullOrWhiteSpace(md)) return string.Empty;
            var lines = md!.Replace("\r\n", "\n").Split('\n');
            var cleaned = new List<string>();
            foreach (string l in lines)
            {
                string t = l.Trim();
                if (string.IsNullOrEmpty(t)) continue;
                if (t.StartsWith("- ", StringComparison.Ordinal))
                {
                    t = "• " + t.Substring(2);
                }
                t = t.Replace("**", string.Empty).Replace("`", string.Empty);
                cleaned.Add(t);
            }
            return string.Join("\n", cleaned);
        }

        private void RefreshSettingsPage()
        {
            _suppressSwitchEvents = true;
            try
            {
                SetSegmentActive(LangRuBtn, _lang == "ru");
                SetSegmentActive(LangEnBtn, _lang != "ru");

                string settingsPath = McpToolProfileResolver.GetSettingsFilePath(McpStorageContext.RootDirectory);
                ResolvedToolProfile profile = McpToolProfileResolver.Resolve(
                    null,
                    Environment.GetEnvironmentVariable(McpToolProfileResolver.EnvVarName),
                    settingsPath);

                bool isCode = profile.Profile == McpToolProfile.Code;
                SetSegmentActive(ProfileCodeBtn, isCode);
                SetSegmentActive(ProfileFullBtn, !isCode);
                SettingsProfileDesc.Text = isCode
                    ? AppStrings.Get("Settings.ProfileCodeDesc", _lang)
                    : AppStrings.Get("Settings.ProfileFullDesc", _lang);

                MinimizeToTraySwitch.IsChecked = _minimizeToTray;
                AutostartSwitch.IsChecked = IsWindowsAutostartEnabled();
                UpdateState uState = UpdateStateStore.LoadState(UpdateStateStore.GetStateFilePath(McpStorageContext.RootDirectory));
                AutoCheckUpdatesSwitch.IsChecked = uState.AutoCheckEnabled;
                AutoInstallUpdatesSwitch.IsChecked = uState.AutoInstallEnabled;
                SettingsCacheSizeText.Text = FormatCacheStats();
            }
            finally
            {
                _suppressSwitchEvents = false;
            }
        }

        private void OnNavClick(object? sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string tab)
            {
                SwitchTab(tab);
            }
        }

        private void OnActivityFilterClick(object? sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string filter) return;
            _activityFilter = filter;
            SetChipSelected(FilterAllBtn, filter == "all");
            SetChipSelected(FilterRunningBtn, filter == "running");
            SetChipSelected(FilterErrorsBtn, filter == "errors");
            RenderActivityList();
        }

        private void UpdateClearButtonLabel()
        {
            ClearActivityBtn.Content = _selectedProjectKey != null
                ? AppStrings.Get("Activity.ClearProject", _lang)
                : AppStrings.Get("Activity.ClearAll", _lang);
        }

        private void OnClearActivityClick(object? sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(_selectedProjectKey))
            {
                string keyToRemove = _selectedProjectKey!;
                _activities.RemoveAll(a => EventMatchesProject(a, keyToRemove));
                _activityStore.RemoveByProject(keyToRemove);
                _selectedProjectKey = null;
            }
            else
            {
                _activities.Clear();
                _activityStore.Clear();
            }

            RefreshProjectChips();
            TryTriggerDeferredAutoInstall();
            RenderActivityList();
        }

        private void OnRefreshClientsClick(object? sender, RoutedEventArgs e)
        {
            RefreshClientsGrid();
        }

        private void OnConnectDetectedClick(object? sender, RoutedEventArgs e)
        {
            var registrar = new AiClientConfigRegistrar();
            string cliPath = AiClientConfigRegistrar.ResolveCliExecutablePath();
            var targets = registrar.DetectAll().Where(d => d.Status == AiClientStatus.NotConnected).ToList();
            if (targets.Count == 0)
            {
                ShowSnackbar(AppStrings.Get("Clients.ConnectAllNone", _lang));
                return;
            }

            int connected = 0;
            foreach (var item in targets)
            {
                if (registrar.Connect(item.Client, cliPath).Success)
                {
                    connected++;
                }
            }

            RefreshClientsGrid();
            ShowSnackbar(AppStrings.Format("Clients.ConnectAllDone", _lang, connected));
        }

        private async void OnCheckUpdatesClick(object? sender, RoutedEventArgs e)
        {
            await CheckForUpdatesAsync(silentIfUpToDate: false);
        }

        public async Task CheckForUpdatesAsync(bool silentIfUpToDate)
        {
            if (_isUpdateBusy) return;
            _isUpdateBusy = true;
            CheckUpdatesBtn.IsEnabled = false;
            UpdatesStatusLabel.Text = AppStrings.Get("Updates.Checking", _lang);

            try
            {
                UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
                string currentVer = ResolveAppVersion();
                UpdateManifest manifest = await UpdateService.FetchManifestAsync(
                    ctx.Config.ManifestUrl,
                    currentVer,
                    ctx.Config.McpName,
                    CancellationToken.None);

                UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
                state.LastCheckedUtc = DateTime.UtcNow;

                bool hasUpdate = SemVersion.TryParse(manifest.LatestVersion, out var latestVer) &&
                                 latestVer != null &&
                                 SemVersion.TryParse(currentVer, out var curVer) &&
                                 curVer != null &&
                                 latestVer > curVer;

                if (hasUpdate)
                {
                    state.AvailableUpdate = new AvailableUpdateInfo
                    {
                        Version = manifest.LatestVersion,
                        InstallerUrl = manifest.InstallerUrl,
                        InstallerFile = manifest.InstallerFile,
                        Sha256 = manifest.Sha256,
                        SizeBytes = manifest.SizeBytes,
                        Releases = manifest.Releases
                    };
                }
                else
                {
                    state.AvailableUpdate = null;
                }

                UpdateStateStore.SaveState(ctx.StateFilePath, state);
                RefreshUpdatesPage();

                if (hasUpdate)
                {
                    bool alreadyNotified = string.Equals(state.LastNotifiedVersion, manifest.LatestVersion, StringComparison.OrdinalIgnoreCase);
                    bool skipped = string.Equals(state.SkippedVersion, manifest.LatestVersion, StringComparison.OrdinalIgnoreCase);
                    if (!alreadyNotified && !skipped)
                    {
                        state.LastNotifiedVersion = manifest.LatestVersion;
                        state.LastNotifiedUtc = DateTime.UtcNow;
                        UpdateStateStore.SaveState(ctx.StateFilePath, state);
                        UpdateNotifier.ShowToast(
                            AppStrings.Format("Updates.ToastTitle", _lang, manifest.LatestVersion),
                            AppStrings.Get("Updates.ToastBody", _lang));
                    }

                    if (!silentIfUpToDate)
                    {
                        ShowSnackbar(AppStrings.Format("Updates.Available", _lang, manifest.LatestVersion));
                    }

                    if (state.AutoInstallEnabled && !skipped && state.AvailableUpdate != null)
                    {
                        _ = PrepareAutoInstallAsync(ctx, state.AvailableUpdate);
                    }
                }
                else if (!silentIfUpToDate)
                {
                    ShowSnackbar(AppStrings.Get("Updates.UpToDate", _lang));
                }
            }
            catch (Exception ex)
            {
                RefreshUpdatesPage();
                if (!silentIfUpToDate)
                {
                    ShowSnackbar(AppStrings.Format("Updates.CheckFailed", _lang, ex.Message));
                }
            }
            finally
            {
                _isUpdateBusy = false;
                CheckUpdatesBtn.IsEnabled = true;
            }
        }

        private void OnSidebarUpdateBannerClick(object? sender, RoutedEventArgs e)
        {
            SwitchTab("updates");
        }

        private void OnSkipUpdateClick(object? sender, RoutedEventArgs e)
        {
            UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
            UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
            if (state.AvailableUpdate != null && !string.IsNullOrWhiteSpace(state.AvailableUpdate.Version))
            {
                state.SkippedVersion = state.AvailableUpdate.Version;
                UpdateStateStore.SaveState(ctx.StateFilePath, state);
            }
            RefreshUpdatesPage();
        }

        private async Task RunScheduledUpdateCheckIfDueAsync()
        {
            try
            {
                UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
                UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
                if (!state.AutoCheckEnabled) return;
                if (state.LastCheckedUtc.HasValue && DateTime.UtcNow - state.LastCheckedUtc.Value < TimeSpan.FromHours(6))
                    return;

                await CheckForUpdatesAsync(silentIfUpToDate: true);
            }
            catch { }
        }

        private async void OnInstallUpdateClick(object? sender, RoutedEventArgs e)
        {
            await InstallAvailableUpdateAsync();
        }

        public async Task InstallAvailableUpdateAsync()
        {
            if (_isUpdateBusy) return;
            UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
            UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
            AvailableUpdateInfo? avail = GetValidAvailableUpdate(state, ResolveAppVersion());
            if (avail == null)
            {
                await CheckForUpdatesAsync(silentIfUpToDate: false);
                state = UpdateStateStore.LoadState(ctx.StateFilePath);
                avail = GetValidAvailableUpdate(state, ResolveAppVersion());
                if (avail == null) return;
            }

            _isUpdateBusy = true;
            CheckUpdatesBtn.IsEnabled = false;
            InstallUpdateBtn.IsEnabled = false;
            UpdateProgressPanel.IsVisible = true;
            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Value = 0;

            try
            {
                var progress = new Progress<DownloadProgress>(p =>
                {
                    if (p.IsVerifying)
                    {
                        UpdateProgressBar.IsIndeterminate = true;
                        UpdateProgressText.Text = AppStrings.Get("Updates.Verifying", _lang);
                    }
                    else
                    {
                        int pct = p.TotalBytes > 0 ? (int)Math.Min(100, (p.BytesReceived * 100L) / p.TotalBytes) : 0;
                        UpdateProgressBar.IsIndeterminate = p.TotalBytes <= 0;
                        UpdateProgressBar.Value = pct;
                        UpdateProgressText.Text = AppStrings.Format("Updates.Downloading", _lang, avail.Version, pct);
                    }
                });

                string installerPath = await UpdateService.DownloadInstallerAsync(
                    avail,
                    ctx.UpdatesDirectory,
                    ResolveAppVersion(),
                    ctx.Config.McpName,
                    progress,
                    CancellationToken.None);

                while (UpdateService.CountRunningRevitProcesses() > 0)
                {
                    int running = UpdateService.CountRunningRevitProcesses();
                    UpdateProgressBar.IsIndeterminate = true;
                    UpdateProgressText.Text = AppStrings.Format("Updates.WaitingRevit", _lang, running);
                    await Task.Delay(2000);
                }

                UpdateProgressText.Text = AppStrings.Get("Updates.Installing", _lang);
                UpdateService.LaunchSilentInstaller(installerPath, ctx.RootDirectory, verySilent: false);
                _app.ExitApplication();
            }
            catch (Exception ex)
            {
                ShowSnackbar(AppStrings.Format("Updates.CheckFailed", _lang, ex.Message));
            }
            finally
            {
                _isUpdateBusy = false;
                CheckUpdatesBtn.IsEnabled = true;
                InstallUpdateBtn.IsEnabled = true;
                UpdateProgressPanel.IsVisible = false;
            }
        }

        private void OnAutoCheckUpdatesChanged(object? sender, RoutedEventArgs e)
        {
            if (_suppressSwitchEvents) return;
            bool enabled = AutoCheckUpdatesSwitch.IsChecked == true;
            UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
            UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
            state.AutoCheckEnabled = enabled;
            UpdateStateStore.SaveState(ctx.StateFilePath, state);
            if (enabled) UpdateTaskRegistrar.Register(ctx);
            else UpdateTaskRegistrar.Unregister(ctx);
            ShowSnackbar(AppStrings.Get("Settings.Saved", _lang));
        }

        private void OnAutoInstallUpdatesChanged(object? sender, RoutedEventArgs e)
        {
            if (_suppressSwitchEvents) return;
            bool enabled = AutoInstallUpdatesSwitch.IsChecked == true;
            UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
            UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
            state.AutoInstallEnabled = enabled;
            UpdateStateStore.SaveState(ctx.StateFilePath, state);
            ShowSnackbar(AppStrings.Get("Settings.Saved", _lang));

            if (enabled)
            {
                AvailableUpdateInfo? avail = GetValidAvailableUpdate(state, ResolveAppVersion());
                if (avail != null)
                {
                    _ = PrepareAutoInstallAsync(ctx, avail);
                }
            }
            else
            {
                _readyAutoInstallPath = null;
                _readyAutoInstallVersion = null;
                _noRevitSinceUtc = null;
                RefreshUpdatesPage();
            }
        }

        private async Task PrepareAutoInstallAsync(UpdaterRuntimeContext ctx, AvailableUpdateInfo avail)
        {
            if (_autoInstallTriggered || string.IsNullOrWhiteSpace(avail.InstallerUrl)) return;
            try
            {
                string installerPath = await UpdateService.DownloadInstallerAsync(
                    avail,
                    ctx.UpdatesDirectory,
                    ResolveAppVersion(),
                    ctx.Config.McpName,
                    progress: null,
                    CancellationToken.None);

                _readyAutoInstallPath = installerPath;
                _readyAutoInstallVersion = avail.Version;
                _noRevitSinceUtc = null;

                Dispatcher.UIThread.Post(() =>
                {
                    RefreshUpdatesPage();
                    TryTriggerDeferredAutoInstall();
                });
            }
            catch (Exception ex)
            {
                UpdateLog.Write(ctx.RootDirectory, $"Background auto-install download failed: {ex.Message}");
            }
        }

        private void TryTriggerDeferredAutoInstall()
        {
            if (_autoInstallTriggered || string.IsNullOrEmpty(_readyAutoInstallPath) || !File.Exists(_readyAutoInstallPath))
                return;

            if (UpdateService.CountRunningRevitProcesses() > 0)
            {
                _noRevitSinceUtc = null;
                return;
            }

            if (!_noRevitSinceUtc.HasValue)
            {
                _noRevitSinceUtc = DateTime.UtcNow;
                return;
            }

            // Wait 5 seconds after Revit exits so we don't collide with a quick Revit restart
            if (DateTime.UtcNow - _noRevitSinceUtc.Value < TimeSpan.FromSeconds(5))
                return;

            _autoInstallTriggered = true;
            try
            {
                UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
                UpdateLog.Write(ctx.RootDirectory, $"Auto-installing verified update v{_readyAutoInstallVersion} (Revit closed).");
                UpdateService.LaunchSilentInstaller(_readyAutoInstallPath!, ctx.RootDirectory, verySilent: true);
                _app.ExitApplication();
            }
            catch (Exception ex)
            {
                UpdateLog.Write(McpStorageContext.RootDirectory, $"Auto-install launch failed: {ex.Message}");
            }
        }

        private void OnOpenReleasesClick(object? sender, RoutedEventArgs e)
        {
            OpenExternalUrl("https://github.com/DraftCodeLab/revit-mcp/releases");
        }

        private void OnOpenTelegramClick(object? sender, RoutedEventArgs e)
        {
            OpenExternalUrl("https://t.me/draftcodelab");
        }

        private static void OpenExternalUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch { }
        }

        private void OnLanguageSegmentClick(object? sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string targetLang) return;
            _lang = targetLang;
            try
            {
                string statePath = UpdateStateStore.GetStateFilePath(McpStorageContext.RootDirectory);
                UpdateState state = UpdateStateStore.LoadState(statePath);
                state.PreferredLanguage = targetLang;
                UpdateStateStore.SaveState(statePath, state);
            }
            catch { }

            ApplyLocalization();
            RefreshSessions();
            RenderActivityList();
            RefreshClientsGrid();
            RefreshUpdatesPage();
            RefreshSettingsPage();
        }

        private void OnProfileSegmentClick(object? sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string profile) return;
            string settingsPath = McpToolProfileResolver.GetSettingsFilePath(McpStorageContext.RootDirectory);
            McpUserSettings settings = McpToolProfileResolver.LoadSettings(settingsPath);
            settings.ToolProfile = profile;
            McpToolProfileResolver.SaveSettings(settingsPath, settings);
            RefreshSettingsPage();
            ShowSnackbar(AppStrings.Get("Settings.Saved", _lang));
        }

        private void OnTrayBehaviorChanged(object? sender, RoutedEventArgs e)
        {
            if (_suppressSwitchEvents) return;
            _minimizeToTray = MinimizeToTraySwitch.IsChecked == true;
        }

        private void OnAutostartChanged(object? sender, RoutedEventArgs e)
        {
            if (_suppressSwitchEvents) return;
            SetWindowsAutostart(AutostartSwitch.IsChecked == true);
            ShowSnackbar(AppStrings.Get("Settings.Saved", _lang));
        }

        private void OnClearCacheClick(object? sender, RoutedEventArgs e)
        {
            TryClearDirectory(McpStorageContext.CacheDirectory, removeRootIfEmpty: false);

            // Also clean up any leftover pre-migration caches in %TEMP%.
            foreach (string legacyDir in GetLegacyTempCacheDirectories())
            {
                TryClearDirectory(legacyDir, removeRootIfEmpty: true);
            }

            SettingsCacheSizeText.Text = FormatCacheStats();
            ShowSnackbar(AppStrings.Get("Settings.CacheCleared", _lang));
        }

        private void OnDismissSnackbarClick(object? sender, RoutedEventArgs e)
        {
            _snackbarTimer.Stop();
            SnackbarBorder.IsVisible = false;
        }

        private void ShowSnackbar(string message)
        {
            SnackbarText.Text = message;
            SnackbarBorder.IsVisible = true;
            _snackbarTimer.Stop();
            _snackbarTimer.Start();
        }

        private IBrush Brush(string resourceKey)
        {
            if (Application.Current?.TryFindResource(resourceKey, out object? val) == true && val is IBrush b)
            {
                return b;
            }
            return Brushes.Gray;
        }

        private static void SetNavActive(Button btn, bool active)
        {
            if (active) btn.Classes.Add("active");
            else btn.Classes.Remove("active");
        }

        private static void SetChipSelected(Button btn, bool selected)
        {
            if (selected) btn.Classes.Add("selected");
            else btn.Classes.Remove("selected");
        }

        private static void SetSegmentActive(Button btn, bool active)
        {
            if (active) btn.Classes.Add("active");
            else btn.Classes.Remove("active");
        }

        private static AvailableUpdateInfo? GetValidAvailableUpdate(UpdateState state, string currentVersion)
        {
            var avail = state.AvailableUpdate;
            if (avail == null || string.IsNullOrWhiteSpace(avail.Version)) return null;
            if (!SemVersion.TryParse(avail.Version, out var availVer) || availVer == null) return null;
            if (!SemVersion.TryParse(currentVersion, out var curVer) || curVer == null) return null;
            if (availVer <= curVer) return null;

            if (!string.IsNullOrWhiteSpace(state.SkippedVersion) &&
                SemVersion.TryParse(state.SkippedVersion, out var skipVer) &&
                skipVer != null &&
                availVer == skipVer)
            {
                return null;
            }

            return avail;
        }

        private static string ResolveAppVersion()
        {
            var asm = typeof(MainWindow).Assembly;
            var attr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (attr != null && !string.IsNullOrWhiteSpace(attr.InformationalVersion))
            {
                string v = attr.InformationalVersion;
                int plus = v.IndexOf('+');
                return plus > 0 ? v.Substring(0, plus) : v;
            }
            return asm.GetName().Version?.ToString(3) ?? "3.0.2";
        }

        private static bool IsWindowsAutostartEnabled()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return false;
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, false);
                return key?.GetValue(McpStorageContext.McpName) is string s && !string.IsNullOrWhiteSpace(s);
            }
            catch { return false; }
        }

        private static void SetWindowsAutostart(bool enabled)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, true);
                if (key == null) return;
                if (enabled)
                {
                    string exe = Environment.ProcessPath ?? UpdateStateStore.GetAppExePath(McpStorageContext.RootDirectory);
                    key.SetValue(McpStorageContext.McpName, $"\"{exe}\" --tray");
                }
                else
                {
                    key.DeleteValue(McpStorageContext.McpName, throwOnMissingValue: false);
                }
            }
            catch { }
        }

        private static string FormatCacheStats()
        {
            long bytes = 0;
            int files = 0;

            CountDirectoryFiles(McpStorageContext.CacheDirectory, ref bytes, ref files);
            foreach (string legacyDir in GetLegacyTempCacheDirectories())
            {
                CountDirectoryFiles(legacyDir, ref bytes, ref files);
            }

            double mb = bytes / (1024.0 * 1024.0);
            return $"{mb:0.00} MB ({files} files)";
        }

        private static string[] GetLegacyTempCacheDirectories()
        {
            string tempRoot = System.IO.Path.GetTempPath();
            string tempBase = System.IO.Path.Combine(tempRoot, McpStorageContext.McpName);
            var dirs = new List<string>
            {
                System.IO.Path.Combine(tempBase, "db"),
                System.IO.Path.Combine(tempBase, "db-dumps"),
                System.IO.Path.Combine(tempBase, "scripts"),
                System.IO.Path.Combine(tempBase, "outputs")
            };

            if (string.Equals(McpStorageContext.McpName, McpStorageContext.DefaultMcpName, StringComparison.OrdinalIgnoreCase))
            {
                dirs.Add(System.IO.Path.Combine(tempRoot, "RevitMCP_Dxf"));
                dirs.Add(System.IO.Path.Combine(tempRoot, "RevitMCP_Images"));
            }

            return dirs.ToArray();
        }

        private static void CountDirectoryFiles(string dir, ref long bytes, ref int files)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        bytes += new FileInfo(f).Length;
                        files++;
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void TryClearDirectory(string dir, bool removeRootIfEmpty)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.Delete(f); } catch { }
                }

                // Remove emptied subdirectories deepest-first (e.g. cache\db\{docKey}\).
                string[] subDirs = Directory.GetDirectories(dir, "*", SearchOption.AllDirectories);
                Array.Sort(subDirs, (a, b) => b.Length.CompareTo(a.Length));
                foreach (string sub in subDirs)
                {
                    try
                    {
                        if (Directory.Exists(sub) &&
                            Directory.GetFiles(sub).Length == 0 &&
                            Directory.GetDirectories(sub).Length == 0)
                        {
                            Directory.Delete(sub, false);
                        }
                    }
                    catch { }
                }

                if (removeRootIfEmpty &&
                    Directory.GetFiles(dir).Length == 0 &&
                    Directory.GetDirectories(dir).Length == 0)
                {
                    try { Directory.Delete(dir, false); } catch { }
                }
            }
            catch { }
        }
    }
}
