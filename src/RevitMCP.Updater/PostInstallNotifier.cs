using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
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
            bool ru = UpdateLanguage.ResolveLanguage(state.PreferredLanguage) == UpdateLanguage.Russian;

            string title = ru
                ? $"{ctx.Config.McpTitle} обновлён до v{ctx.Config.Version}"
                : $"{ctx.Config.McpTitle} updated to v{ctx.Config.Version}";
            string message = ru
                ? $"Установлена версия v{ctx.Config.Version}. Подробности — в панели агента Revit."
                : $"Version v{ctx.Config.Version} installed. Open the Revit agent pane for details.";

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

                title = ru
                    ? $"{ctx.Config.McpTitle} обновлён до v{toVersion}"
                    : $"{ctx.Config.McpTitle} updated to v{toVersion}";
                int count = state.LastAppliedUpdate.Releases?.Count ?? 0;
                if (count > 1 && !string.IsNullOrWhiteSpace(pending.FromVersion))
                {
                    message = ru
                        ? $"Обновлено с v{pending.FromVersion} до v{toVersion} ({count} верс.). Подробности — в панели агента Revit."
                        : $"Updated from v{pending.FromVersion} to v{toVersion} ({count} releases). Open the Revit agent pane for details.";
                }
                else
                {
                    message = ru
                        ? $"Установлена версия v{toVersion}. Подробности — в панели агента Revit."
                        : $"Version v{toVersion} installed. Open the Revit agent pane for details.";
                }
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

            ShowBalloonNotification(title, message);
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

        private static void ShowBalloonNotification(string title, string message)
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
                    notifyIcon.BalloonTipIcon = WinForms.ToolTipIcon.Info;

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
