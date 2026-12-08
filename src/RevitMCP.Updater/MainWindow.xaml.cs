using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using RevitMCP.Localization;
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
            Progress,
            Error
        }

        private readonly UpdaterRuntimeContext _ctx;
        private readonly UpdaterMode _mode;
        private UpdateState _state;
        private string _language;
        private AvailableUpdateInfo? _availableUpdate;
        private CancellationTokenSource? _cts;
        private ShutdownGuard? _shutdownGuard;
        private UiState _uiState;
        private string _activeVersion = string.Empty;
        private bool _updateInProgress;
        private bool _installing;
        private bool _allowClose;
        private long _lastProgressTicks = long.MinValue;

        public MainWindow(UpdaterRuntimeContext ctx, UpdaterMode mode)
        {
            InitializeComponent();
            _ctx = ctx;
            _mode = mode;
            _state = UpdateStateStore.LoadState(_ctx.StateFilePath);
            _language = UpdateLanguage.ResolveLanguage(_state.PreferredLanguage);

            ApplyLocalization();

            Loaded += OnLoaded;
            Closing += OnWindowClosing;
            Closed += OnWindowClosed;
        }

        private void ApplyLocalization()
        {
            UiLocalization.ApplyTo(Application.Current.Resources, _language);

            string title = UiLocalization.Format("Loc.Updater.WindowTitleFormat", _language, _ctx.Config.McpTitle);
            Title = title;
            HeaderTitleText.Text = title;
            ReleaseHyperlinkRun.Text = UiLocalization.Get("Loc.Updater.OpenOnGitHub", _language);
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

            ApplyLocalization();
            RefreshCurrentViewLanguage();
        }

        private void RefreshCurrentViewLanguage()
        {
            switch (_uiState)
            {
                case UiState.Checking:
                    HeaderSubtitleText.Text = UiLocalization.Format("Loc.Updater.CurrentVersionFormat", _language, _ctx.Config.Version);
                    SetUiState(UiState.Checking);
                    break;
                case UiState.UpToDate:
                    ShowUpToDateState();
                    break;
                case UiState.Available:
                    ShowAvailableState();
                    break;
                case UiState.Progress:
                    ApplyProgressTexts();
                    break;
                case UiState.Error:
                    SetUiState(UiState.Error);
                    break;
            }
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_mode == UpdaterMode.Repair)
            {
                await RunRepairAsync();
                return;
            }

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
                ShowErrorState(UiLocalization.Get("Loc.Updater.ErrorNoManifestUrl", _language));
                return;
            }

            SetUiState(UiState.Checking);
            HeaderSubtitleText.Text = UiLocalization.Format("Loc.Updater.CurrentVersionFormat", _language, _ctx.Config.Version);
            SizeBadgeText.Text = string.Empty;

            _cts?.Dispose();
            _cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

            try
            {
                var manifest = await UpdateService.FetchManifestAsync(
                    _ctx.Config.ManifestUrl,
                    _ctx.Config.Version,
                    _ctx.Config.McpName,
                    _language,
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
                ShowErrorState(UiLocalization.Get("Loc.Updater.ErrorCanceledOrTimeout", _language));
            }
            catch (Exception ex)
            {
                ShowErrorState(UiLocalization.Format("Loc.Updater.ErrorFetchFailedFormat", _language, ex.Message));
            }
        }

        private void ShowUpToDateState()
        {
            SetUiState(UiState.UpToDate);
            HeaderSubtitleText.Text = UiLocalization.Format("Loc.Updater.InstalledVersionFormat", _language, _ctx.Config.Version);
            SizeBadgeText.Text = string.Empty;
            UpToDateTitleText.Text = UiLocalization.Get("Loc.Updater.UpToDateTitle", _language);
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
                string unit = UiLocalization.Get("Loc.UnitMb", _language);
                SizeBadgeText.Text = $"{(_availableUpdate.SizeBytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture)} {unit}";
            }
            else
            {
                SizeBadgeText.Text = string.Empty;
            }

            int count = _availableUpdate.Releases?.Count ?? 0;
            ReleasesHeaderText.Text = count > 1
                ? UiLocalization.Format("Loc.Updater.WhatsNewMultiFormat", _language, count)
                : UiLocalization.Get("Loc.Updater.WhatsNewSingle", _language);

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
            ProgressPanel.Visibility = uiState == UiState.Progress ? Visibility.Visible : Visibility.Collapsed;
            ErrorPanel.Visibility = uiState == UiState.Error ? Visibility.Visible : Visibility.Collapsed;

            LeftSecondaryButton.Visibility = uiState == UiState.Available ? Visibility.Visible : Visibility.Collapsed;
            CancelOrLaterButton.Visibility = Visibility.Visible;

            switch (uiState)
            {
                case UiState.Checking:
                    CancelOrLaterButton.Content = UiLocalization.Get("Loc.Updater.Cancel", _language);
                    PrimaryActionButton.Visibility = Visibility.Collapsed;
                    break;
                case UiState.UpToDate:
                    CancelOrLaterButton.Content = UiLocalization.Get("Loc.Updater.Close", _language);
                    PrimaryActionButton.Visibility = Visibility.Collapsed;
                    break;
                case UiState.Available:
                    CancelOrLaterButton.Content = UiLocalization.Get("Loc.Updater.Later", _language);
                    PrimaryActionButton.Content = UiLocalization.Get("Loc.Updater.DownloadAndInstall", _language);
                    PrimaryActionButton.Visibility = Visibility.Visible;
                    break;
                case UiState.Progress:
                    CancelOrLaterButton.Content = UiLocalization.Get("Loc.Updater.Cancel", _language);
                    CancelOrLaterButton.Visibility = _installing ? Visibility.Collapsed : Visibility.Visible;
                    PrimaryActionButton.Visibility = Visibility.Collapsed;
                    break;
                case UiState.Error:
                    CancelOrLaterButton.Content = UiLocalization.Get("Loc.Updater.Close", _language);
                    CancelOrLaterButton.Visibility = Visibility.Visible;
                    PrimaryActionButton.Content = UiLocalization.Get("Loc.Updater.Retry", _language);
                    PrimaryActionButton.Visibility = Visibility.Visible;
                    break;
            }
        }

        private async void OnPrimaryActionClick(object sender, RoutedEventArgs e)
        {
            if (_uiState == UiState.Available)
            {
                await RunUpdateWithProgressAsync();
            }
            else if (_uiState == UiState.Error)
            {
                await CheckForUpdatesAsync();
            }
        }

        private void OnCancelOrLaterClick(object sender, RoutedEventArgs e)
        {
            if (_uiState == UiState.Progress)
            {
                if (_installing)
                    return;

                var result = MessageBox.Show(
                    this,
                    UiLocalization.Get("Loc.Updater.CancelUpdateConfirm", _language),
                    Title,
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (result != MessageBoxResult.Yes)
                    return;

                _cts?.Cancel();
                UpdateStateStore.ClearPendingInstall(_ctx.RootDirectory);
                _allowClose = true;
                Close();
                return;
            }

            if (_uiState == UiState.Checking)
            {
                _cts?.Cancel();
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

        private async Task RunUpdateWithProgressAsync()
        {
            if (_availableUpdate == null)
                return;

            _activeVersion = _availableUpdate.Version;
            _updateInProgress = true;
            _installing = false;
            _allowClose = false;
            BeginProgress();

            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            try
            {
                string installerPath = await UpdateService.DownloadInstallerAsync(
                    _availableUpdate,
                    _ctx.UpdatesDirectory,
                    _ctx.Config.Version,
                    _ctx.Config.McpName,
                    _language,
                    new Progress<DownloadProgress>(OnDownloadProgress),
                    _cts.Token);

                SetProgressPhase("Loc.Updater.PhaseVerifying");
                SetProgressBar(100);

                UpdateStateStore.SavePendingInstall(_ctx.RootDirectory, new PendingInstallRecord
                {
                    FromVersion = _ctx.Config.Version,
                    ToVersion = _availableUpdate.Version,
                    InstallerPath = installerPath,
                    Sha256 = _availableUpdate.Sha256,
                    StartedAtUtc = DateTime.UtcNow,
                    Attempts = 1
                });

                await WaitForRevitAsync().ConfigureAwait(true);

                _installing = true;
                SetUiState(UiState.Progress);
                SetProgressBar(100);
                SetProgressPhase("Loc.Updater.PhaseInstalling");
                _shutdownGuard?.SetReason(ShutdownReason());

                UpdateService.LaunchSilentInstaller(installerPath, _ctx.RootDirectory, verySilent: false);
                Application.Current.Shutdown(0);
            }
            catch (OperationCanceledException)
            {
                ReleaseGuard();
                UpdateStateStore.ClearPendingInstall(_ctx.RootDirectory);
                UpdateService.DeletePartialDownload(
                    _ctx.UpdatesDirectory,
                    _availableUpdate.InstallerFile,
                    _availableUpdate.Version);

                _updateInProgress = false;
                _installing = false;
                ShowAvailableState();
            }
            catch (Exception ex)
            {
                ReleaseGuard();
                _updateInProgress = false;
                _installing = false;
                ShowErrorState(UiLocalization.Format("Loc.Updater.ErrorLaunchFailedFormat", _language, ex.Message));
            }
        }

        private async Task RunRepairAsync()
        {
            PendingInstallRecord? pending = UpdateStateStore.LoadPendingInstall(_ctx.RootDirectory);
            if (pending == null)
            {
                await CheckForUpdatesAsync();
                return;
            }

            InstalledVersions installed = InstalledVersionProbe.Read(_ctx.RootDirectory);
            if (installed.IsComplete(pending.ToVersion))
            {
                UpdateStateStore.ClearPendingInstall(_ctx.RootDirectory);
                UpdateService.CleanupUpdatesDirectory(_ctx.UpdatesDirectory);
                ShowUpToDateState();
                return;
            }

            if (!File.Exists(pending.InstallerPath) ||
                !UpdateStateStore.VerifyFileSha256(pending.InstallerPath, pending.Sha256))
            {
                ShowErrorState(UiLocalization.Get("Loc.Updater.ErrorRepairInstallerMissing", _language));
                return;
            }

            _activeVersion = pending.ToVersion;
            _updateInProgress = true;
            _installing = false;
            _allowClose = false;
            BeginProgress();

            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            try
            {
                int[] pids = UpdateService.GetRunningRevitProcessIds();
                if (pids.Length > 0)
                {
                    SetProgressPhase("Loc.Updater.PhaseWaitingRevitFormat", string.Join(", ", pids));
                }
                else
                {
                    SetProgressPhase("Loc.Updater.PhaseInstalling");
                }

                await WaitForRevitAsync().ConfigureAwait(true);

                _installing = true;
                SetUiState(UiState.Progress);
                SetProgressBar(100);
                SetProgressPhase("Loc.Updater.PhaseInstalling");
                _shutdownGuard?.SetReason(ShutdownReason());

                UpdateService.LaunchSilentInstaller(pending.InstallerPath, _ctx.RootDirectory, verySilent: false);
                Application.Current.Shutdown(0);
            }
            catch (OperationCanceledException)
            {
                ReleaseGuard();
                UpdateStateStore.ClearPendingInstall(_ctx.RootDirectory);
                _updateInProgress = false;
                _installing = false;
                ShowUpToDateState();
            }
            catch (Exception ex)
            {
                ReleaseGuard();
                _updateInProgress = false;
                _installing = false;
                ShowErrorState(UiLocalization.Format("Loc.Updater.ErrorLaunchFailedFormat", _language, ex.Message));
            }
        }

        private void BeginProgress()
        {
            SetUiState(UiState.Progress);
            SetProgressBar(0);
            ProgressDetailText.Text = string.Empty;
            SetProgressPhase("Loc.Updater.PhaseDownloadingFormat", _activeVersion);
            ApplyProgressTexts();

            if (_shutdownGuard == null)
            {
                _shutdownGuard = new ShutdownGuard();
                _shutdownGuard.Attach(this, ShutdownReason());
            }

            _shutdownGuard.Activate();
        }

        private void ApplyProgressTexts()
        {
            if (string.IsNullOrWhiteSpace(_activeVersion))
                return;

            ProgressTitleText.Text = UiLocalization.Format(
                "Loc.Updater.ProgressTitleFormat", _language, _ctx.Config.McpTitle, _activeVersion);

            ProgressPhaseText.Text = _phaseArgs.Length == 0
                ? UiLocalization.Get(_phaseKey, _language)
                : UiLocalization.Format(_phaseKey, _language, _phaseArgs);
        }

        private string _phaseKey = "Loc.Updater.PhaseDownloadingFormat";
        private object[] _phaseArgs = Array.Empty<object>();

        private void SetProgressPhase(string key, params object[] args)
        {
            _phaseKey = key;
            _phaseArgs = args ?? Array.Empty<object>();
            ApplyProgressTexts();
        }

        private void OnDownloadProgress(DownloadProgress progress)
        {
            if (progress.IsVerifying)
            {
                SetProgressPhase("Loc.Updater.PhaseVerifying");
                SetProgressBar(100);
                return;
            }

            long now = DateTime.UtcNow.Ticks;
            const long interval = 100 * TimeSpan.TicksPerMillisecond;
            if (now - _lastProgressTicks < interval)
                return;

            _lastProgressTicks = now;

            SetProgressBar(UpdateProgressText.Percent(progress.BytesReceived, progress.TotalBytes));
            ProgressDetailText.Text = UpdateProgressText.FormatDetail(
                progress.BytesReceived,
                progress.TotalBytes,
                UiLocalization.Get("Loc.UnitMb", _language),
                UiLocalization.Get("Loc.Updater.ProgressOf", _language),
                CultureInfo.CurrentCulture);

            SetProgressPhase("Loc.Updater.PhaseDownloadingFormat", _activeVersion);
            ApplyProgressTexts();
        }

        private void SetProgressBar(double percent)
        {
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;
            UpdateProgressBar.Value = percent;
        }

        private async Task WaitForRevitAsync()
        {
            while (true)
            {
                if (_cts != null)
                    _cts.Token.ThrowIfCancellationRequested();

                int[] pids = UpdateService.GetRunningRevitProcessIds();
                if (pids.Length == 0)
                    return;

                SetProgressPhase("Loc.Updater.PhaseWaitingRevitFormat", string.Join(", ", pids));
                await Task.Delay(2000, _cts?.Token ?? CancellationToken.None).ConfigureAwait(true);
            }
        }

        private string ShutdownReason()
        {
            return $"{_ctx.Config.McpTitle}: {UiLocalization.Get("Loc.Updater.DoNotPowerOff", _language)}";
        }

        private void ReleaseGuard()
        {
            _shutdownGuard?.Release();
            _shutdownGuard = null;
        }

        private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_updateInProgress || _allowClose)
            {
                if (!_updateInProgress)
                    _cts?.Cancel();
                return;
            }

            if (_installing)
            {
                e.Cancel = true;
                return;
            }

            var result = MessageBox.Show(
                this,
                UiLocalization.Get("Loc.Updater.CancelUpdateConfirm", _language),
                Title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }

            _allowClose = true;
            UpdateStateStore.ClearPendingInstall(_ctx.RootDirectory);
            _cts?.Cancel();
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            ReleaseGuard();
            Application.Current.Shutdown(0);
        }
    }
}
