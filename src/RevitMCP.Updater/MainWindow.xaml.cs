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
        private AvailableUpdateInfo? _availableUpdate;
        private string? _downloadedInstallerPath;
        private CancellationTokenSource? _cts;
        private DispatcherTimer? _revitWaitTimer;
        private bool _launchingInstaller;
        private UiState _uiState;

        public MainWindow(UpdaterRuntimeContext ctx, UpdaterMode mode)
        {
            InitializeComponent();
            _ctx = ctx;
            _mode = mode;
            _state = UpdateStateStore.LoadState(_ctx.StateFilePath);
            HeaderTitleText.Text = $"Обновление {_ctx.Config.McpTitle}";

            Loaded += OnLoaded;
            Closing += OnWindowClosing;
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
                ShowErrorState("Для этой сборки источник обновлений отключён (не задан manifestUrl).");
                return;
            }

            SetUiState(UiState.Checking);
            HeaderSubtitleText.Text = $"Текущая версия: v{_ctx.Config.Version}";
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
                ShowErrorState("Проверка обновлений отменена или превышен таймаут ожидания.");
            }
            catch (Exception ex)
            {
                ShowErrorState($"Не удалось получить информацию об обновлениях:\n{ex.Message}");
            }
        }

        private void ShowUpToDateState()
        {
            SetUiState(UiState.UpToDate);
            HeaderSubtitleText.Text = $"Установлена версия v{_ctx.Config.Version}";
            SizeBadgeText.Text = string.Empty;
            UpToDateTitleText.Text = "Установлена последняя версия";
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
            SizeBadgeText.Text = _availableUpdate.SizeBytes > 0
                ? $"{(_availableUpdate.SizeBytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture)} МБ"
                : string.Empty;

            int count = _availableUpdate.Releases?.Count ?? 0;
            ReleasesHeaderText.Text = count > 1
                ? $"Что нового (обновление через {count} верс.):"
                : "Что нового:";

            ReleasesItemsControl.ItemsSource = _availableUpdate.Releases;

            if (!string.IsNullOrWhiteSpace(_availableUpdate.ReleaseUrl))
            {
                ReleaseLinkBlock.Visibility = Visibility.Visible;
            }
            else
            {
                ReleaseLinkBlock.Visibility = Visibility.Collapsed;
            }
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
                    CancelOrLaterButton.Content = "Отмена";
                    PrimaryActionButton.Visibility = Visibility.Collapsed;
                    break;
                case UiState.UpToDate:
                    CancelOrLaterButton.Content = "Закрыть";
                    PrimaryActionButton.Visibility = Visibility.Collapsed;
                    break;
                case UiState.Available:
                    CancelOrLaterButton.Content = "Позже";
                    PrimaryActionButton.Content = "Скачать и установить";
                    PrimaryActionButton.Visibility = Visibility.Visible;
                    break;
                case UiState.Downloading:
                    CancelOrLaterButton.Content = "Отмена";
                    PrimaryActionButton.Visibility = Visibility.Collapsed;
                    break;
                case UiState.WaitingForRevit:
                    CancelOrLaterButton.Content = "Отменить установку";
                    PrimaryActionButton.Content = "Свернуть";
                    PrimaryActionButton.Visibility = Visibility.Visible;
                    break;
                case UiState.Error:
                    CancelOrLaterButton.Content = "Закрыть";
                    PrimaryActionButton.Content = "Повторить";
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
            DownloadStatusText.Text = "Загрузка установщика...";
            DownloadBytesText.Text = "Подключение...";

            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            var progress = new Progress<DownloadProgress>(p =>
            {
                DownloadStatusText.Text = p.StatusText;
                if (p.TotalBytes > 0)
                {
                    double pct = Math.Min(100.0, (p.BytesReceived * 100.0) / p.TotalBytes);
                    DownloadProgressBar.IsIndeterminate = false;
                    DownloadProgressBar.Value = pct;
                    double recMb = p.BytesReceived / (1024.0 * 1024.0);
                    double totMb = p.TotalBytes / (1024.0 * 1024.0);
                    DownloadBytesText.Text = string.Format(
                        CultureInfo.InvariantCulture,
                        "{0:0.0} / {1:0.0} МБ ({2:0}%)",
                        recMb, totMb, pct);
                }
                else
                {
                    DownloadProgressBar.IsIndeterminate = true;
                    double recMb = p.BytesReceived / (1024.0 * 1024.0);
                    DownloadBytesText.Text = string.Format(
                        CultureInfo.InvariantCulture,
                        "{0:0.0} МБ",
                        recMb);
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
            SetUiState(UiState.WaitingForRevit);
            RevitCountText.Text = $"Открыто окон Revit: {initialCount}";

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
                    RevitCountText.Text = $"Открыто окон Revit: {count}";
                    return;
                }

                StopRevitWaitTimer();
                RevitCountText.Text = "Все окна Revit закрыты. Подготовка установки...";
                await Task.Delay(1500);

                // Re-check in case user opened a new Revit window during the grace period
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
                ShowErrorState($"Не удалось запустить установщик:\n{ex.Message}");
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
