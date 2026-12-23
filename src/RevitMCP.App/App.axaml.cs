using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using RevitMCP.App.Services;
using RevitMCP.Shared.AppControl;

namespace RevitMCP.App
{
    public partial class App : Application
    {
        private IClassicDesktopStyleApplicationLifetime? _desktop;
        private MainWindow? _mainWindow;
        private TrayIcon? _trayIcon;
        private AppControlPipeServer? _controlServer;
        private bool _isExplicitExit;

        private NativeMenuItem? _trayOpenItem;
        private NativeMenuItem? _trayClientsItem;
        private NativeMenuItem? _trayUpdatesItem;
        private NativeMenuItem? _trayExitItem;
        private string? _availableUpdateVersion;

        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                _desktop = desktop;
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

                _mainWindow = new MainWindow(this);
                desktop.MainWindow = _mainWindow;

                SetupTrayIcon(_mainWindow.CurrentLanguage);

                _controlServer = new AppControlPipeServer(OnControlMessage);
                _controlServer.Start();

                if (!Program.LaunchOptions.StartInTray)
                {
                    ShowMainWindow(Program.LaunchOptions.InitialTab, Program.LaunchOptions.FocusProcessId);
                }

                if (Program.LaunchOptions.AutoInstallUpdate)
                {
                    _ = _mainWindow.InstallAvailableUpdateAsync();
                }
                else if (Program.LaunchOptions.AutoCheckUpdates)
                {
                    _ = _mainWindow.CheckForUpdatesAsync(silentIfUpToDate: Program.LaunchOptions.StartInTray);
                }

                desktop.Exit += (_, _) =>
                {
                    _controlServer?.Dispose();
                    if (_trayIcon != null)
                    {
                        _trayIcon.IsVisible = false;
                        _trayIcon.Dispose();
                    }
                };
            }

            base.OnFrameworkInitializationCompleted();
        }

        public bool IsExplicitExit => _isExplicitExit;

        public void ShowMainWindow(string? tab = null, int? filterPid = null)
        {
            if (_mainWindow == null) return;

            if (!string.IsNullOrWhiteSpace(tab))
            {
                _mainWindow.SwitchTab(tab!);
            }

            if (filterPid.HasValue)
            {
                _mainWindow.SetSessionFilter(filterPid.Value);
            }

            if (!_mainWindow.IsVisible)
            {
                _mainWindow.Show();
            }

            if (_mainWindow.WindowState == WindowState.Minimized)
            {
                _mainWindow.WindowState = WindowState.Normal;
            }

            _mainWindow.Activate();
            _mainWindow.Topmost = true;
            _mainWindow.Topmost = false;
        }

        public void ExitApplication()
        {
            _isExplicitExit = true;
            _desktop?.Shutdown(0);
        }

        public void UpdateTrayLocalization(string lang)
        {
            if (_trayOpenItem != null) _trayOpenItem.Header = AppStrings.Get("Tray.Open", lang);
            if (_trayClientsItem != null) _trayClientsItem.Header = AppStrings.Get("Tray.Clients", lang);
            if (_trayUpdatesItem != null)
            {
                _trayUpdatesItem.Header = string.IsNullOrWhiteSpace(_availableUpdateVersion)
                    ? AppStrings.Get("Tray.Updates", lang)
                    : AppStrings.Format("Tray.InstallUpdate", lang, _availableUpdateVersion!);
            }
            if (_trayExitItem != null) _trayExitItem.Header = AppStrings.Get("Tray.Exit", lang);
        }

        public void UpdateTrayAvailableVersion(string? version, string lang)
        {
            _availableUpdateVersion = string.IsNullOrWhiteSpace(version) ? null : version;
            UpdateTrayLocalization(lang);
            if (_trayIcon != null && !string.IsNullOrWhiteSpace(_availableUpdateVersion))
            {
                _trayIcon.ToolTipText = AppStrings.Format("Updates.ToastTitle", lang, _availableUpdateVersion!);
            }
        }

        public void UpdateTrayTooltip(string tooltip)
        {
            if (_trayIcon != null)
            {
                _trayIcon.ToolTipText = tooltip;
            }
        }

        private void SetupTrayIcon(string lang)
        {
            try
            {
                using var iconStream = AssetLoader.Open(new Uri("avares://RevitMCP.App/Assets/RevitMCP.ico"));
                var menu = new NativeMenu();

                _trayOpenItem = new NativeMenuItem(AppStrings.Get("Tray.Open", lang));
                _trayOpenItem.Click += (_, _) => ShowMainWindow();

                _trayClientsItem = new NativeMenuItem(AppStrings.Get("Tray.Clients", lang));
                _trayClientsItem.Click += (_, _) => ShowMainWindow("clients");

                _trayUpdatesItem = new NativeMenuItem(AppStrings.Get("Tray.Updates", lang));
                _trayUpdatesItem.Click += (_, _) => ShowMainWindow("updates");

                _trayExitItem = new NativeMenuItem(AppStrings.Get("Tray.Exit", lang));
                _trayExitItem.Click += (_, _) => ExitApplication();

                menu.Items.Add(_trayOpenItem);
                menu.Items.Add(new NativeMenuItemSeparator());
                menu.Items.Add(_trayClientsItem);
                menu.Items.Add(_trayUpdatesItem);
                menu.Items.Add(new NativeMenuItemSeparator());
                menu.Items.Add(_trayExitItem);

                _trayIcon = new TrayIcon
                {
                    Icon = new WindowIcon(iconStream),
                    ToolTipText = "Revit MCP",
                    Menu = menu,
                    IsVisible = true
                };

                _trayIcon.Clicked += (_, _) => ShowMainWindow();
            }
            catch
            {
                // Tray icon is best-effort on headless/restricted environments
            }
        }

        private void OnControlMessage(AppControlMessage msg)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_mainWindow == null) return;

                switch (msg.Command)
                {
                    case AppControlCommands.Show:
                        ShowMainWindow(msg.Tab, msg.ProcessId);
                        break;

                    case AppControlCommands.Activity:
                        if (msg.Activity != null)
                        {
                            _mainWindow.PushLiveActivity(msg.Activity);
                        }
                        break;

                    case AppControlCommands.DocumentClosed:
                        if (!string.IsNullOrWhiteSpace(msg.DocumentKey))
                        {
                            _mainWindow.RemoveProjectActivity(msg.DocumentKey!);
                        }
                        break;

                    case AppControlCommands.CheckUpdates:
                        ShowMainWindow("updates");
                        _ = _mainWindow.CheckForUpdatesAsync(silentIfUpToDate: false);
                        break;

                    case AppControlCommands.InstallUpdate:
                        ShowMainWindow("updates");
                        _ = _mainWindow.InstallAvailableUpdateAsync();
                        break;
                }
            });
        }
    }
}
