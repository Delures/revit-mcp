using System;
using System.Collections.Generic;

namespace RevitMCP.App.Services
{
    public static class AppStrings
    {
        private static readonly Dictionary<string, (string En, string Ru)> Map = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Nav.Activity"] = ("Activity", "Активность"),
            ["Nav.Clients"] = ("AI Apps", "AI-клиенты"),
            ["Nav.Updates"] = ("Updates", "Обновления"),
            ["Nav.Settings"] = ("Settings", "Настройки"),

            ["Tray.Open"] = ("Open DraftCode Revit MCP", "Открыть DraftCode Revit MCP"),
            ["Tray.Clients"] = ("Connect AI Apps", "Подключить AI-клиенты"),
            ["Tray.Updates"] = ("Check for Updates", "Проверить обновления"),
            ["Tray.InstallUpdate"] = ("Install Update v{0}", "Установить обновление v{0}"),
            ["Tray.Exit"] = ("Exit", "Выход"),

            ["Status.NoRevit"] = ("No Revit running", "Revit не запущен"),
            ["Status.OneRevit"] = ("1 Revit active", "1 Revit активен"),
            ["Status.ManyRevit"] = ("{0} Revit active", "Активно Revit: {0}"),

            ["Activity.Title"] = ("Activity", "Активность"),
            ["Activity.Subtitle"] = ("Live agent actions across all open Revit windows", "Действия ИИ-агентов во всех открытых окнах Revit"),
            ["Activity.AllWindows"] = ("All windows", "Все окна"),
            ["Activity.AllProjects"] = ("All projects", "Все проекты"),
            ["Activity.FilterAll"] = ("All", "Все"),
            ["Activity.FilterRunning"] = ("Running", "В работе"),
            ["Activity.FilterErrors"] = ("Errors", "Ошибки"),
            ["Activity.Clear"] = ("Clear", "Очистить"),
            ["Activity.ClearAll"] = ("Clear all", "Очистить всё"),
            ["Activity.ClearProject"] = ("Clear project", "Очистить проект"),
            ["Activity.NoRevitHint"] = ("No active Revit sessions detected. You can still configure AI apps and check updates.", "Нет активных сессий Revit. Вы можете подключить AI-клиенты и проверить обновления прямо сейчас."),
            ["Activity.Empty"] = ("No agent activity yet. Actions from Antigravity, Claude Code, OpenCode, or CLI will appear here.", "Пока нет записей. Действия из Antigravity, Claude Code, OpenCode или CLI появятся здесь."),
            ["Activity.SelectInRevit"] = ("Select in Revit ({0})", "Выбрать в Revit ({0})"),
            ["Activity.SelectProjectInactiveTip"] = ("This button becomes active when project '{0}' is open in Revit", "Кнопка станет активна, когда в Revit будет открыт проект «{0}»"),
            ["Activity.StatusDone"] = ("Done", "Готово"),
            ["Activity.StatusRunning"] = ("Running", "Выполняется"),
            ["Activity.StatusError"] = ("Error", "Ошибка"),
            ["Activity.MultiProjects"] = ("{0} projects", "Проектов: {0}"),
            ["Activity.SelectSent"] = ("Selected {0} elements in Revit (PID {1}).", "Выделено элементов в Revit (PID {1}): {0}."),
            ["Activity.SelectFailed"] = ("Could not select elements in Revit: {0}", "Не удалось выделить элементы в Revit: {0}"),

            ["Clients.Title"] = ("AI Apps", "AI-клиенты"),
            ["Clients.Subtitle"] = ("One-click MCP setup for installed AI clients", "Подключение Revit MCP к установленным AI-приложениям в один клик"),
            ["Clients.Refresh"] = ("Refresh", "Обновить"),
            ["Clients.ConnectFound"] = ("Connect detected", "Подключить найденные"),
            ["Clients.Connected"] = ("Connected", "Подключено"),
            ["Clients.NotConnected"] = ("Not connected", "Не подключено"),
            ["Clients.NotInstalled"] = ("Not installed", "Не установлено"),
            ["Clients.NotInstalledGroup"] = ("Not installed ({0})", "Не установлено ({0})"),
            ["Clients.NoneInstalledHint"] = ("No installed AI clients detected on this PC. Expand the list below to configure any client manually.", "Установленные AI-клиенты на этом ПК не найдены. Раскройте список ниже, чтобы подключить любой клиент вручную."),
            ["Clients.ConnectBtn"] = ("Connect", "Подключить"),
            ["Clients.DisconnectBtn"] = ("Disconnect", "Отключить"),
            ["Clients.ConnectedMsg"] = ("Connected {0}. Restart the app to apply.", "Подключено: {0}. Перезапустите приложение."),
            ["Clients.DisconnectedMsg"] = ("Disconnected {0}. Restart the app to apply.", "Отключено: {0}. Перезапустите приложение."),
            ["Clients.ConnectAllDone"] = ("Connected {0} detected app(s). Restart them to apply.", "Подключено приложений: {0}. Перезапустите их."),
            ["Clients.ConnectAllNone"] = ("All detected apps are already connected.", "Все найденные приложения уже подключены."),
            ["Clients.ErrorMsg"] = ("Failed to update {0}: {1}", "Ошибка настройки {0}: {1}"),

            ["Updates.Title"] = ("Updates", "Обновления"),
            ["Updates.Subtitle"] = ("Installed version, automatic checks, and release notes", "Установленная версия, проверка обновлений и список изменений"),
            ["Updates.CurrentVersion"] = ("Installed version: v{0}", "Установленная версия: v{0}"),
            ["Updates.UpToDate"] = ("You are running the latest known build.", "Установлена актуальная версия."),
            ["Updates.Available"] = ("Update available: v{0}", "Доступно обновление: v{0}"),
            ["Updates.CheckBtn"] = ("Check for updates", "Проверить обновления"),
            ["Updates.Checking"] = ("Checking for updates...", "Проверка обновлений..."),
            ["Updates.InstallBtn"] = ("Update to v{0}", "Обновить до v{0}"),
            ["Updates.SkipBtn"] = ("Skip version", "Пропустить версию"),
            ["Updates.SidebarBadge"] = ("Update v{0}", "Доступно v{0}"),
            ["Updates.ToastTitle"] = ("DraftCode Revit MCP v{0} is available", "Доступно обновление DraftCode Revit MCP v{0}"),
            ["Updates.ToastBody"] = ("Open DraftCode Revit MCP from the system tray to view changes and install.", "Откройте DraftCode Revit MCP в трее, чтобы посмотреть изменения и установить."),
            ["Updates.ToastUpdatedTitle"] = ("DraftCode Revit MCP updated to v{0}", "DraftCode Revit MCP обновлён до v{0}"),
            ["Updates.ToastUpdatedBody"] = ("Open DraftCode Revit MCP from the system tray to see what's new.", "Откройте DraftCode Revit MCP в трее, чтобы посмотреть, что нового."),
            ["Updates.ReadyWaitingRevit"] = ("Update v{0} is downloaded and will install automatically once Revit closes.", "Обновление v{0} скачано и установится автоматически после закрытия Revit."),
            ["Updates.Downloading"] = ("Downloading v{0}... {1}%", "Загрузка v{0}... {1}%"),
            ["Updates.Verifying"] = ("Verifying SHA-256...", "Проверка SHA-256..."),
            ["Updates.WaitingRevit"] = ("Close Revit ({0} running) to start installer...", "Закройте Revit (открыто: {0}) для установки..."),
            ["Updates.Installing"] = ("Launching installer...", "Запуск установщика..."),
            ["Updates.CheckFailed"] = ("Update check failed: {0}", "Не удалось проверить обновления: {0}"),
            ["Updates.OpenReleases"] = ("Open GitHub Releases", "Открыть релизы на GitHub"),
            ["Updates.ChangelogHeader"] = ("What's New & Changelog", "Что нового и история изменений"),
            ["Updates.ShowAllHistory"] = ("Show full changelog ({0})", "Показать всю историю ({0})"),
            ["Updates.HideOlderHistory"] = ("Show recent only", "Скрыть старые версии"),
            ["Settings.AutoCheckUpdates"] = ("Check for updates automatically (Windows schedule)", "Проверять обновления автоматически (расписание Windows)"),
            ["Settings.AutoInstallUpdates"] = ("Install updates automatically when Revit is closed", "Устанавливать обновления автоматически (когда Revit закрыт)"),

            ["Settings.Title"] = ("Settings", "Настройки"),
            ["Settings.Subtitle"] = ("Language, MCP tool profile, tray behavior, and cache", "Язык интерфейса, профиль инструментов MCP, трей и кэш"),
            ["Settings.Language"] = ("Language", "Язык интерфейса"),
            ["Settings.Profile"] = ("MCP Tool Profile", "Профиль инструментов MCP"),
            ["Settings.ProfileCodeDesc"] = ("Code Mode — compact toolset + SQLite + execute_csharp (saves tokens)", "Code Mode — компактный набор + SQLite + execute_csharp (экономит токены)"),
            ["Settings.ProfileFullDesc"] = ("Full Mode — exposes all 35 tools directly to the AI client", "Full Mode — все 35 инструментов доступны напрямую"),
            ["Settings.MinimizeToTray"] = ("Minimize to system tray when closing window", "Сворачивать в системный трей при закрытии окна"),
            ["Settings.StartWithWindows"] = ("Start in system tray when Windows starts", "Запускать в трее при старте Windows"),
            ["Settings.CacheTitle"] = ("Cache (model.db, scripts, outputs, exports, updates)", "Кэш (model.db, скрипты, экспорты, обновления)"),
            ["Settings.CacheClear"] = ("Clear cache", "Очистить кэш"),
            ["Settings.CacheCleared"] = ("Temporary cache cleared.", "Временный кэш очищен."),
            ["Settings.Saved"] = ("Settings saved.", "Настройки сохранены.")
        };

        public static string Get(string key, string lang)
        {
            if (Map.TryGetValue(key, out var pair))
            {
                return string.Equals(lang, "ru", StringComparison.OrdinalIgnoreCase) ? pair.Ru : pair.En;
            }
            return key;
        }

        public static string Format(string key, string lang, params object[] args)
        {
            return string.Format(Get(key, lang), args);
        }
    }
}
