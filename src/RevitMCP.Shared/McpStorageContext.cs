using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace RevitMCP.Shared
{
    /// <summary>
    /// Centralized storage context ensuring isolated user data and cache directories and IPC channel prefixes
    /// under %LocalAppData%\&lt;McpName&gt;\ based on the configured McpName (e.g. RevitMCP, BimCore, MyMCP).
    ///
    /// Layout:
    ///   %LocalAppData%\&lt;McpName&gt;\
    ///     bin\      — application, CLI, and Revit plugin binaries (managed by installer)
    ///     data\     — persistent user data, settings, knowledge, logs, sessions
    ///     cache\    — rebuildable caches (model.db, dumps, scripts, outputs, exports, scratch, updates)
    /// </summary>
    public static class McpStorageContext
    {
        public const string DefaultMcpName = "RevitMCP";
        private static string _mcpName = DefaultMcpName;
        private static readonly object _migrationLock = new object();
        private static readonly HashSet<string> _migratedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static readonly string[] LegacyDataFiles =
        {
            "settings.json",
            "update-state.json",
            "pending-install.json",
            "activity.jsonl"
        };

        private static readonly string[] LegacyDataDirectories =
        {
            "knowledge",
            "tools",
            "logs",
            "sessions"
        };

        private static readonly string[] LegacyCacheDirectories =
        {
            "scratch",
            "updates"
        };

        /// <summary>
        /// Gets or sets the name/brand of the MCP instance (e.g. "RevitMCP", "BimCore").
        /// </summary>
        public static string McpName
        {
            get => _mcpName;
            set
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    _mcpName = value.Trim();
                }
            }
        }

        /// <summary>
        /// Resets the context back to DefaultMcpName ("RevitMCP"). Primarily for unit tests.
        /// </summary>
        public static void Reset()
        {
            _mcpName = DefaultMcpName;
            lock (_migrationLock)
            {
                _migratedRoots.Clear();
            }
        }

        /// <summary>
        /// Initializes the storage context using explicit parameter, environment variable,
        /// or auto-detecting the root directory relative to the current binary location,
        /// and performs a one-time idempotent migration of legacy root-level data into data\ and cache\.
        /// </summary>
        public static void Initialize(string? mcpName = null)
        {
            ResolveMcpName(mcpName);
            TryMigrateLegacyLayout();
        }

        private static void ResolveMcpName(string? mcpName)
        {
            if (!string.IsNullOrWhiteSpace(mcpName))
            {
                McpName = mcpName!;
                return;
            }

            // 1. Environment variable override
            string? envName = Environment.GetEnvironmentVariable("REVIT_MCP_NAME");
            if (!string.IsNullOrWhiteSpace(envName))
            {
                McpName = envName!;
                return;
            }

            // 2. Auto-detection from assembly / application base directory
            // Typically installed at: %LocalAppData%\<McpName>\bin\cli\ or %LocalAppData%\<McpName>\bin\2022\
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                if (!string.IsNullOrEmpty(baseDir))
                {
                    var parent = Directory.GetParent(baseDir);
                    if (parent != null)
                    {
                        if (parent.Name.Equals("bin", StringComparison.OrdinalIgnoreCase))
                        {
                            var rootCandidate = parent.Parent?.Name;
                            if (!string.IsNullOrWhiteSpace(rootCandidate))
                            {
                                McpName = rootCandidate!;
                                return;
                            }
                        }
                        else if (baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                        .EndsWith(Path.DirectorySeparatorChar + "bin", StringComparison.OrdinalIgnoreCase))
                        {
                            var rootCandidate = parent.Name;
                            if (!string.IsNullOrWhiteSpace(rootCandidate))
                            {
                                McpName = rootCandidate!;
                                return;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Fallback to default
            }
        }

        /// <summary>
        /// Gets the Named Pipe prefix for IPC communication, e.g. "RevitMCP-" or "BimCore-".
        /// </summary>
        public static string PipePrefix => $"{McpName}-";

        /// <summary>
        /// Root directory in %LocalAppData%\&lt;McpName&gt;\
        /// </summary>
        public static string RootDirectory
        {
            get
            {
                string root = GetRootDirectoryPath();
                return EnsureDir(root);
            }
        }

        private static string GetRootDirectoryPath()
        {
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localApp, McpName);
        }

        // --- Pure path helpers (no side-effects, suitable for custom roots and tests) ---

        public static string GetDataDirectory(string rootDirectory) =>
            Path.Combine(rootDirectory, "data");

        public static string GetCacheDirectory(string rootDirectory) =>
            Path.Combine(rootDirectory, "cache");

        public static string GetLogsDirectory(string rootDirectory) =>
            Path.Combine(rootDirectory, "data", "logs");

        public static string GetUpdatesDirectory(string rootDirectory) =>
            Path.Combine(rootDirectory, "cache", "updates");

        // --- Persistent data directories (%LocalAppData%\<McpName>\data\...) ---

        /// <summary>
        /// Directory for persistent user data, settings, knowledge, logs, and active sessions.
        /// </summary>
        public static string DataDirectory => EnsureDir(GetDataDirectory(RootDirectory));

        /// <summary>
        /// Directory for active Revit session manifests ({Year}-{PID}.json).
        /// </summary>
        public static string SessionsDirectory => EnsureDir(Path.Combine(DataDirectory, "sessions"));

        /// <summary>
        /// Directory for agent knowledge lessons and index.
        /// </summary>
        public static string KnowledgeDirectory => EnsureDir(Path.Combine(DataDirectory, "knowledge"));

        /// <summary>
        /// Directory for audit and diagnostics logs.
        /// </summary>
        public static string LogsDirectory => EnsureDir(Path.Combine(DataDirectory, "logs"));

        /// <summary>
        /// Directory for user-created dynamic tools and external scripts.
        /// </summary>
        public static string ToolsDirectory => EnsureDir(Path.Combine(DataDirectory, "tools"));

        // --- Rebuildable cache directories (%LocalAppData%\<McpName>\cache\...) ---

        /// <summary>
        /// Directory for rebuildable caches (cleared by the app's Clear Cache button and on uninstall).
        /// </summary>
        public static string CacheDirectory => EnsureDir(GetCacheDirectory(RootDirectory));

        /// <summary>
        /// Directory for local SQLite model snapshots (model.db, staging.db).
        /// </summary>
        public static string DbDirectory => EnsureDir(Path.Combine(CacheDirectory, "db"));

        /// <summary>
        /// Directory for intermediate NDJSON dumps streamed during sync_db.
        /// </summary>
        public static string DbDumpsDirectory => EnsureDir(Path.Combine(CacheDirectory, "db-dumps"));

        /// <summary>
        /// Directory for temporary C# scripts saved for iterative editing.
        /// </summary>
        public static string ScriptsDirectory => EnsureDir(Path.Combine(CacheDirectory, "scripts"));

        /// <summary>
        /// Directory for oversized MCP tool output spills.
        /// </summary>
        public static string OutputsDirectory => EnsureDir(Path.Combine(CacheDirectory, "outputs"));

        /// <summary>
        /// Root directory for exported view artifacts (DXF, images).
        /// </summary>
        public static string ExportsDirectory => EnsureDir(Path.Combine(CacheDirectory, "exports"));

        /// <summary>
        /// Default directory for exported view DXF files and element map sidecars.
        /// </summary>
        public static string DxfExportsDirectory => EnsureDir(Path.Combine(ExportsDirectory, "dxf"));

        /// <summary>
        /// Default directory for exported view images (PNG/JPEG).
        /// </summary>
        public static string ImageExportsDirectory => EnsureDir(Path.Combine(ExportsDirectory, "images"));

        /// <summary>
        /// Directory for temporary documents created when Revit has no open document.
        /// </summary>
        public static string ScratchDirectory => EnsureDir(Path.Combine(CacheDirectory, "scratch"));

        /// <summary>
        /// Directory for downloaded installer update packages.
        /// </summary>
        public static string UpdatesDirectory => EnsureDir(Path.Combine(CacheDirectory, "updates"));

        /// <summary>
        /// Migrates legacy files and folders from the root directory into data\ and cache\
        /// for the current McpName, at most once per root per process.
        /// Safe and idempotent; does nothing if the root directory does not exist yet.
        /// </summary>
        public static void TryMigrateLegacyLayout()
        {
            try
            {
                string root = GetRootDirectoryPath();
                if (!Directory.Exists(root))
                    return;

                string fullRoot = Path.GetFullPath(root);
                lock (_migrationLock)
                {
                    if (_migratedRoots.Contains(fullRoot))
                        return;
                    _migratedRoots.Add(fullRoot);
                }

                MigrateLegacyLayout(fullRoot);
            }
            catch
            {
                // Migration must never prevent startup.
            }
        }

        /// <summary>
        /// Idempotently moves legacy root-level files (settings.json, update-state.json, pending-install.json,
        /// activity.jsonl) and folders (knowledge, tools, logs, sessions -> data\; scratch, updates -> cache\)
        /// into the new layout. Cross-process safe via a named mutex; never overwrites newer destination files.
        /// </summary>
        public static void MigrateLegacyLayout(string rootDirectory)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
                return;

            if (!HasAnyLegacyEntries(rootDirectory))
                return;

            string mutexName = BuildMigrationMutexName(rootDirectory);
            using var mutex = new Mutex(false, mutexName);
            bool acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired)
                    return;

                string dataDir = GetDataDirectory(rootDirectory);
                string cacheDir = GetCacheDirectory(rootDirectory);

                foreach (string fileName in LegacyDataFiles)
                {
                    string src = Path.Combine(rootDirectory, fileName);
                    if (!File.Exists(src)) continue;

                    Directory.CreateDirectory(dataDir);
                    string dst = Path.Combine(dataDir, fileName);
                    TryMoveFilePreservingDestination(src, dst);
                }

                foreach (string dirName in LegacyDataDirectories)
                {
                    string src = Path.Combine(rootDirectory, dirName);
                    if (!Directory.Exists(src)) continue;

                    Directory.CreateDirectory(dataDir);
                    string dst = Path.Combine(dataDir, dirName);
                    TryMoveOrMergeDirectory(src, dst);
                }

                foreach (string dirName in LegacyCacheDirectories)
                {
                    string src = Path.Combine(rootDirectory, dirName);
                    if (!Directory.Exists(src)) continue;

                    Directory.CreateDirectory(cacheDir);
                    string dst = Path.Combine(cacheDir, dirName);
                    TryMoveOrMergeDirectory(src, dst);
                }
            }
            catch
            {
                // Best-effort migration.
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
        }

        private static bool HasAnyLegacyEntries(string rootDirectory)
        {
            foreach (string fileName in LegacyDataFiles)
            {
                if (File.Exists(Path.Combine(rootDirectory, fileName)))
                    return true;
            }

            foreach (string dirName in LegacyDataDirectories)
            {
                if (Directory.Exists(Path.Combine(rootDirectory, dirName)))
                    return true;
            }

            foreach (string dirName in LegacyCacheDirectories)
            {
                if (Directory.Exists(Path.Combine(rootDirectory, dirName)))
                    return true;
            }

            return false;
        }

        private static void TryMoveFilePreservingDestination(string src, string dst)
        {
            try
            {
                if (!File.Exists(src))
                    return;

                if (File.Exists(dst))
                    return;

                string? dstDir = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dstDir))
                    Directory.CreateDirectory(dstDir);

                File.Move(src, dst);
            }
            catch
            {
                // File may be locked by another process; leave it for next startup.
            }
        }

        private static void TryMoveOrMergeDirectory(string src, string dst)
        {
            try
            {
                if (!Directory.Exists(src))
                    return;

                if (!Directory.Exists(dst))
                {
                    try
                    {
                        Directory.Move(src, dst);
                        return;
                    }
                    catch
                    {
                        // Fall through to per-entry copy/move if a file inside is locked.
                        Directory.CreateDirectory(dst);
                    }
                }

                foreach (string file in Directory.GetFiles(src))
                {
                    string targetFile = Path.Combine(dst, Path.GetFileName(file));
                    TryMoveFilePreservingDestination(file, targetFile);
                }

                foreach (string subDir in Directory.GetDirectories(src))
                {
                    string targetSubDir = Path.Combine(dst, Path.GetFileName(subDir));
                    TryMoveOrMergeDirectory(subDir, targetSubDir);
                }

                TryDeleteEmptyDirectory(src);
            }
            catch
            {
                // Best-effort per directory.
            }
        }

        private static void TryDeleteEmptyDirectory(string dir)
        {
            try
            {
                if (Directory.Exists(dir) &&
                    Directory.GetFiles(dir).Length == 0 &&
                    Directory.GetDirectories(dir).Length == 0)
                {
                    Directory.Delete(dir, false);
                }
            }
            catch
            {
                // Ignore if still in use or non-empty.
            }
        }

        private static string BuildMigrationMutexName(string rootDirectory)
        {
            string normalized = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
            var sb = new StringBuilder("Local\\RevitMCP-Migrate-", 48);
            for (int i = 0; i < 8; i++)
            {
                sb.Append(hash[i].ToString("x2"));
            }
            return sb.ToString();
        }

        private static string EnsureDir(string path)
        {
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }
            return path;
        }
    }
}
