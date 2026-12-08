using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using RevitMCP.Localization;
using RevitMCP.Shared.Updates;

namespace RevitMCP.Updater
{
    public enum UpdaterMode
    {
        Manual,
        Background,
        Install,
        PostInstall,
        RegisterTask,
        UnregisterTask,
        Repair
    }

    public partial class App : Application
    {
        private Mutex? _singleInstanceMutex;

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            UpdaterMode mode = ParseMode(e.Args);
            UpdaterRuntimeContext ctx = UpdateService.ResolveContext();

            // Task registration must work even when another updater window is already open.
            if (mode == UpdaterMode.RegisterTask)
            {
                UpdateTaskRegistrar.Register(ctx);
                Shutdown(0);
                return;
            }

            if (mode == UpdaterMode.UnregisterTask)
            {
                UpdateTaskRegistrar.Unregister(ctx);
                Shutdown(0);
                return;
            }

            if (mode == UpdaterMode.PostInstall)
            {
                PostInstallNotifier.Run(ctx);
                Shutdown(0);
                return;
            }

            string mutexName = $@"Local\{ctx.Config.McpName}-Updater";
            bool createdNew;
            try
            {
                _singleInstanceMutex = new Mutex(true, mutexName, out createdNew);
            }
            catch
            {
                createdNew = true;
            }

            if (!createdNew)
            {
                Shutdown(0);
                return;
            }

            if (mode == UpdaterMode.Background)
            {
                await RunBackgroundCheckAsync(ctx);
                Shutdown(0);
                return;
            }

            var window = new MainWindow(ctx, mode);
            MainWindow = window;
            window.Show();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            catch
            {
                // Ignore if mutex was not owned
            }
            _singleInstanceMutex?.Dispose();
            base.OnExit(e);
        }

        private static UpdaterMode ParseMode(string[] args)
        {
            if (args != null)
            {
                foreach (string arg in args)
                {
                    switch (arg.Trim().ToLowerInvariant())
                    {
                        case "--background":
                            return UpdaterMode.Background;
                        case "--install":
                            return UpdaterMode.Install;
                        case "--post-install":
                            return UpdaterMode.PostInstall;
                        case "--register-task":
                            return UpdaterMode.RegisterTask;
                        case "--unregister-task":
                            return UpdaterMode.UnregisterTask;
                        case "--repair":
                            return UpdaterMode.Repair;
                        case "--manual":
                            return UpdaterMode.Manual;
                    }
                }
            }
            return UpdaterMode.Manual;
        }

        private static async Task RunBackgroundCheckAsync(UpdaterRuntimeContext ctx)
        {
            try
            {
                InstalledVersions installed = InstalledVersionProbe.Read(ctx.RootDirectory);
                string currentVersion = installed.Minimum ?? ctx.Config.Version;

                PendingInstallRecord? pending = UpdateStateStore.LoadPendingInstall(ctx.RootDirectory);
                if (pending != null)
                {
                    await FinishInterruptedInstallAsync(ctx, pending).ConfigureAwait(false);
                    return;
                }

                if (string.IsNullOrWhiteSpace(ctx.Config.ManifestUrl))
                    return;

                UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);

                // Clean up obsolete pending state if current version already caught up
                if (state.AvailableUpdate != null &&
                    SemVersion.TryParse(currentVersion, out var currentVer) &&
                    SemVersion.TryParse(state.AvailableUpdate.Version, out var availVer) &&
                    currentVer != null && availVer != null && currentVer >= availVer)
                {
                    state.AvailableUpdate = null;
                    UpdateStateStore.SaveState(ctx.StateFilePath, state);
                }

                if (!state.AutoCheckEnabled)
                    return;

                DateTime now = DateTime.UtcNow;
                if (!UpdateStateStore.IsCheckDue(state, now, TimeSpan.FromHours(12)))
                    return;

                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                {
                    var manifest = await UpdateService.FetchManifestAsync(
                        ctx.Config.ManifestUrl,
                        currentVersion,
                        ctx.Config.McpName,
                        UpdateLanguage.English,
                        cts.Token).ConfigureAwait(false);

                    state.LastCheckedUtc = now;
                    state.AvailableUpdate = ReleaseNotesSelector.EvaluateManifest(
                        manifest,
                        currentVersion,
                        state.SkippedVersion,
                        now);

                    UpdateStateStore.SaveState(ctx.StateFilePath, state);
                }

                if (state.AvailableUpdate != null)
                {
                    NotifyAvailable(ctx, state, state.AvailableUpdate);
                }
            }
            catch
            {
                // Background check must NEVER surface dialogs or crash
            }
        }

        private static async Task FinishInterruptedInstallAsync(
            UpdaterRuntimeContext ctx,
            PendingInstallRecord pending)
        {
            InstalledVersions installed = InstalledVersionProbe.Read(ctx.RootDirectory);
            if (installed.IsComplete(pending.ToVersion))
            {
                UpdateStateStore.ClearPendingInstall(ctx.RootDirectory);
                UpdateService.CleanupUpdatesDirectory(ctx.UpdatesDirectory);

                UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
                state.AvailableUpdate = null;
                state.PendingPostInstall = null;
                UpdateStateStore.SaveState(ctx.StateFilePath, state);

                UpdateLog.Write(
                    ctx.RootDirectory,
                    $"Interrupted update to {pending.ToVersion} is complete; marker cleared.");
                return;
            }

            if (!File.Exists(pending.InstallerPath) ||
                !UpdateStateStore.VerifyFileSha256(pending.InstallerPath, pending.Sha256))
            {
                UpdateLog.Write(
                    ctx.RootDirectory,
                    $"Interrupted update to {pending.ToVersion}: installer is missing or invalid.");
                NotifyRepair(ctx, pending.ToVersion, installerMissing: true);
                return;
            }

            if (UpdateService.CountRunningRevitProcesses() > 0)
            {
                NotifyRepair(ctx, pending.ToVersion, installerMissing: false);
                return;
            }

            UpdateLog.Write(
                ctx.RootDirectory,
                $"Retrying interrupted update to {pending.ToVersion} from {pending.InstallerPath}.");

            pending.Attempts++;
            UpdateStateStore.SavePendingInstall(ctx.RootDirectory, pending);

            UpdateService.LaunchSilentInstaller(
                pending.InstallerPath,
                ctx.RootDirectory,
                verySilent: false);

            await Task.CompletedTask.ConfigureAwait(false);
        }

        private static void NotifyAvailable(
            UpdaterRuntimeContext ctx,
            UpdateState state,
            AvailableUpdateInfo update)
        {
            DateTime now = DateTime.UtcNow;
            if (state.LastNotifiedVersion == update.Version &&
                state.LastNotifiedUtc.HasValue &&
                now - state.LastNotifiedUtc.Value < TimeSpan.FromHours(24))
            {
                return;
            }

            state.LastNotifiedVersion = update.Version;
            state.LastNotifiedUtc = now;
            UpdateStateStore.SaveState(ctx.StateFilePath, state);

            string lang = UpdateLanguage.ResolveLanguage(state.PreferredLanguage);
            string title = UiLocalization.Format(
                "Loc.Notify.AvailableTitleFormat", lang, ctx.Config.McpTitle, update.Version);
            string message = UiLocalization.Format(
                "Loc.Notify.AvailableFormat", lang, update.Version);

            PostInstallNotifier.ShowToastBlocking(
                title,
                message,
                onClick: () => LaunchUpdater(ctx, "--manual"));
        }

        private static void NotifyRepair(
            UpdaterRuntimeContext ctx,
            string targetVersion,
            bool installerMissing)
        {
            UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);
            string key = (installerMissing ? "repair-missing:" : "repair-pending:") + targetVersion;
            DateTime now = DateTime.UtcNow;

            if (state.LastNotifiedVersion == key &&
                state.LastNotifiedUtc.HasValue &&
                now - state.LastNotifiedUtc.Value < TimeSpan.FromHours(24))
            {
                return;
            }

            state.LastNotifiedVersion = key;
            state.LastNotifiedUtc = now;
            UpdateStateStore.SaveState(ctx.StateFilePath, state);

            string lang = UpdateLanguage.ResolveLanguage(state.PreferredLanguage);
            string title = UiLocalization.Format(
                "Loc.Notify.TitleFormat", lang, ctx.Config.McpTitle, targetVersion);
            string message = installerMissing
                ? UiLocalization.Format("Loc.Notify.RepairMissingFormat", lang, targetVersion)
                : UiLocalization.Format("Loc.Notify.RepairPendingFormat", lang, targetVersion);

            PostInstallNotifier.ShowToastBlocking(
                title,
                message,
                isError: installerMissing,
                onClick: () => LaunchUpdater(ctx, installerMissing ? "--manual" : "--repair"));
        }

        private static void LaunchUpdater(UpdaterRuntimeContext ctx, string arguments)
        {
            try
            {
                string exe = UpdateStateStore.GetUpdaterExePath(ctx.RootDirectory);
                if (!File.Exists(exe))
                    return;

                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = arguments,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? ctx.RootDirectory,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                UpdateLog.Write(ctx.RootDirectory, $"Could not launch updater {arguments}: {ex.Message}");
            }
        }
    }
}
