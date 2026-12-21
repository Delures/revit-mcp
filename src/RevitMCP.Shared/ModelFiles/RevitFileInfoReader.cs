using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitMCP.Shared.ModelFiles
{
    /// <summary>Version information stored in the BasicFileInfo stream of a Revit model file.</summary>
    public sealed class ModelFileInfo
    {
        public string FilePath { get; set; } = string.Empty;

        /// <summary>'project', 'family', 'project_template' or 'family_template', from the extension.</summary>
        public string Kind { get; set; } = string.Empty;

        /// <summary>Revit release the file was last saved in, e.g. "2023". Null when it could not be read.</summary>
        public string? SavedInVersion { get; set; }

        /// <summary>Build stamp such as "20230510_1100(x64)".</summary>
        public string? Build { get; set; }

        public bool? IsWorkshared { get; set; }

        /// <summary>Raw Worksharing field from BasicFileInfo (e.g. "Not enabled", "Central", "Local", "Enabled").</summary>
        public string? WorksharingRaw { get; set; }

        /// <summary>Inferred role: 'non_workshared', 'central', 'local', 'workshared_unknown', or 'unknown'.</summary>
        public string WorksharingRole { get; set; } = "unknown";

        public string? CentralModelPath { get; set; }

        public string? LastSavePath { get; set; }

        /// <summary>Why the version could not be read, or null on success.</summary>
        public string? ReadError { get; set; }
    }

    /// <summary>
    /// Reads the Revit release of a model file from its BasicFileInfo stream, without Revit
    /// installed and without opening the model. Used to pick the right Revit version before opening.
    /// </summary>
    public static class RevitFileInfoReader
    {
        private const string BasicFileInfoStream = "BasicFileInfo";
        private const int MaxBasicFileInfoBytes = 64 * 1024;

        private static readonly Regex FormatRegex = new Regex(@"Format:[ \t]*(\d{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex BuildRegex = new Regex(@"Build:[ \t]*([^\r\n\0]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex WorksharingRegex = new Regex(@"Worksharing:[ \t]*([^\r\n\0]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex CentralPathRegex = new Regex(@"Central Model Path:[ \t]*([^\r\n\0]*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex LastSavePathRegex = new Regex(@"Last Save Path:[ \t]*([^\r\n\0]*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ReleaseRegex = new Regex(@"Revit\s+(\d{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsSupportedExtension(string path)
        {
            string extension = Path.GetExtension(path);
            return string.Equals(extension, ".rvt", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".rfa", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".rte", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".rft", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Reads the file header. Returns null only when the file cannot be opened at all.</summary>
        public static ModelFileInfo? TryRead(string path, out string? error)
        {
            error = null;
            var info = new ModelFileInfo
            {
                FilePath = path,
                Kind = DescribeKind(path)
            };

            if (string.IsNullOrWhiteSpace(path))
            {
                error = "No file path was given.";
                info.ReadError = error;
                return null;
            }

            if (!File.Exists(path))
            {
                error = $"File not found: {path}";
                info.ReadError = error;
                return null;
            }

            byte[]? payload = CompoundDocumentReader.TryReadStream(path, BasicFileInfoStream, MaxBasicFileInfoBytes, out string? readError);
            if (payload == null)
            {
                error = readError ?? "BasicFileInfo stream could not be read.";
                info.ReadError = error;
                return info;
            }

            ParseBasicFileInfo(payload, info);
            if (string.IsNullOrEmpty(info.SavedInVersion))
            {
                error = "BasicFileInfo does not contain a Format field.";
                info.ReadError = error;
            }

            return info;
        }

        /// <summary>
        /// Parses a raw BasicFileInfo payload. The stream is a binary header followed by
        /// length-prefixed UTF-16 strings whose byte offset is not necessarily even, so the text is
        /// decoded at both alignments and the field is taken from whichever matches.
        /// </summary>
        public static void ParseBasicFileInfo(byte[] payload, ModelFileInfo target)
        {
            if (payload == null || payload.Length == 0 || target == null)
            {
                return;
            }

            string evenText = Encoding.Unicode.GetString(payload);
            string oddText = payload.Length > 1
                ? Encoding.Unicode.GetString(payload, 1, payload.Length - 1)
                : string.Empty;

            Match format = Find(FormatRegex, evenText, oddText);
            if (format.Success)
            {
                target.SavedInVersion = format.Groups[1].Value;
            }
            else
            {
                // Some containers only carry the release name ("Autodesk Revit 2023").
                Match release = Find(ReleaseRegex, evenText, oddText);
                if (release.Success)
                {
                    target.SavedInVersion = release.Groups[1].Value;
                }
            }

            Match build = Find(BuildRegex, evenText, oddText);
            if (build.Success)
            {
                target.Build = build.Groups[1].Value.Trim();
            }

            Match worksharing = Find(WorksharingRegex, evenText, oddText);
            if (worksharing.Success)
            {
                string value = worksharing.Groups[1].Value.Trim();
                target.WorksharingRaw = value.Length == 0 ? null : value;
                target.IsWorkshared = !value.StartsWith("Not", StringComparison.OrdinalIgnoreCase);
            }

            Match centralPath = Find(CentralPathRegex, evenText, oddText);
            if (centralPath.Success)
            {
                string value = centralPath.Groups[1].Value.Trim();
                target.CentralModelPath = value.Length == 0 ? null : value;
            }

            Match lastSavePath = Find(LastSavePathRegex, evenText, oddText);
            if (lastSavePath.Success)
            {
                string value = lastSavePath.Groups[1].Value.Trim();
                target.LastSavePath = value.Length == 0 ? null : value;
            }

            target.WorksharingRole = InferWorksharingRole(target);
        }

        public static string InferWorksharingRole(ModelFileInfo info)
        {
            if (info == null || !info.IsWorkshared.HasValue)
            {
                return "unknown";
            }

            if (!info.IsWorkshared.Value)
            {
                return "non_workshared";
            }

            if (!string.IsNullOrWhiteSpace(info.WorksharingRaw))
            {
                string raw = info.WorksharingRaw!.Trim();
                if (raw.IndexOf("Central", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "central";
                }

                if (raw.IndexOf("Local", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "local";
                }
            }

            if (!string.IsNullOrWhiteSpace(info.CentralModelPath))
            {
                string? candidatePath = !string.IsNullOrWhiteSpace(info.FilePath)
                    ? info.FilePath
                    : info.LastSavePath;

                if (!string.IsNullOrWhiteSpace(candidatePath))
                {
                    return PathsEqual(candidatePath!, info.CentralModelPath!) ? "central" : "local";
                }
            }

            return "workshared_unknown";
        }

        public static bool PathsEqual(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            {
                return false;
            }

            string a = left.Trim();
            string b = right.Trim();
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            try
            {
                return string.Equals(
                    Path.GetFullPath(a).TrimEnd('\\', '/'),
                    Path.GetFullPath(b).TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static Match Find(Regex regex, string evenText, string oddText)
        {
            Match match = regex.Match(evenText);
            if (match.Success)
            {
                return match;
            }

            if (oddText.Length > 0)
            {
                match = regex.Match(oddText);
                if (match.Success)
                {
                    return match;
                }
            }

            return Match.Empty;
        }

        /// <summary>
        /// Compares Revit release strings ("2021", "2021.1", "2024"). Returns a negative value when
        /// <paramref name="left"/> is older than <paramref name="right"/>.
        /// </summary>
        public static int CompareVersions(string? left, string? right)
        {
            int leftYear = ParseLeadingNumber(left);
            int rightYear = ParseLeadingNumber(right);
            if (leftYear != rightYear)
            {
                return leftYear.CompareTo(rightYear);
            }

            return string.CompareOrdinal(left ?? string.Empty, right ?? string.Empty);
        }

        public static int ParseLeadingNumber(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return -1;
            }

            int result = 0;
            bool any = false;
            foreach (char c in value!.Trim())
            {
                if (c < '0' || c > '9')
                {
                    break;
                }

                result = (result * 10) + (c - '0');
                any = true;
            }

            return any ? result : -1;
        }

        private static string DescribeKind(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".rvt":
                    return "project";
                case ".rfa":
                    return "family";
                case ".rte":
                    return "project_template";
                case ".rft":
                    return "family_template";
                default:
                    return "unknown";
            }
        }
    }
}


