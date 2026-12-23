using System;
using System.Threading;
using Avalonia;
using RevitMCP.App.Updates;
using RevitMCP.Shared;
using RevitMCP.Shared.AppControl;

namespace RevitMCP.App
{
    public sealed class AppLaunchOptions
    {
        public bool StartInTray { get; set; }
        public string InitialTab { get; set; } = "activity";
        public int? FocusProcessId { get; set; }
        public string? McpName { get; set; }
        public bool AutoCheckUpdates { get; set; }
        public bool AutoInstallUpdate { get; set; }
        public bool PostInstallNotify { get; set; }
        public bool RegisterTask { get; set; }
        public bool UnregisterTask { get; set; }
    }

    internal static class Program
    {
        public static AppLaunchOptions LaunchOptions { get; private set; } = new AppLaunchOptions();
        private static Mutex? _singleInstanceMutex;

        [STAThread]
        public static void Main(string[] args)
        {
            LaunchOptions = ParseArgs(args);
            McpStorageContext.Initialize(LaunchOptions.McpName);

            if (LaunchOptions.RegisterTask || LaunchOptions.UnregisterTask)
            {
                UpdaterRuntimeContext ctx = UpdateService.ResolveContext();
                if (LaunchOptions.RegisterTask) UpdateTaskRegistrar.Register(ctx);
                else UpdateTaskRegistrar.Unregister(ctx);
                return;
            }

            string mutexName = $@"Local\{McpStorageContext.McpName}-App";
            _singleInstanceMutex = new Mutex(true, mutexName, out bool createdNew);
            if (!createdNew)
            {
                if (LaunchOptions.AutoInstallUpdate)
                {
                    AppControlPipe.TrySend(new AppControlMessage { Command = AppControlCommands.InstallUpdate }, timeoutMs: 400);
                }
                else if (LaunchOptions.AutoCheckUpdates)
                {
                    AppControlPipe.TrySend(new AppControlMessage { Command = AppControlCommands.CheckUpdates }, timeoutMs: 400);
                }
                else if (!LaunchOptions.StartInTray)
                {
                    AppControlPipe.TrySend(new AppControlMessage
                    {
                        Command = AppControlCommands.Show,
                        Tab = LaunchOptions.InitialTab,
                        ProcessId = LaunchOptions.FocusProcessId
                    }, timeoutMs: 400);
                }
                return;
            }

            try
            {
                BuildAvaloniaApp()
                    .StartWithClassicDesktopLifetime(args);
            }
            finally
            {
                try { _singleInstanceMutex.ReleaseMutex(); } catch { }
                _singleInstanceMutex.Dispose();
            }
        }

        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .WithInterFont()
                .LogToTrace();

        private static AppLaunchOptions ParseArgs(string[] args)
        {
            var opts = new AppLaunchOptions();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--tray" || a == "--background")
                {
                    opts.StartInTray = true;
                    if (a == "--background") opts.AutoCheckUpdates = true;
                }
                else if (a == "--show")
                {
                    opts.StartInTray = false;
                }
                else if (a == "--post-install")
                {
                    opts.StartInTray = true;
                    opts.PostInstallNotify = true;
                }
                else if (a == "--manual")
                {
                    opts.StartInTray = false;
                    opts.InitialTab = "updates";
                    opts.AutoCheckUpdates = true;
                }
                else if (a == "--install" || a == "--repair")
                {
                    opts.StartInTray = false;
                    opts.InitialTab = "updates";
                    opts.AutoInstallUpdate = true;
                }
                else if (a == "--register-task")
                {
                    opts.RegisterTask = true;
                }
                else if (a == "--unregister-task")
                {
                    opts.UnregisterTask = true;
                }
                else if (a == "--tab" && i + 1 < args.Length)
                {
                    opts.InitialTab = args[++i].ToLowerInvariant();
                }
                else if (a == "--pid" && i + 1 < args.Length && int.TryParse(args[++i], out int pid))
                {
                    opts.FocusProcessId = pid;
                }
                else if ((a == "--mcp-name" || a == "--name") && i + 1 < args.Length)
                {
                    opts.McpName = args[++i];
                }
            }
            return opts;
        }
    }
}
