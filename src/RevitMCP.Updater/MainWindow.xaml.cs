using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using RevitMCP.Shared.Updates;

namespace RevitMCP.Updater
{
    public partial class MainWindow : Window
    {
        private enum UiState
        {
            Checking,
            UpToDate,
            Available,
            Downloading,
            WaitingForRevit,
            Error
        }

        private readonly UpdaterRuntimeContext _ctx;
        private readonly UpdaterMode _mode;
        private UpdateState _state;
        private string _language;
        private AvailableUpdateInfo? _availableUpdate;
        private string? _downloadedInstallerPath;
        private CancellationTokenSource? _cts;
        private DispatcherTimer? _revitWaitTimer;
        private bool _launchingInstaller;
        private int _lastRevitCount;
        private UiState _uiState;

        private bool IsRu => _language == UpdateLanguage.Russian;

        public MainWindow(UpdaterRuntimeContext ctx, UpdaterMode mode)
        {
            InitializeComponent();
            _ctx = ctx;
            _mode = mode;
            _state = UpdateStateStore.LoadState(_ctx.StateFilePath);
            _language = UpdateLanguage.ResolveLanguage(_state.PreferredLanguage);

            ApplyStaticLanguageStrings();

            Loaded += OnLoaded;
            Closing += OnWindowClosing;
        }

        private void ApplyStaticLanguageStrings()
        {
            Title = IsRu ? $"Обновление {_ctx.Config.McpTitle}" : $"{_ctx.Config.McpTitle} Update";
            HeaderTitleText.Text = IsRu ? $"Обновление {_ctx.Config.McpTitle}" : $"{_ctx.Config.McpTitle} Update";
            LanguageToggleButton.Content = IsRu ? "RU → EN" : "EN → RU";
            LanguageToggleButton.ToolTip = IsRu ? "Switch to English" : "Переключить на русский";

            CheckingStatusText.Text = IsRu ? "Проверка обновлений..." : "Checking for updates...";
            ReleaseHyperlinkRun.Text = IsRu ? "Открыть релиз на GitHub" : "Open release on GitHub";
            LeftSecondaryButton.Content = IsRu ? "Пропустить версию" : "Skip version";
            WaitingTitleText.Text = IsRu
                ? "Обновление скачано и проверено (SHA-256)"
                : "Update downloaded and verified (SHA-256)";
            WaitingBodyText.Text = IsRu
                ? "Сохраните проекты и закройте все окна Autodesk Revit. Установка запустится автоматически."
                : "Please save your projects and close all Autodesk Revit windows. Installation will start automatically.";
            ErrorTitleText.Text = IsRu ? "Не удалось выполнить обновление" : "Could not complete update";
        }

        private void OnLanguageToggleClick(object sender, RoutedEventArgs e)
        {
            _language = UpdateLanguage.Toggle(_language);
            _state.PreferredLanguage = _language;
            try
            {
                UpdateStateStore.SaveState(_ctx.StateFilePath, _state);
            }
            catch
            {
                // Ignore save failure
            }

            ApplyStaticLanguageStrings();
            RefreshCurrentViewLanguage();
        }

        private void RefreshCurrentViewLanguage()
        {
            switch (_uiState)
            {
                case UiState.Checking:
                    HeaderSubtitleText.Text = IsRu
                        ? $"Текущая версия: v{_ctx.Config.Version}"
                        : $"Current version: v{_ctx.Config.Version}";
                    SetUiState(UiState.Checking);
                    break;
                case UiState.UpToDate:
                    ShowUpToDateState();
                    break;
                case UiState.Available:
                    ShowAvailableState();
                    break;
                case UiState.Downloading:
                    SetUiState(UiState.Downloading);
                    break;
                case UiState.WaitingForRevit:
                    SetUiState(UiState.WaitingForRevit);
                    RevitCountText.Text = IsRu
                        ? $"Открыто окон Revit: {_lastRevitCount}"
                        : $"Open Revit windows: {_lastRevitCount}";
                    break;
                case UiState.Error:
                    SetUiState(UiState.Error);
                    break;
            }
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_mode == UpdaterMode.Install &&
                _state.AvailableUpdate != null &&
                SemVersion.TryParse(_ctx.Config.Version, out var curVer) &&
                SemVersion.TryParse(_state.AvailableUpdate.Version, out var availVer) &&
                curVer != null && availVer != null && availVer > curVer)
            {
                _availableUpdate = _state.AvailableUpdate;
                ShowAvailableState();
                return;
            }

            await CheckForUpdatesAsync();
        }

        private async Task CheckForUpdatesAsync()
        {
            if (string.IsNullOrWhiteSpace(_ctx.Config.ManifestUrl))
            {
                ShowErrorState(IsRu
                    ? "Для этой сборки источник обновлений отключён (не задан manifestUrl)."
                    : "Update source is disabled for this build (manifestUrl is not configured).");
                return;
            }

            SetUiState(UiState.Checking);
            HeaderSubtitleText.Text = IsRu
                ? $"Текущая версия: v{_ctx.Config.Version}"
                : $"Current version: v{_ctx.Config.Version}";
            SizeBadgeText.Text = string.Empty;

            _cts?.Dispose();
            _cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

            try
            {
                var manifest = await UpdateService.FetchManifestAsync(
                    _ctx.Config.ManifestUrl,
                    _ctx.Config.Version,
                    _ctx.Config.McpName,
                    _cts.Token);

                DateTime now = DateTime.UtcNow;
                _state.LastCheckedUtc = now;

                // Manual check ignores previously skipped version
                var available = ReleaseNotesSelector.EvaluateManifest(
                    manifest,
                    _ctx.Config.Version,
                    skippedVersion: null,
                    now);

                if (available != null)
                {
                    _state.AvailableUpdate = available;
                    _state.SkippedVersion = null;
                    UpdateStateStore.SaveState(_ctx.StateFilePath, _state);

                    _availableUpdate = available;
                    ShowAvailableState();
                }
                else
                {
                    _state.AvailableUpdate = null;
                    UpdateStateStore.SaveState(_ctx.StateFilePath, _state);
                    ShowUpToDateState();
                }
            }
            catch (OperationCanceledException)
            {
                ShowErrorState(IsRu
                    ? "Проверка обновлений отменена или превышен таймаут ожидания."
                    : "Update check was canceled or timed out.");
            }
            catch (Exception ex)
            {
                ShowErrorState(IsRu
                    ? $"Не удалось получить информацию об обновлениях:\n{ex.Message}"
                    : $"Failed to retrieve update information:\n{ex.Message}");
            }
        }

        private void ShowUpToDateState()
        {
            SetUiState(UiState.UpToDate);
            HeaderSubtitleText.Text = IsRu
                ? $"Установлена версия v{_ctx.Config.Version}"
                : $"Installed version v{_ctx.Config.Version}";
            SizeBadgeText.Text = string.Empty;
            UpToDateTitleText.Text = IsRu
                ? "Установлена последняя версия"
                : "You are up to date";
            UpToDateDetailText.Text = $"{_ctx.Config.McpTitle} v{_ctx.Config.Version}";
        }

        private void ShowAvailableState()
        {
            if (_availableUpdate == null)
            {
                ShowUpToDateState();
                return;
            }

            SetUiState(UiState.Available);
            HeaderSubtitleText.Text = $"v{_ctx.Config.Version} → v{_availableUpdate.Version}";
            if (_availableUpdate.SizeBytes > 0)
            {
                string unit = IsRu ? "МБ" : "MB";
                SizeBadgeText.Text = $"{(_availableUpdate.SizeBytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture)} {unit}";
            }
            else
            {
                SizeBadgeText.Text = string.Empty;
            }

            int count = _availableUpdate.Releases?.Count ?? 0;
            if (IsRu)
            {
                ReleasesHeaderText.Text = count > 1
                    ? $"Что нового (обновление через {count} верс.):"
                    : "Что нового:";
            }
            else
            {
                ReleasesHeaderText.Text = count > 1
                    ? $"What's new ({count} releases):"
                    : "What's new:";
            }

            ReleasesItemsControl.ItemsSource = UpdateLanguage.ToLocalizedItems(_availableUpdate.Releases, _language);

            ReleaseLinkBlock.Visibility = !string.IsNullOrWhiteSpace(_availableUpdate.ReleaseUrl)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void ShowErrorState(string message)
        {
            SetUiState(UiState.Error);
            ErrorMessageText.Text = message;
        }

        private void SetUiState(UiState uiState)
        {
            _uiState = uiState;

            CheckingPanel.Visibility = uiState == UiState.Checking ? Visibility.Visible : Visibility.Collapsed;
            UpToDatePanel.Visibility = uiState == UiState.UpToDate ? Visibility.Visible : Visibility.Collapsed;
            AvailablePanel.Visibility = uiState == UiState.Available ? Visibility.Visible : Visibility.Collapsed;
            DownloadingPanel.Visibility = uiState == UiState.Downloading ? Visibility.Visible : Visibility.Collapsed;
            WaitingPanel.Visibility = uiState == UiState.WaitingForRevit ? Visibility.Visible : Visibility.Collapsed;
            ErrorPanel.Visibility = uiState == UiState.Error ? Visibility.Visible : Visibility.Collapsed;

            LeftSecondaryButton.Visibility = uiState == UiState.Available ? Visibility.Visible : Visibility.Collapsed;

            switch (uiState)
            {
                case UiState.Checking:
                    CancelOrLaterButton.Content = IsRu ? "Отмена" : "Cancel";
                    PrimaryActionButton.Visibility = Visibility.Collapsed;
                    break;
                case UiState.UpToDate:
                    CancelOrLaterButton.Content = IsRu ? "Закрыть" : "Close";
                    PrimaryActionButton.Visibility = Visibility.Collapsed;
                    break;
                case UiState.Available:
                    CancelOrLaterButton.Content = IsRu ? "Позже" : "Later";
                    PrimaryActionButton.Content = IsRu ? "Скачать и установить" : "Download & Install";
                    PrimaryActionButton.Visibility = Visibility.Visible;
                    break;
                case UiState.Downloading:
                    CancelOrLaterButton.Content = IsRu ? "Отмена" : "Cancel";
                    PrimaryActionButton.Visibility = Visibility.Collapsed;
                    break;
                case UiState.WaitingForRevit:
                    CancelOrLaterButton.Content = IsRu ? "Отменить установку" : "Cancel installation";
                    PrimaryActionButton.Content = IsRu ? "Свернуть" : "Minimize";
                    PrimaryActionButton.Visibility = Visibility.Visible;
                    break;
                case UiState.Error:
                    CancelOrLaterButton.Content = IsRu ? "Закрыть" : "Close";
                    PrimaryActionButton.Content = IsRu ? "Повторить" : "Retry";
                    PrimaryActionButton.Visibility = Visibility.Visible;
                    break;
            }
        }

        private async void OnPrimaryActionClick(object sender, RoutedEventArgs e)
        {
            if (_uiState == UiState.Available)
            {
                await DownloadAndInstallAsync();
            }
            else if (_uiState == UiState.WaitingForRevit)
            {
                WindowState = WindowState.Minimized;
            }
            else if (_uiState == UiState.Error)
            {
                await CheckForUpdatesAsync();
            }
        }

        private void OnCancelOrLaterClick(object sender, RoutedEventArgs e)
        {
            if (_uiState == UiState.Checking || _uiState == UiState.Downloading)
            {
                _cts?.Cancel();
                Close();
                return;
            }

            if (_uiState == UiState.WaitingForRevit)
            {
                StopRevitWaitTimer();
                _state.PendingPostInstall = null;
                try { UpdateStateStore.SaveState(_ctx.StateFilePath, _state); } catch { /* ignore */ }
                Close();
                return;
            }

            Close();
        }

        private void OnSkipClick(object sender, RoutedEventArgs e)
        {
            if (_availableUpdate != null)
            {
                _state.SkippedVersion = _availableUpdate.Version;
                _state.AvailableUpdate = null;
                UpdateStateStore.SaveState(_ctx.StateFilePath, _state);
            }
            Close();
        }

        private void OnOpenReleaseClick(object sender, RoutedEventArgs e)
        {
            if (_availableUpdate != null && !string.IsNullOrWhiteSpace(_availableUpdate.ReleaseUrl))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = _availableUpdate.ReleaseUrl,
                        UseShellExecute = true
                    });
                }
                catch
                {
                    // Ignore browser launch error
                }
            }
        }

        private async Task DownloadAndInstallAsync()
        {
            if (_availableUpdate == null)
                return;

            SetUiState(UiState.Downloading);
            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 0;
            DownloadStatusText.Text = IsRu ? "Загрузка установщика..." : "Downloading installer...";
            DownloadBytesText.Text = IsRu ? "Подключение..." : "Connecting...";

            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            var progress = new Progress<DownloadProgress>(p =>
            {
                string unit = IsRu ? "МБ" : "MB";
                DownloadStatusText.Text = p.StatusText.Contains("SHA-256")
                    ? (IsRu ? "Проверка контрольной суммы SHA-256..." : "Verifying SHA-256 checksum...")
                    : (IsRu ? "Загрузка установщика..." : "Downloading installer...");

                if (p.TotalBytes > 0)
                {
                    double pct = Math.Min(100.0, (p.BytesReceived * 100.0) / p.TotalBytes);
                    DownloadProgressBar.IsIndeterminate = false;
                    DownloadProgressBar.Value = pct;
                    double recMb = p.BytesReceived / (1024.0 * 1024.0);
                    double totMb = p.TotalBytes / (1024.0 * 1024.0);
                    DownloadBytesText.Text = string.Format(
                        CultureInfo.InvariantCulture,
                        "{0:0.0} / {1:0.0} {2} ({3:0}%)",
                        recMb, totMb, unit, pct);
                }
                else
                {
                    DownloadProgressBar.IsIndeterminate = true;
                    double recMb = p.BytesReceived / (1024.0 * 1024.0);
                    DownloadBytesText.Text = string.Format(
                        CultureInfo.InvariantCulture,
                        "{0:0.0} {1}",
                        recMb, unit);
                }
            });

            try
            {
                _downloadedInstallerPath = await UpdateService.DownloadInstallerAsync(
                    _availableUpdate,
                    _ctx.UpdatesDirectory,
                    _ctx.Config.Version,
                    _ctx.Config.McpName,
                    progress,
                    _cts.Token);

                _state.PendingPostInstall = new PendingPostInstallRecord
                {
                    FromVersion = _ctx.Config.Version,
                    ToVersion = _availableUpdate.Version,
                    Releases = _availableUpdate.Releases
                };
                UpdateStateStore.SaveState(_ctx.StateFilePath, _state);

                int running = UpdateService.CountRunningRevitProcesses();
                if (running == 0)
                {
                    await LaunchInstallerAndExitAsync();
                }
                else
                {
                    StartWaitingForRevit(running);
                }
            }
            catch (OperationCanceledException)
            {
                ShowAvailableState();
            }
            catch (Exception ex)
            {
                ShowErrorState(ex.Message);
            }
        }

        private void StartWaitingForRevit(int initialCount)
        {
            _lastRevitCount = initialCount;
            SetUiState(UiState.WaitingForRevit);
            RevitCountText.Text = IsRu
                ? $"Открыто окон Revit: {initialCount}"
                : $"Open Revit windows: {initialCount}";

            StopRevitWaitTimer();
            _revitWaitTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _revitWaitTimer.Tick += async (s, e) =>
            {
                if (_launchingInstaller) return;

                int count = UpdateService.CountRunningRevitProcesses();
                if (count > 0)
                {
                    _lastRevitCount = count;
                    RevitCountText.Text = IsRu
                        ? $"Открыто окон Revit: {count}"
                        : $"Open Revit windows: {count}";
                    return;
                }

                StopRevitWaitTimer();
                RevitCountText.Text = IsRu
                    ? "Все окна Revit закрыты. Подготовка установки..."
                    : "All Revit windows closed. Starting installation...";
                await Task.Delay(1500);

                int recheck = UpdateService.CountRunningRevitProcesses();
                if (recheck > 0)
                {
                    StartWaitingForRevit(recheck);
                    return;
                }

                await LaunchInstallerAndExitAsync();
            };
            _revitWaitTimer.Start();
        }

        private async Task LaunchInstallerAndExitAsync()
        {
            if (_launchingInstaller || string.IsNullOrWhiteSpace(_downloadedInstallerPath))
                return;

            _launchingInstaller = true;
            try
            {
                await Task.Delay(300);
                UpdateService.LaunchSilentInstaller(_downloadedInstallerPath!);
                Application.Current.Shutdown(0);
            }
            catch (Exception ex)
            {
                _launchingInstaller = false;
                ShowErrorState(IsRu
                    ? $"Не удалось запустить установщик:\n{ex.Message}"
                    : $"Failed to launch installer:\n{ex.Message}");
            }
        }

        private void StopRevitWaitTimer()
        {
            if (_revitWaitTimer != null)
            {
                _revitWaitTimer.Stop();
                _revitWaitTimer = null;
            }
        }

        private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            _cts?.Cancel();
            StopRevitWaitTimer();
        }
    }
}
