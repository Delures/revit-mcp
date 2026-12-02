using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using RevitMCP.Localization;
using RevitMCP.Shared.Updates;
using WinForms = System.Windows.Forms;

namespace RevitMCP.Updater
{
    public static class PostInstallNotifier
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public static void Run(UpdaterRuntimeContext ctx)
        {
            UpdateState state = LoadStateWithRetry(ctx.StateFilePath);
            string lang = UpdateLanguage.ResolveLanguage(state.PreferredLanguage);

            string title = UiLocalization.Format("Loc.Notify.TitleFormat", lang, ctx.Config.McpTitle, ctx.Config.Version);
            string message = UiLocalization.Format("Loc.Notify.SingleFormat", lang, ctx.Config.Version);

            if (state.PendingPostInstall != null)
            {
                var pending = state.PendingPostInstall;
                string toVersion = !string.IsNullOrWhiteSpace(pending.ToVersion)
                    ? pending.ToVersion
                    : ctx.Config.Version;

                state.LastAppliedUpdate = new AppliedUpdateRecord
                {
                    FromVersion = pending.FromVersion,
                    ToVersion = toVersion,
                    InstalledAtUtc = DateTime.UtcNow,
                    Releases = pending.Releases ?? ctx.Config.RecentReleases,
                    SeenInPane = false
                };

                state.PendingPostInstall = null;
                state.AvailableUpdate = null;
                state.SkippedVersion = null;

                try
                {
                    UpdateStateStore.SaveState(ctx.StateFilePath, state);
                }
                catch
                {
                    // Ignore state save failure during post-install
                }

                title = UiLocalization.Format("Loc.Notify.TitleFormat", lang, ctx.Config.McpTitle, toVersion);
                int count = state.LastAppliedUpdate.Releases?.Count ?? 0;
                message = (count > 1 && !string.IsNullOrWhiteSpace(pending.FromVersion))
                    ? UiLocalization.Format("Loc.Notify.MultiFormat", lang, pending.FromVersion, toVersion, count)
                    : UiLocalization.Format("Loc.Notify.SingleFormat", lang, toVersion);
            }
            else if (state.AvailableUpdate != null &&
                     SemVersion.TryParse(ctx.Config.Version, out var curVer) &&
                     SemVersion.TryParse(state.AvailableUpdate.Version, out var availVer) &&
                     curVer != null && availVer != null && curVer >= availVer)
            {
                state.AvailableUpdate = null;
                try
                {
                    UpdateStateStore.SaveState(ctx.StateFilePath, state);
                }
                catch
                {
                    // Ignore
                }
            }

            UpdateService.CleanupUpdatesDirectory(ctx.UpdatesDirectory);

            ShowToastBlocking(title, message);
        }

        public static void ShowToastAsync(string title, string message, bool isError = false)
        {
            try
            {
                var thread = new Thread(() => ShowToastBlocking(title, message, isError))
                {
                    IsBackground = true
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
            catch
            {
                // Ignore toast failures
            }
        }

        public static void ShowToastBlocking(string title, string message, bool isError = false)
        {
            ShowBalloonNotification(
                title,
                message,
                isError ? WinForms.ToolTipIcon.Error : WinForms.ToolTipIcon.Info);
        }

        private static UpdateState LoadStateWithRetry(string stateFilePath)
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    return UpdateStateStore.LoadState(stateFilePath);
                }
                catch
                {
                    Thread.Sleep(200);
                }
            }
            return new UpdateState();
        }

        private static void ShowBalloonNotification(string title, string message, WinForms.ToolTipIcon tipIcon)
        {
            IntPtr hIcon = IntPtr.Zero;
            Icon? customIcon = null;
            try
            {
                using (var appContext = new WinForms.ApplicationContext())
                using (var notifyIcon = new WinForms.NotifyIcon())
                {
                    customIcon = TryLoadAppIcon(out hIcon);
                    notifyIcon.Icon = customIcon ?? SystemIcons.Information;
                    notifyIcon.Visible = true;
                    notifyIcon.BalloonTipTitle = title;
                    notifyIcon.BalloonTipText = message;
                    notifyIcon.BalloonTipIcon = tipIcon;

                    using (var timer = new WinForms.Timer { Interval = 7000 })
                    {
                        timer.Tick += (s, e) =>
                        {
                            timer.Stop();
                            notifyIcon.Visible = false;
                            appContext.ExitThread();
                        };
                        notifyIcon.BalloonTipClosed += (s, e) =>
                        {
                            timer.Stop();
                            notifyIcon.Visible = false;
                            appContext.ExitThread();
                        };
                        notifyIcon.BalloonTipClicked += (s, e) =>
                        {
                            timer.Stop();
                            notifyIcon.Visible = false;
                            appContext.ExitThread();
                        };

                        timer.Start();
                        notifyIcon.ShowBalloonTip(6500);
                        WinForms.Application.Run(appContext);
                    }
                }
            }
            catch
            {
                // Notification failure must never break silent post-install
            }
            finally
            {
                customIcon?.Dispose();
                if (hIcon != IntPtr.Zero)
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        private static Icon? TryLoadAppIcon(out IntPtr hIcon)
        {
            hIcon = IntPtr.Zero;
            try
            {
                var uri = new Uri("pack://application:,,,/RevitMCP.Updater;component/Resources/icon32.png", UriKind.Absolute);
                var resourceInfo = Application.GetResourceStream(uri);
                if (resourceInfo?.Stream != null)
                {
                    using (resourceInfo.Stream)
                    using (var bmp = new Bitmap(resourceInfo.Stream))
                    {
                        hIcon = bmp.GetHicon();
                        return Icon.FromHandle(hIcon);
                    }
                }
            }
            catch
            {
                // Fallback to SystemIcons.Information
            }
            return null;
        }
    }
}
