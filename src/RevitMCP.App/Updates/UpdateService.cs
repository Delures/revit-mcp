using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared;
using RevitMCP.Shared.Updates;

namespace RevitMCP.App.Updates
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
        public const string DefaultManifestUrl = "https://github.com/DraftCodeLab/revit-mcp/releases/latest/download/update-manifest.json";

        public static UpdaterRuntimeContext ResolveContext()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string configPath = Path.Combine(baseDir, "update-config.json");
            UpdateConfig? config = UpdateStateStore.LoadConfig(configPath);

            string rootDir = McpStorageContext.RootDirectory;
            if (config != null && !string.IsNullOrWhiteSpace(config.McpName))
            {
                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                rootDir = Path.Combine(localApp, config.McpName.Trim());
            }

            if (config == null)
            {
                config = new UpdateConfig
                {
                    Version = GetAssemblyVersion(),
                    McpName = McpStorageContext.McpName,
                    McpTitle = "Revit MCP",
                    ManifestUrl = DefaultManifestUrl
                };
            }
            else
            {
                if (string.IsNullOrWhiteSpace(config.Version))
                    config.Version = GetAssemblyVersion();
                if (string.IsNullOrWhiteSpace(config.ManifestUrl))
                    config.ManifestUrl = DefaultManifestUrl;
            }

            return new UpdaterRuntimeContext
            {
                RootDirectory = rootDir,
                StateFilePath = UpdateStateStore.GetStateFilePath(rootDir),
                UpdatesDirectory = UpdateStateStore.GetUpdatesDirectory(rootDir),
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
            return asm.GetName().Version?.ToString(3) ?? "3.0.2";
        }

        public static async Task<UpdateManifest> FetchManifestAsync(
            string manifestUrl,
            string currentVersion,
            string mcpName,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(manifestUrl))
                throw new InvalidOperationException("Update manifestUrl is not configured.");

            using var handler = new HttpClientHandler { AllowAutoRedirect = true };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"{SanitizeToken(mcpName)}-App/{SanitizeToken(currentVersion)}");
            client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };

            using var response = await client.GetAsync(manifestUrl, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<UpdateManifest>(json, UpdateStateStore.JsonOptions);
            if (manifest == null || string.IsNullOrWhiteSpace(manifest.LatestVersion))
                throw new InvalidDataException("Received an invalid update manifest.");
            return manifest;
        }

        public static async Task<string> DownloadInstallerAsync(
            AvailableUpdateInfo update,
            string updatesDir,
            string currentVersion,
            string mcpName,
            IProgress<DownloadProgress>? progress,
            CancellationToken ct)
        {
            if (update == null) throw new ArgumentNullException(nameof(update));
            if (string.IsNullOrWhiteSpace(update.InstallerUrl))
                throw new InvalidOperationException("Update manifest does not contain an installer URL.");

            Directory.CreateDirectory(updatesDir);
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
                        return finalPath;
                }
                catch { }
            }

            if (File.Exists(partPath))
            {
                try { File.Delete(partPath); } catch { }
            }

            using (var handler = new HttpClientHandler { AllowAutoRedirect = true })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd($"{SanitizeToken(mcpName)}-App/{SanitizeToken(currentVersion)}");
                using var response = await client.GetAsync(update.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                long totalBytes = response.Content.Headers.ContentLength ?? update.SizeBytes;
                using var httpStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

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

            progress?.Report(new DownloadProgress { BytesReceived = update.SizeBytes, TotalBytes = update.SizeBytes, IsVerifying = true });

            if (!string.IsNullOrWhiteSpace(update.Sha256) && !UpdateStateStore.VerifyFileSha256(partPath, update.Sha256))
            {
                try { File.Delete(partPath); } catch { }
                throw new InvalidOperationException("SHA-256 verification failed. The downloaded installer was deleted.");
            }

            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(partPath, finalPath);
            return finalPath;
        }

        public static int CountRunningRevitProcesses()
        {
            try { return Process.GetProcessesByName("Revit").Length; }
            catch { return 0; }
        }

        public static void LaunchSilentInstaller(string installerPath, string rootDirectory, bool verySilent)
        {
            string logsDir = McpStorageContext.GetLogsDirectory(rootDirectory);
            Directory.CreateDirectory(logsDir);

            string mode = verySilent ? "/VERYSILENT" : "/SILENT";
            string arguments = $"{mode} /SUPPRESSMSGBOXES /NORESTART /LOG=\"{Path.Combine(logsDir, "installer.log")}\"";

            Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = arguments,
                UseShellExecute = true
            });
        }

        private static string SanitizeToken(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "1.0.0";
            char[] chars = raw!.Trim().ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                if (!char.IsLetterOrDigit(c) && c != '.' && c != '-' && c != '_')
                    chars[i] = '_';
            }
            return new string(chars);
        }
    }
}
