using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Mcp;
using RevitMCP.Shared;
using RevitMCP.Shared.Updates;

namespace RevitMCP.Cli.Updates
{
    /// <summary>
    ///     Standalone self-update path: checks the release manifest, downloads and verifies the installer and starts
    ///     it without Revit running. The installed updater window (<c>RevitMCP.Updater.exe --manual</c>) remains the
    ///     interactive alternative; this command works headless and is safe to script.
    /// </summary>
    public static class UpdateCommand
    {
        public const string DefaultManifestUrl =
            "https://github.com/DraftCodeLab/revit-mcp/releases/latest/download/update-manifest.json";

        internal static async Task<int> RunAsync(bool install, bool waitForRevit, CancellationToken ct)
        {
            string root = McpStorageContext.RootDirectory;
            UpdateConfig? config = UpdateStateStore.LoadConfig(UpdateStateStore.GetUpdaterConfigPath(root));

            string manifestUrl = !string.IsNullOrWhiteSpace(config?.ManifestUrl)
                ? config!.ManifestUrl
                : DefaultManifestUrl;
            string title = string.IsNullOrWhiteSpace(config?.McpTitle) ? "Revit MCP" : config!.McpTitle;
            string currentVersion = VersionInfo.Current;

            Console.WriteLine($"{title} {currentVersion}");

            PendingInstallRecord? pending = UpdateStateStore.LoadPendingInstall(root);
            if (pending != null)
            {
                InstalledVersions installed = InstalledVersionProbe.Read(root);
                if (installed.IsComplete(pending.ToVersion))
                {
                    UpdateStateStore.ClearPendingInstall(root);
                    Console.WriteLine($"Interrupted update finished: v{pending.ToVersion} is installed.");
                    pending = null;
                }
            }

            if (pending != null)
            {
                bool cacheValid = File.Exists(pending.InstallerPath) &&
                                  UpdateStateStore.VerifyFileSha256(pending.InstallerPath, pending.Sha256);

                Console.WriteLine($"Interrupted update: v{pending.FromVersion} -> v{pending.ToVersion}");
                if (!install)
                {
                    Console.WriteLine(cacheValid
                        ? "Run with --install to finish it from the cached installer."
                        : "The cached installer is missing. Run with --install to download it again.");
                    return 2;
                }

                if (cacheValid)
                {
                    Console.WriteLine($"Using the cached installer: {pending.InstallerPath}");
                    return await ApplyInstallerAsync(pending.InstallerPath, root, waitForRevit, ct)
                        .ConfigureAwait(false);
                }
                Console.WriteLine("The cached installer is missing or damaged; checking the manifest again.");
            }

            UpdateManifest manifest;
            try
            {
                Console.WriteLine($"Checking {manifestUrl}");
                manifest = await FetchManifestAsync(manifestUrl, title, currentVersion, ct);
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Update check cancelled.");
                return 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Could not read the update manifest: {ex.Message}");
                return 1;
            }

            AvailableUpdateInfo? available = ReleaseNotesSelector.EvaluateManifest(
                manifest, currentVersion, skippedVersion: null, DateTime.UtcNow);

            if (available == null)
            {
                Console.WriteLine($"Up to date: {manifest.LatestVersion} is the latest release.");
                return 0;
            }

            string size = available.SizeBytes > 0 ? $" ({FormatSize(available.SizeBytes)})" : string.Empty;
            Console.WriteLine($"Update available: {currentVersion} -> {available.Version}{size}");

            foreach (ReleaseEntry release in available.Releases)
            {
                string date = string.IsNullOrWhiteSpace(release.Date) ? string.Empty : $" ({release.Date})";
                Console.WriteLine($"  - {release.Version}{date}");
            }

            if (!install)
            {
                Console.WriteLine();
                Console.WriteLine("Run with --install to download and apply it:");
                Console.WriteLine("  RevitMCP.Cli.exe --update --install");
                return 2;
            }

            string installerPath;
            try
            {
                installerPath = await DownloadInstallerAsync(available, root, title, currentVersion, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Download cancelled.");
                return 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Download failed: {ex.Message}");
                return 1;
            }

            var marker = new PendingInstallRecord
            {
                FromVersion = currentVersion,
                ToVersion = available.Version,
                InstallerPath = installerPath,
                Sha256 = available.Sha256,
                StartedAtUtc = DateTime.UtcNow,
                Attempts = 1
            };

            return await ApplyInstallerAsync(installerPath, root, waitForRevit, ct, marker).ConfigureAwait(false);
        }

        private static async Task<int> ApplyInstallerAsync(
            string installerPath,
            string root,
            bool waitForRevit,
            CancellationToken ct,
            PendingInstallRecord? marker = null)
        {
            int[] revitPids = FindRevitProcesses();
            if (revitPids.Length > 0)
            {
                if (!waitForRevit)
                {
                    Console.Error.WriteLine(
                        $"Revit is running (PID {string.Join(", ", revitPids)}). Save your work and close Revit, " +
                        "then retry. Add --wait to wait for it to close automatically.");
                    return 3;
                }

                Console.WriteLine($"Waiting for Revit to close (PID {string.Join(", ", revitPids)})...");
                while ((revitPids = FindRevitProcesses()).Length > 0)
                {
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                }
            }

            if (marker != null)
            {
                UpdateStateStore.SavePendingInstall(root, marker);
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = installerPath,
                    Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Could not start the installer: {ex.Message}");
                Console.Error.WriteLine($"The verified installer is at {installerPath}");
                return 1;
            }

            Console.WriteLine($"Installer started: {installerPath}");
            Console.WriteLine("Restart your MCP client afterwards so it loads the new server and tool list.");
            return 0;
        }

        private static async Task<UpdateManifest> FetchManifestAsync(
            string manifestUrl, string title, string currentVersion, CancellationToken ct)
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = true };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"{SanitizeToken(title)}-Updater/{SanitizeToken(currentVersion)}");
            client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };

            using HttpResponseMessage response = await client.GetAsync(manifestUrl, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            UpdateManifest? manifest = JsonSerializer.Deserialize<UpdateManifest>(json, UpdateStateStore.JsonOptions);
            if (manifest == null || string.IsNullOrWhiteSpace(manifest.LatestVersion))
            {
                throw new InvalidDataException("The update manifest is empty or malformed.");
            }

            return manifest;
        }

        private static async Task<string> DownloadInstallerAsync(
            AvailableUpdateInfo update, string root, string title, string currentVersion, CancellationToken ct)
        {
            string updatesDir = UpdateStateStore.GetUpdatesDirectory(root);
            Directory.CreateDirectory(updatesDir);

            string fileName = string.IsNullOrWhiteSpace(update.InstallerFile)
                ? $"RevitMCP-Setup-{update.Version}.exe"
                : Path.GetFileName(update.InstallerFile);
            string finalPath = Path.Combine(updatesDir, fileName);
            string partPath = finalPath + ".part";

            if (File.Exists(finalPath) && UpdateStateStore.VerifyFileSha256(finalPath, update.Sha256))
            {
                Console.WriteLine($"Using the cached installer: {finalPath}");
                return finalPath;
            }

            if (File.Exists(partPath))
            {
                try { File.Delete(partPath); } catch { /* ignore */ }
            }

            Console.WriteLine($"Downloading {fileName}...");

            using (var handler = new HttpClientHandler { AllowAutoRedirect = true })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd(
                    $"{SanitizeToken(title)}-Updater/{SanitizeToken(currentVersion)}");

                using HttpResponseMessage response = await client
                    .GetAsync(update.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                long totalBytes = response.Content.Headers.ContentLength ?? update.SizeBytes;
                long reportStep = Math.Max(totalBytes / 10, 1);
                long nextReport = reportStep;

                await using Stream httpStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                await using var fileStream = new FileStream(
                    partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

                byte[] buffer = new byte[65536];
                long totalRead = 0;
                int bytesRead;
                while ((bytesRead = await httpStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                    totalRead += bytesRead;

                    if (totalRead >= nextReport)
                    {
                        PrintProgress(totalRead, totalBytes);
                        nextReport += reportStep;
                    }
                }
            }

            Console.WriteLine();
            Console.WriteLine("Verifying SHA-256...");
            if (!UpdateStateStore.VerifyFileSha256(partPath, update.Sha256))
            {
                try { File.Delete(partPath); } catch { /* ignore */ }
                throw new InvalidDataException("SHA-256 mismatch: the downloaded installer was discarded.");
            }

            if (File.Exists(finalPath))
            {
                File.Delete(finalPath);
            }
            File.Move(partPath, finalPath);

            return finalPath;
        }

        private static void PrintProgress(long received, long total)
        {
            if (total <= 0)
            {
                Console.Write($"\r{FormatSize(received)}");
                return;
            }

            double percent = Math.Min(100.0, received * 100.0 / total);
            Console.Write($"\r{percent.ToString("0", CultureInfo.InvariantCulture)}%  {FormatSize(received)} / {FormatSize(total)}");
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024)
            {
                return $"{bytes} B";
            }

            double kb = bytes / 1024.0;
            if (kb < 1024)
            {
                return $"{kb.ToString("0.0", CultureInfo.InvariantCulture)} KB";
            }

            double mb = kb / 1024.0;
            return mb < 1024
                ? $"{mb.ToString("0.0", CultureInfo.InvariantCulture)} MB"
                : $"{(mb / 1024.0).ToString("0.00", CultureInfo.InvariantCulture)} GB";
        }

        internal static int[] FindRevitProcesses()
        {
            try
            {
                return Process.GetProcessesByName("Revit")
                    .Select(p =>
                    {
                        int id = p.Id;
                        p.Dispose();
                        return id;
                    })
                    .OrderBy(id => id)
                    .ToArray();
            }
            catch
            {
                return Array.Empty<int>();
            }
        }

        private static string SanitizeToken(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "1.0.0";

            char[] chars = raw!.Trim().ToCharArray();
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
