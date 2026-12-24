using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RevitMCP.Shared.Updates
{
    /// <summary>
    /// Path resolution, atomic state persistence, and SHA-256 verification helpers.
    /// </summary>
    public static class UpdateStateStore
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public static string GetStateFilePath(string rootDirectory) =>
            Path.Combine(McpStorageContext.GetDataDirectory(rootDirectory), "update-state.json");

        public static string GetUpdatesDirectory(string rootDirectory) =>
            McpStorageContext.GetUpdatesDirectory(rootDirectory);

        public static string GetPendingInstallPath(string rootDirectory) =>
            Path.Combine(McpStorageContext.GetDataDirectory(rootDirectory), "pending-install.json");

        public static string GetAppExePath(string rootDirectory) =>
            Path.Combine(rootDirectory, "bin", "app", "RevitMCP.App.exe");

        public static string GetAppConfigPath(string rootDirectory) =>
            Path.Combine(rootDirectory, "bin", "app", "update-config.json");

        public static string GetUpdaterExePath(string rootDirectory)
        {
            string appExe = GetAppExePath(rootDirectory);
            if (File.Exists(appExe))
                return appExe;
            return Path.Combine(rootDirectory, "bin", "updater", "RevitMCP.Updater.exe");
        }

        public static string GetUpdaterConfigPath(string rootDirectory)
        {
            string appCfg = GetAppConfigPath(rootDirectory);
            if (File.Exists(appCfg))
                return appCfg;
            return Path.Combine(rootDirectory, "bin", "updater", "update-config.json");
        }

        public static UpdateState LoadState(string stateFilePath)
        {
            try
            {
                if (!File.Exists(stateFilePath))
                    return new UpdateState();

                string json = File.ReadAllText(stateFilePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                    return new UpdateState();

                return JsonSerializer.Deserialize<UpdateState>(json, JsonOptions) ?? new UpdateState();
            }
            catch
            {
                return new UpdateState();
            }
        }

        public static void SaveState(string stateFilePath, UpdateState state)
        {
            if (string.IsNullOrWhiteSpace(stateFilePath))
                throw new ArgumentException("State file path must not be empty.", nameof(stateFilePath));
            if (state == null)
                throw new ArgumentNullException(nameof(state));

            string? dir = Path.GetDirectoryName(stateFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir!);
            }

            string json = JsonSerializer.Serialize(state, JsonOptions);
            WriteJsonAtomic(stateFilePath, json);
        }

        public static PendingInstallRecord? LoadPendingInstall(string rootDirectory)
        {
            try
            {
                string path = GetPendingInstallPath(rootDirectory);
                if (!File.Exists(path))
                    return null;

                string json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                    return null;

                return JsonSerializer.Deserialize<PendingInstallRecord>(json, JsonOptions);
            }
            catch
            {
                return null;
            }
        }

        public static void SavePendingInstall(string rootDirectory, PendingInstallRecord record)
        {
            if (record == null)
                throw new ArgumentNullException(nameof(record));

            string path = GetPendingInstallPath(rootDirectory);
            WriteJsonAtomic(path, JsonSerializer.Serialize(record, JsonOptions));
        }

        public static void ClearPendingInstall(string rootDirectory)
        {
            try
            {
                string path = GetPendingInstallPath(rootDirectory);
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // Ignore cleanup failures
            }
        }

        internal static void WriteJsonAtomic(string filePath, string json)
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir!);
            }

            string tempPath = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                File.WriteAllText(tempPath, json, Utf8NoBom);

                if (File.Exists(filePath))
                {
                    try
                    {
                        File.Replace(tempPath, filePath, null);
                        return;
                    }
                    catch
                    {
                        File.Delete(filePath);
                    }
                }

                File.Move(tempPath, filePath);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { /* ignore */ }
                }
            }
        }

        public static UpdateConfig? LoadConfig(string configFilePath)
        {
            try
            {
                if (!File.Exists(configFilePath))
                    return null;

                string json = File.ReadAllText(configFilePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                    return null;

                return JsonSerializer.Deserialize<UpdateConfig>(json, JsonOptions);
            }
            catch
            {
                return null;
            }
        }

        public static bool IsCheckDue(UpdateState state, DateTime utcNow, TimeSpan interval)
        {
            if (state == null) return true;
            if (!state.LastCheckedUtc.HasValue) return true;
            return (utcNow - state.LastCheckedUtc.Value) >= interval;
        }

        public static string ComputeFileSha256(string filePath)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException("File not found for SHA-256 verification.", filePath);

            using (var sha = SHA256.Create())
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] hash = sha.ComputeHash(stream);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }

        public static bool VerifyFileSha256(string filePath, string expectedSha256)
        {
            if (string.IsNullOrWhiteSpace(expectedSha256))
                return false;

            string expected = expectedSha256.Trim().ToLowerInvariant();
            if (expected.Length != 64)
                return false;

            string actual = ComputeFileSha256(filePath);
            if (actual.Length != expected.Length)
                return false;

            int diff = 0;
            for (int i = 0; i < actual.Length; i++)
            {
                diff |= actual[i] ^ expected[i];
            }
            return diff == 0;
        }
    }
}
