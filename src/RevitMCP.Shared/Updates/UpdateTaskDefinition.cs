using System;
using System.Globalization;
using System.Xml.Linq;

namespace RevitMCP.Shared.Updates
{
    /// <summary>
    /// Builds the Task Scheduler definition used for unattended update checks. The task runs as the
    /// current user (no elevation), starts at logon and once a day, and launches
    /// <c>RevitMCP.Updater.exe --background</c>.
    /// </summary>
    public static class UpdateTaskDefinition
    {
        private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        public static string TaskName(string mcpName)
        {
            string name = string.IsNullOrWhiteSpace(mcpName) ? "RevitMCP" : mcpName.Trim();
            return $"{name} Update Check";
        }

        public static string BuildXml(string updaterExePath, string taskName, string mcpTitle, string? userId = null)
        {
            if (string.IsNullOrWhiteSpace(updaterExePath))
                throw new ArgumentException("Updater path must not be empty.", nameof(updaterExePath));
            if (string.IsNullOrWhiteSpace(taskName))
                throw new ArgumentException("Task name must not be empty.", nameof(taskName));

            string title = string.IsNullOrWhiteSpace(mcpTitle) ? "Revit MCP" : mcpTitle.Trim();
            string startBoundary = NextTenAm().ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            // netstandard2.0/net48 BCL lacks nullable annotations, so trim up front
            // instead of relying on IsNullOrWhiteSpace flow analysis.
            string? trimmedUserId = userId?.Trim();

            var document = new XDocument(
                new XDeclaration("1.0", "UTF-16", null),
                new XElement(Ns + "Task", new XAttribute("version", "1.2"),
                    new XElement(Ns + "RegistrationInfo",
                        new XElement(Ns + "Description", $"{title} update check"),
                        new XElement(Ns + "URI", @"\" + taskName)),
                    new XElement(Ns + "Triggers",
                        new XElement(Ns + "LogonTrigger",
                            new XElement(Ns + "Enabled", "true"),
                            // A logon trigger without UserId applies to ANY user and needs
                            // admin rights to register; scope it to the installing user.
                            string.IsNullOrEmpty(trimmedUserId)
                                ? null
                                : new XElement(Ns + "UserId", trimmedUserId),
                            new XElement(Ns + "Delay", "PT2M")),
                        new XElement(Ns + "CalendarTrigger",
                            new XElement(Ns + "StartBoundary", startBoundary),
                            new XElement(Ns + "Enabled", "true"),
                            new XElement(Ns + "RandomDelay", "PT2H"),
                            new XElement(Ns + "ScheduleByDay",
                                new XElement(Ns + "DaysInterval", "1")))),
                    new XElement(Ns + "Principals",
                        new XElement(Ns + "Principal", new XAttribute("id", "Author"),
                            new XElement(Ns + "LogonType", "InteractiveToken"),
                            new XElement(Ns + "RunLevel", "LeastPrivilege"))),
                    new XElement(Ns + "Settings",
                        new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew"),
                        new XElement(Ns + "DisallowStartIfOnBatteries", "false"),
                        new XElement(Ns + "StopIfGoingOnBatteries", "false"),
                        new XElement(Ns + "AllowHardTerminate", "true"),
                        new XElement(Ns + "StartWhenAvailable", "true"),
                        new XElement(Ns + "RunOnlyIfNetworkAvailable", "false"),
                        new XElement(Ns + "IdleSettings",
                            new XElement(Ns + "StopOnIdleEnd", "false"),
                            new XElement(Ns + "RestartOnIdle", "false")),
                        new XElement(Ns + "AllowStartOnDemand", "true"),
                        new XElement(Ns + "Enabled", "true"),
                        new XElement(Ns + "Hidden", "true"),
                        new XElement(Ns + "RunOnlyIfIdle", "false"),
                        new XElement(Ns + "WakeToRun", "false"),
                        new XElement(Ns + "ExecutionTimeLimit", "PT1H"),
                        new XElement(Ns + "Priority", "7")),
                    new XElement(Ns + "Actions", new XAttribute("Context", "Author"),
                        new XElement(Ns + "Exec",
                            new XElement(Ns + "Command", updaterExePath),
                            new XElement(Ns + "Arguments", "--background"),
                            new XElement(Ns + "WorkingDirectory", System.IO.Path.GetDirectoryName(updaterExePath) ?? string.Empty)))));

            return document.ToString();
        }

        private static DateTime NextTenAm()
        {
            DateTime start = DateTime.Today.AddHours(10);
            return start <= DateTime.Now ? start.AddDays(1) : start;
        }
    }
}
