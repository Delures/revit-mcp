using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Localization;
using RevitMCP.Shared.Updates;

namespace RevitMCP.Updater
{
    public sealed class DownloadProgress
    {
        public long BytesReceived { get; set; }
        public long TotalBytes { get; set; }
        public bool IsVerifying { get; set; }
    }

    public sealed class UpdaterRuntimeContext
    {
        public string RootDirectory { get; set; } = string.Empty;
        public string StateFilePath { get; set; } = string.Empty;
        public string UpdatesDirectory { get; set; } = string.Empty;
        public string ConfigFilePath { get; set; } = string.Empty;
        public UpdateConfig Config { get; set; } = new UpdateConfig();
    }

    public static class UpdateService
    {
        static UpdateService()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch
            {
                // Ignore if already configured or unsupported
            }
        }

        public static UpdaterRuntimeContext ResolveContext()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string configPath = Path.Combine(baseDir, "update-config.json");
            UpdateConfig? config = UpdateStateStore.LoadConfig(configPath);

            string? rootDir = null;
            if (config != null && !string.IsNullOrWhiteSpace(config.McpName))
            {
                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                rootDir = Path.Combine(localApp, config.McpName.Trim());
            }
            else
            {
                // Fallback: <Root>\bin\updater\ -> go up two directories
                try
                {
                    var updaterDir = new DirectoryInfo(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (updaterDir.Parent != null &&
                        updaterDir.Parent.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) &&
                        updaterDir.Parent.Parent != null)
                    {
                        rootDir = updaterDir.Parent.Parent.FullName;
                    }
                }
                catch
                {
                    // Ignore path inspection failure
                }

                if (string.IsNullOrWhiteSpace(rootDir))
                {
                    string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    rootDir = Path.Combine(localApp, "RevitMCP");
                }
            }

            string resolvedRoot = rootDir!;
            if (config == null)
            {
                config = new UpdateConfig
                {
                    Version = GetAssemblyVersion(),
                    McpName = Path.GetFileName(resolvedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                    McpTitle = "Revit MCP"
                };
            }
            else if (string.IsNullOrWhiteSpace(config.Version))
            {
                config.Version = GetAssemblyVersion();
            }

            return new UpdaterRuntimeContext
            {
                RootDirectory = resolvedRoot,
                StateFilePath = UpdateStateStore.GetStateFilePath(resolvedRoot),
                UpdatesDirectory = UpdateStateStore.GetUpdatesDirectory(resolvedRoot),
                ConfigFilePath = configPath,
                Config = config
            };
        }

        public static string GetAssemblyVersion()
        {
            var asm = typeof(UpdateService).Assembly;
            var infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (infoAttr != null && !string.IsNullOrWhiteSpace(infoAttr.InformationalVersion))
            {
                string v = infoAttr.InformationalVersion;
                int plus = v.IndexOf('+');
                return plus > 0 ? v.Substring(0, plus) : v;
            }
            return asm.GetName().Version?.ToString(3) ?? "1.0.0";
        }

        public static async Task<UpdateManifest> FetchManifestAsync(
            string manifestUrl,
            string currentVersion,
            string mcpName,
            string language,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(manifestUrl))
                throw new InvalidOperationException(UiLocalization.Get("Loc.Updater.ErrorNoManifestUrl", language));

            using (var handler = new HttpClientHandler { AllowAutoRedirect = true })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd($"{SanitizeUserAgentToken(mcpName)}-Updater/{SanitizeUserAgentToken(currentVersion)}");
                client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };

                using (var response = await client.GetAsync(manifestUrl, ct).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var manifest = JsonSerializer.Deserialize<UpdateManifest>(json, UpdateStateStore.JsonOptions);
                    if (manifest == null || string.IsNullOrWhiteSpace(manifest.LatestVersion))
                        throw new InvalidDataException(UiLocalization.Get("Loc.Updater.ErrorInvalidManifest", language));
                    return manifest;
                }
            }
        }

        public static async Task<string> DownloadInstallerAsync(
            AvailableUpdateInfo update,
            string updatesDir,
            string currentVersion,
            string mcpName,
            string language,
            IProgress<DownloadProgress>? progress,
            CancellationToken ct)
        {
            if (update == null) throw new ArgumentNullException(nameof(update));
            if (string.IsNullOrWhiteSpace(update.InstallerUrl))
                throw new InvalidOperationException(UiLocalization.Get("Loc.Updater.ErrorMissingInstallerUrl", language));

            if (!Directory.Exists(updatesDir))
            {
                Directory.CreateDirectory(updatesDir);
            }

            string fileName = string.IsNullOrWhiteSpace(update.InstallerFile)
                ? $"RevitMCP-Setup-{update.Version}.exe"
                : Path.GetFileName(update.InstallerFile);

            string finalPath = Path.Combine(updatesDir, fileName);
            string partPath = finalPath + ".part";

            if (File.Exists(finalPath) && !string.IsNullOrWhiteSpace(update.Sha256))
            {
                try
                {
                    if (UpdateStateStore.VerifyFileSha256(finalPath, update.Sha256))
                    {
                        return finalPath;
                    }
                }
                catch
                {
                    // Re-download
                }
            }

            if (File.Exists(partPath))
            {
                try { File.Delete(partPath); } catch { /* ignore */ }
            }

            using (var handler = new HttpClientHandler { AllowAutoRedirect = true })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd($"{SanitizeUserAgentToken(mcpName)}-Updater/{SanitizeUserAgentToken(currentVersion)}");

                using (var response = await client.GetAsync(update.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();

                    long totalBytes = response.Content.Headers.ContentLength ?? update.SizeBytes;
                    using (var httpStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                    {
                        byte[] buffer = new byte[65536];
                        long totalRead = 0;
                        int bytesRead;

                        while ((bytesRead = await httpStream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                        {
                            await fileStream.WriteAsync(buffer, 0, bytesRead, ct).ConfigureAwait(false);
                            totalRead += bytesRead;

                            progress?.Report(new DownloadProgress
                            {
                                BytesReceived = totalRead,
                                TotalBytes = totalBytes,
                                IsVerifying = false
                            });
                        }
                    }
                }
            }

            progress?.Report(new DownloadProgress
            {
                BytesReceived = update.SizeBytes,
                TotalBytes = update.SizeBytes,
                IsVerifying = true
            });

            if (!UpdateStateStore.VerifyFileSha256(partPath, update.Sha256))
            {
                try { File.Delete(partPath); } catch { /* ignore */ }
                throw new InvalidOperationException(UiLocalization.Get("Loc.Updater.ErrorSha256Mismatch", language));
            }

            if (File.Exists(finalPath))
            {
                File.Delete(finalPath);
            }
            File.Move(partPath, finalPath);

            return finalPath;
        }

        public static int CountRunningRevitProcesses()
        {
            try
            {
                return Process.GetProcessesByName("Revit").Length;
            }
            catch
            {
                return 0;
            }
        }

        public static int[] GetRunningRevitProcessIds()
        {
            try
            {
                Process[] processes = Process.GetProcessesByName("Revit");
                var ids = new int[processes.Length];
                for (int i = 0; i < processes.Length; i++)
                {
                    ids[i] = processes[i].Id;
                    processes[i].Dispose();
                }
                Array.Sort(ids);
                return ids;
            }
            catch
            {
                return Array.Empty<int>();
            }
        }

        public static void CleanupUpdatesDirectory(string updatesDir)
        {
            try
            {
                if (!Directory.Exists(updatesDir))
                    return;

                foreach (string file in Directory.GetFiles(updatesDir))
                {
                    try { File.Delete(file); } catch { /* ignore */ }
                }
            }
            catch
            {
                // Ignore cleanup failures
            }
        }

        public static void LaunchSilentInstaller(string installerPath, string rootDirectory, bool verySilent)
        {
            try
            {
                string logsDir = Path.Combine(rootDirectory, "logs");
                Directory.CreateDirectory(logsDir);

                string mode = verySilent ? "/VERYSILENT" : "/SILENT";
                string arguments =
                    $"{mode} /SUPPRESSMSGBOXES /NORESTART /LOG=\"{Path.Combine(logsDir, "installer.log")}\"";

                var psi = new ProcessStartInfo
                {
                    FileName = installerPath,
                    Arguments = arguments,
                    UseShellExecute = true
                };
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                UpdateLog.Write(rootDirectory, $"Could not launch installer: {ex.Message}");
                throw;
            }
        }

        public static void DeletePartialDownload(string updatesDir, string installerFile, string targetVersion)
        {
            try
            {
                string fileName = string.IsNullOrWhiteSpace(installerFile)
                    ? $"RevitMCP-Setup-{targetVersion}.exe"
                    : Path.GetFileName(installerFile);
                string partPath = Path.Combine(updatesDir, fileName) + ".part";
                if (File.Exists(partPath))
                    File.Delete(partPath);
            }
            catch
            {
                // Ignore cancellation cleanup failures.
            }
        }

        private static string SanitizeUserAgentToken(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "1.0.0";
            var chars = raw!.Trim().ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                if (!char.IsLetterOrDigit(c) && c != '.' && c != '-' && c != '_')
                {
                    chars[i] = '_';
                }
            }
            return new string(chars);
        }
    }
}
