using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using RevitMCP.Shared.Updates;

namespace RevitMCP.Updater
{
    public enum UpdaterMode
    {
        Manual,
        Background,
        Install,
        PostInstall
    }

    public partial class App : Application
    {
        private Mutex? _singleInstanceMutex;

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            UpdaterMode mode = ParseMode(e.Args);
            UpdaterRuntimeContext ctx = UpdateService.ResolveContext();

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

            ShutdownMode = ShutdownMode.OnMainWindowClose;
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
                if (string.IsNullOrWhiteSpace(ctx.Config.ManifestUrl))
                    return;

                UpdateState state = UpdateStateStore.LoadState(ctx.StateFilePath);

                // Clean up obsolete pending state if current version already caught up
                if (state.AvailableUpdate != null &&
                    SemVersion.TryParse(ctx.Config.Version, out var currentVer) &&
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
                        ctx.Config.Version,
                        ctx.Config.McpName,
                        UpdateLanguage.English,
                        cts.Token).ConfigureAwait(false);

                    state.LastCheckedUtc = now;
                    state.AvailableUpdate = ReleaseNotesSelector.EvaluateManifest(
                        manifest,
                        ctx.Config.Version,
                        state.SkippedVersion,
                        now);

                    UpdateStateStore.SaveState(ctx.StateFilePath, state);
                }
            }
            catch
            {
                // Background check must NEVER surface dialogs or crash
            }
        }
    }
}
