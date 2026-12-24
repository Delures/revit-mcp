using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace RevitMCP.Shared.Activity
{
    /// <summary>
    /// Cross-process append-only JSONL store for agent activity events (%LocalAppData%\RevitMCP\data\activity.jsonl).
    /// Safe for concurrent writes from multiple Revit instances and RevitMCP.Cli.
    /// </summary>
    public sealed class ActivityFeedStore
    {
        public const int DefaultMaxEntries = 500;
        public const long DefaultMaxFileBytes = 2 * 1024 * 1024; // 2 MB

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string _filePath;
        private readonly string _mutexName;
        private readonly int _maxEntries;
        private readonly long _maxFileBytes;

        public ActivityFeedStore(
            string? filePath = null,
            int maxEntries = DefaultMaxEntries,
            long maxFileBytes = DefaultMaxFileBytes)
        {
            _filePath = string.IsNullOrWhiteSpace(filePath)
                ? GetDefaultFilePath()
                : filePath!;
            _maxEntries = Math.Max(10, maxEntries);
            _maxFileBytes = Math.Max(4096, maxFileBytes);
            _mutexName = BuildMutexName(_filePath);
        }

        public string FilePath => _filePath;

        public static string GetDefaultFilePath(string? rootDirectory = null)
        {
            string root = string.IsNullOrWhiteSpace(rootDirectory)
                ? McpStorageContext.RootDirectory
                : rootDirectory!;
            return Path.Combine(McpStorageContext.GetDataDirectory(root), "activity.jsonl");
        }

        public void Append(ActivityEvent ev)
        {
            if (ev == null) return;
            if (string.IsNullOrWhiteSpace(ev.Id))
            {
                ev.Id = Guid.NewGuid().ToString("N");
            }
            if (ev.TimestampUtc == default)
            {
                ev.TimestampUtc = DateTime.UtcNow;
            }

            string line = JsonSerializer.Serialize(ev, JsonOptions) + "\n";

            WithLock(() =>
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.AppendAllText(_filePath, line, Utf8NoBom);
                TrimIfNeededUnlocked();
            });
        }

        public List<ActivityEvent> ReadRecent(int maxCount = 200)
        {
            if (maxCount <= 0) return new List<ActivityEvent>();

            List<string> rawLines = new List<string>();
            WithLock(() =>
            {
                if (!File.Exists(_filePath)) return;
                using var fs = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Utf8NoBom);
                string? line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        rawLines.Add(line);
                    }
                }
            });

            int start = Math.Max(0, rawLines.Count - maxCount);
            var result = new List<ActivityEvent>(rawLines.Count - start);
            for (int i = start; i < rawLines.Count; i++)
            {
                try
                {
                    var ev = JsonSerializer.Deserialize<ActivityEvent>(rawLines[i], JsonOptions);
                    if (ev != null)
                    {
                        result.Add(ev);
                    }
                }
                catch
                {
                    // Skip malformed line without failing the feed.
                }
            }

            return result;
        }

        public void Clear()
        {
            WithLock(() =>
            {
                if (File.Exists(_filePath))
                {
                    File.WriteAllText(_filePath, string.Empty, Utf8NoBom);
                }
            });
        }

        public void PruneToProcesses(HashSet<int> aliveProcessIds)
        {
            WithLock(() =>
            {
                if (!File.Exists(_filePath)) return;
                if (aliveProcessIds == null || aliveProcessIds.Count == 0)
                {
                    File.WriteAllText(_filePath, string.Empty, Utf8NoBom);
                    return;
                }

                string[] lines = File.ReadAllLines(_filePath, Utf8NoBom);
                var sb = new StringBuilder();
                bool changed = false;
                foreach (string line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    bool keep = false;
                    try
                    {
                        var ev = JsonSerializer.Deserialize<ActivityEvent>(line, JsonOptions);
                        if (ev != null && ev.ProcessId.HasValue && aliveProcessIds.Contains(ev.ProcessId.Value))
                        {
                            keep = true;
                        }
                    }
                    catch { }

                    if (keep) sb.Append(line).Append('\n');
                    else changed = true;
                }

                if (!changed) return;

                string tmp = _filePath + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), Utf8NoBom);
                File.Copy(tmp, _filePath, overwrite: true);
                try { File.Delete(tmp); } catch { }
            });
        }

        public void RemoveByProject(string projectKey)
        {
            if (string.IsNullOrWhiteSpace(projectKey)) return;

            WithLock(() =>
            {
                if (!File.Exists(_filePath)) return;
                string[] lines = File.ReadAllLines(_filePath, Utf8NoBom);
                var sb = new StringBuilder();
                foreach (string line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    bool remove = false;
                    try
                    {
                        var ev = JsonSerializer.Deserialize<ActivityEvent>(line, JsonOptions);
                        if (ev != null)
                        {
                            if (ev.AffectedDocuments != null && ev.AffectedDocuments.Count > 0)
                            {
                                foreach (var docRef in ev.AffectedDocuments)
                                {
                                    string? k = !string.IsNullOrWhiteSpace(docRef.DocumentKey)
                                        ? docRef.DocumentKey!.Trim()
                                        : (!string.IsNullOrWhiteSpace(docRef.DocumentTitle) ? "title:" + docRef.DocumentTitle!.Trim() : null);
                                    if (string.Equals(k, projectKey, StringComparison.OrdinalIgnoreCase))
                                    {
                                        remove = true;
                                        break;
                                    }
                                }
                            }
                            else
                            {
                                string? key = !string.IsNullOrWhiteSpace(ev.DocumentKey)
                                    ? ev.DocumentKey!.Trim()
                                    : (!string.IsNullOrWhiteSpace(ev.DocumentTitle) ? "title:" + ev.DocumentTitle!.Trim() : null);
                                if (string.Equals(key, projectKey, StringComparison.OrdinalIgnoreCase))
                                {
                                    remove = true;
                                }
                            }
                        }
                    }
                    catch { }

                    if (!remove)
                    {
                        sb.Append(line).Append('\n');
                    }
                }

                string tmp = _filePath + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), Utf8NoBom);
                File.Copy(tmp, _filePath, overwrite: true);
                try { File.Delete(tmp); } catch { }
            });
        }

        private void TrimIfNeededUnlocked()
        {
            try
            {
                var fi = new FileInfo(_filePath);
                if (!fi.Exists) return;
                if (fi.Length <= _maxFileBytes)
                {
                    // Fast path: check line count only when file grows past ~64 KB or small test cap
                    if (fi.Length < 64 * 1024 && _maxEntries >= DefaultMaxEntries)
                    {
                        return;
                    }
                }

                string[] lines = File.ReadAllLines(_filePath, Utf8NoBom);
                if (lines.Length <= _maxEntries && fi.Length <= _maxFileBytes)
                {
                    return;
                }

                int keep = Math.Min(lines.Length, _maxEntries);
                int skip = lines.Length - keep;
                var sb = new StringBuilder();
                for (int i = skip; i < lines.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(lines[i]))
                    {
                        sb.Append(lines[i]).Append('\n');
                    }
                }

                string tmp = _filePath + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), Utf8NoBom);
                File.Copy(tmp, _filePath, overwrite: true);
                try { File.Delete(tmp); } catch { }
            }
            catch
            {
                // Best-effort rotation; never fail callers.
            }
        }

        private void WithLock(Action action)
        {
            Mutex? mutex = null;
            bool acquired = false;
            try
            {
                mutex = new Mutex(false, _mutexName);
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromMilliseconds(500));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired) return;
                action();
            }
            catch
            {
                // Best-effort persistence; never crash Revit or CLI.
            }
            finally
            {
                if (acquired && mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
                mutex?.Dispose();
            }
        }

        private static string BuildMutexName(string path)
        {
            string normalized = Path.GetFullPath(path).ToLowerInvariant();
            unchecked
            {
                int hash = 23;
                for (int i = 0; i < normalized.Length; i++)
                {
                    hash = hash * 31 + normalized[i];
                }
                return $"Local\\RevitMCP-ActivityFeed-{hash:X8}";
            }
        }
    }
}
