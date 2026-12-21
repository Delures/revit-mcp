using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace RevitMCP.Cli.Scripting
{
    /// <summary>
    /// Manages temporary C# script files in %TEMP%\RevitMCP\scripts so agents can iterate
    /// on scripts with edit_file + execute_csharp(scriptPath: ...) without re-emitting
    /// the whole script or cluttering the user's project directory.
    /// Auto-cleanup touches ONLY its own scratch directory; external user paths are never deleted.
    /// </summary>
    public sealed class ScriptScratchStore
    {
        public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(7);
        public const int DefaultMaxFiles = 50;
        public const long MaxScriptFileBytes = 2L * 1024 * 1024;
        private static readonly TimeSpan DefaultCleanupInterval = TimeSpan.FromHours(1);
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private readonly object _cleanupLock = new();
        private DateTime _lastCleanupUtc = DateTime.MinValue;

        public string RootDirectory { get; }
        public TimeSpan MaxAge { get; }
        public int MaxFiles { get; }

        public ScriptScratchStore(
            string? rootDirectory = null,
            TimeSpan? maxAge = null,
            int? maxFiles = null)
        {
            RootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
                ? GetDefaultRootDirectory()
                : Path.GetFullPath(rootDirectory);
            MaxAge = maxAge ?? DefaultMaxAge;
            MaxFiles = maxFiles ?? DefaultMaxFiles;
        }

        public static string GetDefaultRootDirectory() =>
            Path.Combine(Path.GetTempPath(), "RevitMCP", "scripts");

        /// <summary>
        /// Persists inline C# code to a readable .cs file inside <see cref="RootDirectory"/>
        /// and triggers throttled background-safe cleanup of expired scratch scripts.
        /// </summary>
        public string SaveInlineScript(string code, string? actionSummary = null, DateTime? utcNow = null)
        {
            if (code == null) throw new ArgumentNullException(nameof(code));

            Directory.CreateDirectory(RootDirectory);

            DateTime now = utcNow ?? DateTime.UtcNow;
            string timestamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string slug = BuildSlug(actionSummary);
            string shortId = Guid.NewGuid().ToString("N").Substring(0, 6);
            string fileName = $"{timestamp}_{slug}_{shortId}.cs";
            string fullPath = Path.Combine(RootDirectory, fileName);

            File.WriteAllText(fullPath, code, Utf8NoBom);
            TryCleanupIfDue(now);
            return fullPath;
        }

        /// <summary>
        /// Reads a C# script from disk (either inside the scratch directory or any user-provided path).
        /// </summary>
        public static bool TryReadScriptFile(
            string scriptPath,
            out string resolvedPath,
            out string code,
            out string? error)
        {
            resolvedPath = string.Empty;
            code = string.Empty;
            error = null;

            if (string.IsNullOrWhiteSpace(scriptPath))
            {
                error = "scriptPath cannot be empty.";
                return false;
            }

            try
            {
                resolvedPath = Path.GetFullPath(scriptPath.Trim());
            }
            catch (Exception ex)
            {
                error = $"Invalid scriptPath '{scriptPath}': {ex.Message}";
                return false;
            }

            if (!File.Exists(resolvedPath))
            {
                error = $"Script file not found: '{resolvedPath}'.";
                return false;
            }

            try
            {
                var info = new FileInfo(resolvedPath);
                if (info.Length > MaxScriptFileBytes)
                {
                    error = $"Script file '{resolvedPath}' exceeds the {MaxScriptFileBytes / (1024 * 1024)} MB limit.";
                    return false;
                }

                code = File.ReadAllText(resolvedPath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(code))
                {
                    error = $"Script file '{resolvedPath}' is empty.";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = $"Failed to read script file '{resolvedPath}': {ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// Runs <see cref="Cleanup"/> at most once per hour (or on the first call).
        /// </summary>
        public int TryCleanupIfDue(DateTime? utcNow = null)
        {
            DateTime now = utcNow ?? DateTime.UtcNow;
            lock (_cleanupLock)
            {
                if (_lastCleanupUtc != DateTime.MinValue && (now - _lastCleanupUtc) < DefaultCleanupInterval)
                {
                    return 0;
                }

                _lastCleanupUtc = now;
            }

            return Cleanup(MaxAge, MaxFiles, now);
        }

        /// <summary>
        /// Deletes expired and excess .cs/.csx files strictly inside <see cref="RootDirectory"/>.
        /// Never descends into subdirectories and never touches files outside <see cref="RootDirectory"/>.
        /// </summary>
        public int Cleanup(TimeSpan? maxAge = null, int? maxFiles = null, DateTime? utcNow = null)
        {
            if (!Directory.Exists(RootDirectory))
            {
                return 0;
            }

            TimeSpan effectiveMaxAge = maxAge ?? MaxAge;
            int effectiveMaxFiles = Math.Max(0, maxFiles ?? MaxFiles);
            DateTime now = utcNow ?? DateTime.UtcNow;
            DateTime cutoff = now - effectiveMaxAge;

            List<FileInfo> files;
            try
            {
                var dir = new DirectoryInfo(RootDirectory);
                files = dir.EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                    .Where(f => f.Extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) ||
                                f.Extension.Equals(".csx", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            catch
            {
                return 0;
            }

            int deleted = 0;
            var remaining = new List<FileInfo>(files.Count);

            foreach (FileInfo file in files)
            {
                if (effectiveMaxAge > TimeSpan.Zero && file.LastWriteTimeUtc < cutoff)
                {
                    if (TryDeleteFile(file))
                    {
                        deleted++;
                    }
                }
                else
                {
                    remaining.Add(file);
                }
            }

            if (remaining.Count > effectiveMaxFiles)
            {
                int toRemove = remaining.Count - effectiveMaxFiles;
                foreach (FileInfo oldest in remaining.OrderBy(f => f.LastWriteTimeUtc).Take(toRemove))
                {
                    if (TryDeleteFile(oldest))
                    {
                        deleted++;
                    }
                }
            }

            return deleted;
        }

        private static bool TryDeleteFile(FileInfo file)
        {
            try
            {
                file.Delete();
                return true;
            }
            catch
            {
                // File may be open in an editor; skip silently.
                return false;
            }
        }

        internal static string BuildSlug(string? actionSummary)
        {
            if (string.IsNullOrWhiteSpace(actionSummary))
            {
                return "script";
            }

            var sb = new StringBuilder(32);
            bool lastWasDash = false;
            foreach (char ch in actionSummary!.Trim())
            {
                if (sb.Length >= 32) break;

                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                {
                    sb.Append(ch);
                    lastWasDash = false;
                }
                else if (ch >= 'A' && ch <= 'Z')
                {
                    sb.Append(char.ToLowerInvariant(ch));
                    lastWasDash = false;
                }
                else if (sb.Length > 0 && !lastWasDash)
                {
                    sb.Append('-');
                    lastWasDash = true;
                }
            }

            string slug = sb.ToString().Trim('-');
            return string.IsNullOrEmpty(slug) ? "script" : slug;
        }
    }
}
