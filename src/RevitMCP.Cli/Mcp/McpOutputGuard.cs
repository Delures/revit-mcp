using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RevitMCP.Cli.Mcp
{
    /// <summary>
    /// Guards MCP text responses against oversized payloads that could flood an agent's context window.
    /// When a text payload exceeds <see cref="MaxChars"/>, the full content is persisted to
    /// %TEMP%\RevitMCP\outputs (with automatic cleanup) and replaced with a compact JSON envelope
    /// containing head/tail previews, byte/char counts, and the saved file path.
    /// </summary>
    public sealed class McpOutputGuard
    {
        public const int DefaultMaxChars = 32_768;
        public const int DefaultHeadChars = 12_000;
        public const int DefaultTailChars = 4_000;
        public const int DefaultMaxFiles = 50;
        public const string MaxCharsEnvVar = "REVIT_MCP_MAX_OUTPUT_CHARS";

        public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(3);
        private static readonly TimeSpan DefaultCleanupInterval = TimeSpan.FromHours(1);
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        private readonly object _cleanupLock = new();
        private DateTime _lastCleanupUtc = DateTime.MinValue;

        public string RootDirectory { get; }
        public int MaxChars { get; }
        public int HeadChars { get; }
        public int TailChars { get; }
        public TimeSpan MaxAge { get; }
        public int MaxFiles { get; }

        public McpOutputGuard(
            string? rootDirectory = null,
            int? maxChars = null,
            int? headChars = null,
            int? tailChars = null,
            TimeSpan? maxAge = null,
            int? maxFiles = null)
        {
            RootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
                ? GetDefaultRootDirectory()
                : Path.GetFullPath(rootDirectory);

            int resolvedMax = maxChars ?? ResolveMaxCharsFromEnvironment();
            MaxChars = Math.Max(512, resolvedMax);

            int defaultHead = Math.Min(DefaultHeadChars, Math.Max(128, (int)(MaxChars * 0.45)));
            int defaultTail = Math.Min(DefaultTailChars, Math.Max(64, (int)(MaxChars * 0.15)));

            HeadChars = Math.Max(0, Math.Min(headChars ?? defaultHead, MaxChars / 2));
            TailChars = Math.Max(0, Math.Min(tailChars ?? defaultTail, Math.Max(0, MaxChars - HeadChars - 256)));
            MaxAge = maxAge ?? DefaultMaxAge;
            MaxFiles = maxFiles ?? DefaultMaxFiles;
        }

        public static string GetDefaultRootDirectory() =>
            Path.Combine(Path.GetTempPath(), "RevitMCP", "outputs");

        private static int ResolveMaxCharsFromEnvironment()
        {
            string? raw = Environment.GetEnvironmentVariable(MaxCharsEnvVar);
            if (!string.IsNullOrWhiteSpace(raw) &&
                int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
                parsed >= 512)
            {
                return parsed;
            }

            return DefaultMaxChars;
        }

        /// <summary>
        /// Returns <paramref name="text"/> unchanged if its length is within <see cref="MaxChars"/>;
        /// otherwise spills the full text to disk and returns a compact JSON envelope.
        /// </summary>
        public string Guard(
            string text,
            string? toolName = null,
            JsonSerializerOptions? jsonOptions = null,
            DateTime? utcNow = null)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= MaxChars)
            {
                return text ?? string.Empty;
            }

            DateTime now = utcNow ?? DateTime.UtcNow;
            string? savedTo = null;
            string? saveError = null;

            try
            {
                savedTo = SaveOverflowOutput(text, toolName, now);
            }
            catch (Exception ex)
            {
                saveError = ex.Message;
            }

            string head = SliceHead(text, HeadChars);
            string tail = SliceTail(text, TailChars, head.Length);
            int omittedChars = Math.Max(0, text.Length - head.Length - tail.Length);
            long totalBytes = Encoding.UTF8.GetByteCount(text);

            string hint = savedTo != null
                ? $"Output exceeded {MaxChars} chars ({text.Length} chars / {totalBytes} bytes) and was saved to '{savedTo}'. Read specific ranges from that file or narrow the query/script output (LIMIT, GROUP BY, or aggregate in C#)."
                : $"Output exceeded {MaxChars} chars ({text.Length} chars / {totalBytes} bytes) and could not be saved to disk. Narrow the query/script output (LIMIT, GROUP BY, or aggregate in C#).";

            var envelope = new TruncatedMcpOutputEnvelope
            {
                Truncated = true,
                Tool = string.IsNullOrWhiteSpace(toolName) ? null : toolName,
                TotalChars = text.Length,
                TotalBytes = totalBytes,
                MaxChars = MaxChars,
                OmittedChars = omittedChars,
                SavedTo = savedTo,
                SaveError = saveError,
                Hint = hint,
                PreviewHead = head,
                PreviewTail = tail.Length > 0 ? tail : null
            };

            return JsonSerializer.Serialize(envelope, jsonOptions ?? DefaultEnvelopeJsonOptions);
        }

        public string SaveOverflowOutput(string text, string? toolName = null, DateTime? utcNow = null)
        {
            Directory.CreateDirectory(RootDirectory);

            DateTime now = utcNow ?? DateTime.UtcNow;
            string timestamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string slug = BuildSlug(toolName);
            string shortId = Guid.NewGuid().ToString("N").Substring(0, 6);
            string ext = LooksLikeJson(text) ? ".json" : ".txt";
            string fileName = $"{timestamp}_{slug}_{shortId}{ext}";
            string fullPath = Path.Combine(RootDirectory, fileName);

            File.WriteAllText(fullPath, text, Utf8NoBom);
            TryCleanupIfDue(now);
            return fullPath;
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
        /// Deletes expired and excess .json/.txt spill files strictly inside <see cref="RootDirectory"/>.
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
                    .Where(f => f.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase) ||
                                f.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase))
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

        private static string SliceHead(string text, int maxLen)
        {
            if (maxLen <= 0 || text.Length == 0)
            {
                return string.Empty;
            }

            int len = Math.Min(maxLen, text.Length);
            if (len < text.Length && char.IsHighSurrogate(text[len - 1]))
            {
                len--;
            }

            return len > 0 ? text.Substring(0, len) : string.Empty;
        }

        private static string SliceTail(string text, int maxLen, int headLength)
        {
            int available = text.Length - headLength;
            if (maxLen <= 0 || available <= 0)
            {
                return string.Empty;
            }

            int len = Math.Min(maxLen, available);
            int start = text.Length - len;
            if (start > 0 && char.IsLowSurrogate(text[start]))
            {
                start++;
                len--;
            }

            return len > 0 ? text.Substring(start, len) : string.Empty;
        }

        private static bool LooksLikeJson(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (char.IsWhiteSpace(ch)) continue;
                return ch == '{' || ch == '[';
            }

            return false;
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
                return false;
            }
        }

        internal static string BuildSlug(string? toolName)
        {
            if (string.IsNullOrWhiteSpace(toolName))
            {
                return "output";
            }

            var sb = new StringBuilder(32);
            bool lastWasDash = false;
            foreach (char ch in toolName!.Trim())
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

            string result = sb.ToString().Trim('-');
            return result.Length > 0 ? result : "output";
        }

        private static readonly JsonSerializerOptions DefaultEnvelopeJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private sealed class TruncatedMcpOutputEnvelope
        {
            public bool Truncated { get; set; }

            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? Tool { get; set; }

            public int TotalChars { get; set; }
            public long TotalBytes { get; set; }
            public int MaxChars { get; set; }
            public int OmittedChars { get; set; }

            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? SavedTo { get; set; }

            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? SaveError { get; set; }

            public string Hint { get; set; } = string.Empty;
            public string PreviewHead { get; set; } = string.Empty;

            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? PreviewTail { get; set; }
        }
    }
}
