using System;
using System.Diagnostics;
using System.Globalization;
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
            Error
        }

        private readonly UpdaterRuntimeContext _ctx;
        private readonly UpdaterMode _mode;
        private UpdateState _state;
        private string _language;
        private AvailableUpdateInfo? _availableUpdate;
        private CancellationTokenSource? _cts;
        private bool _runningInBackground;
        private UiState _uiState;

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
            ErrorPanel.Visibility = uiState == UiState.Error ? Visibility.Visible : Visibility.Collapsed;

            LeftSecondaryButton.Visibility = uiState == UiState.Available ? Visibility.Visible : Visibility.Collapsed;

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
                case UiState.Error:
                    CancelOrLaterButton.Content = UiLocalization.Get("Loc.Updater.Close", _language);
                    PrimaryActionButton.Content = UiLocalization.Get("Loc.Updater.Retry", _language);
                    PrimaryActionButton.Visibility = Visibility.Visible;
                    break;
            }
        }

        private async void OnPrimaryActionClick(object sender, RoutedEventArgs e)
        {
            if (_uiState == UiState.Available)
            {
                await RunSilentBackgroundUpdateAsync();
            }
            else if (_uiState == UiState.Error)
            {
                await CheckForUpdatesAsync();
            }
        }

        private void OnCancelOrLaterClick(object sender, RoutedEventArgs e)
        {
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

        private async Task RunSilentBackgroundUpdateAsync()
        {
            if (_availableUpdate == null)
                return;

            _runningInBackground = true;
            Hide();

            string toastTitle = UiLocalization.Format("Loc.Updater.WindowTitleFormat", _language, _ctx.Config.McpTitle);
            string toastBody = UiLocalization.Format("Loc.Updater.BackgroundStartedFormat", _language, _availableUpdate.Version);
            PostInstallNotifier.ShowToastAsync(toastTitle, toastBody);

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
                    progress: null,
                    _cts.Token);

                _state.PendingPostInstall = new PendingPostInstallRecord
                {
                    FromVersion = _ctx.Config.Version,
                    ToVersion = _availableUpdate.Version,
                    Releases = _availableUpdate.Releases
                };
                UpdateStateStore.SaveState(_ctx.StateFilePath, _state);

                while (true)
                {
                    while (UpdateService.CountRunningRevitProcesses() > 0)
                    {
                        await Task.Delay(1500);
                    }

                    await Task.Delay(1500);
                    if (UpdateService.CountRunningRevitProcesses() == 0)
                    {
                        break;
                    }
                }

                UpdateService.LaunchSilentInstaller(installerPath);
                Application.Current.Shutdown(0);
            }
            catch (Exception ex)
            {
                string errTitle = UiLocalization.Get("Loc.Updater.ErrorTitle", _language);
                PostInstallNotifier.ShowToastBlocking(errTitle, ex.Message, isError: true);
                Application.Current.Shutdown(1);
            }
        }

        private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_runningInBackground)
            {
                _cts?.Cancel();
            }
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            if (!_runningInBackground)
            {
                Application.Current.Shutdown(0);
            }
        }
    }
}
