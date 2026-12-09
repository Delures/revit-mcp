using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using RevitMCP.Shared.Updates;

namespace RevitMCP.Updater
{
    /// <summary>
    /// Registers and removes the per-user Task Scheduler job that runs the background update check.
    /// Registration failures are logged but never fail the installer.
    /// </summary>
    public static class UpdateTaskRegistrar
    {
        public static bool Register(UpdaterRuntimeContext ctx)
        {
            string taskName = UpdateTaskDefinition.TaskName(ctx.Config.McpName);
            string tempPath = Path.Combine(
                Path.GetTempPath(),
                $"revitmcp-task-{Guid.NewGuid():N}.xml");

            try
            {
                string updaterExe = UpdateStateStore.GetUpdaterExePath(ctx.RootDirectory);
                if (!File.Exists(updaterExe))
                {
                    UpdateLog.Write(ctx.RootDirectory, $"Task registration skipped: {updaterExe} not found.");
                    return false;
                }

                string xml = UpdateTaskDefinition.BuildXml(
                    updaterExe,
                    taskName,
                    ctx.Config.McpTitle,
                    CurrentUserSid());

                // schtasks.exe expects Unicode XML.
                File.WriteAllText(tempPath, xml, new UnicodeEncoding(false, true));

                bool created = RunSchtasks(
                    $"/Create /TN \"{taskName}\" /XML \"{tempPath}\" /F",
                    ctx.RootDirectory);

                UpdateLog.Write(
                    ctx.RootDirectory,
                    created
                        ? $"Task '{taskName}' registered."
                        : $"Task '{taskName}' registration failed.");

                return created;
            }
            catch (Exception ex)
            {
                UpdateLog.Write(ctx.RootDirectory, $"Task registration error: {ex.Message}");
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Ignore temp cleanup failure.
                }
            }
        }

        public static bool Unregister(UpdaterRuntimeContext ctx)
        {
            string taskName = UpdateTaskDefinition.TaskName(ctx.Config.McpName);
            try
            {
                bool removed = RunSchtasks(
                    $"/Delete /TN \"{taskName}\" /F",
                    ctx.RootDirectory);

                UpdateLog.Write(
                    ctx.RootDirectory,
                    removed
                        ? $"Task '{taskName}' removed."
                        : $"Task '{taskName}' was not present or could not be removed.");

                return removed;
            }
            catch (Exception ex)
            {
                UpdateLog.Write(ctx.RootDirectory, $"Task removal error: {ex.Message}");
                return false;
            }
        }

        private static string? CurrentUserSid()
        {
            try
            {
                return System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            }
            catch
            {
                // Without a SID the task still registers for admins; never fail the install.
                return null;
            }
        }

        private static bool RunSchtasks(string arguments, string rootDirectory)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (var process = Process.Start(psi))
                {
                    if (process == null)
                        return false;

                    string stdout = process.StandardOutput.ReadToEnd();
                    string stderr = process.StandardError.ReadToEnd();
                    process.WaitForExit(30000);

                    if (process.ExitCode != 0)
                    {
                        UpdateLog.Write(
                            rootDirectory,
                            $"schtasks {arguments} exited with {process.ExitCode}: {stdout} {stderr}".Trim());
                    }

                    return process.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                UpdateLog.Write(rootDirectory, $"schtasks failed: {ex.Message}");
                return false;
            }
        }
    }
}
