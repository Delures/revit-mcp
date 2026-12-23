using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace RevitMCP.App.Updates
{
    /// <summary>
    /// Shows native Windows toast notifications without requiring WinForms or extra native packages.
    /// Respects Windows Focus Assist / Do Not Disturb and never steals focus from Revit.
    /// </summary>
    public static class UpdateNotifier
    {
        public static void ShowToast(string title, string message)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                string safeTitle = SecurityElement.Escape(title) ?? string.Empty;
                string safeMessage = SecurityElement.Escape(message) ?? string.Empty;

                string psScript =
                    "[Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] | Out-Null;" +
                    "[Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime] | Out-Null;" +
                    "$xml = New-Object Windows.Data.Xml.Dom.XmlDocument;" +
                    $"$xml.LoadXml('<toast><visual><binding template=\"ToastGeneric\"><text>{EscapeSingleQuotes(safeTitle)}</text><text>{EscapeSingleQuotes(safeMessage)}</text></binding></visual></toast>');" +
                    "$toast = New-Object Windows.UI.Notifications.ToastNotification $xml;" +
                    "[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('Revit MCP').Show($toast);";

                string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(psScript));
                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
            catch
            {
                // Notifications are best-effort and must never fail update checks.
            }
        }

        private static string EscapeSingleQuotes(string s) => s.Replace("'", "''");
    }
}
